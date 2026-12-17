using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Skydive.Core.Protocol;

/// <summary>
/// Loopback WebSocket client for the Freefall v1 brain session protocol with
/// mutual HMAC-SHA256 owner proof verification.
/// </summary>
public sealed class BrainClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private CancellationTokenSource? _rxCts;
    private Task? _rxLoop;
    private long _msgId;

    public string? SessionId { get; private set; }
    public SessionCreatedData? Created { get; private set; }
    public bool IsConnected => _ws.State == WebSocketState.Open && SessionId is not null;
    public double SessionNowSeconds => _clock.Elapsed.TotalSeconds;

    public event Action<LabelUpdatedData>? LabelUpdated;
    public event Action<CommandsData>? CommandsReceived;
    public event Action<SafetyEventData>? SafetyStarted;
    public event Action<SafetyEventData>? SafetyFinished;
    public event Action<ConfirmRequestData>? ConfirmRequested;
    public event Action<SayData>? Said;
    public event Action<ErrorData>? ErrorReceived;
    public event Action<TaskUpdatedData>? TaskUpdated;
    public event Action<InkDrawData>? InkDrawReceived;
    public event Action<LiveStateData>? LiveStateChanged;
    public event Action<LiveTranscriptData>? LiveTranscriptReceived;
    public event Action<AxQueryData>? AxQueryReceived;
    public event Action<MediaFrame>? VoiceOutReceived;
    public event Action<string>? Disconnected;

    public static Uri ValidateLoopbackUri(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException($"Invalid brain WebSocket URL: {rawUrl}");
        if (uri.Scheme is not ("ws" or "wss"))
            throw new ArgumentException($"Unsupported WebSocket scheme: {uri.Scheme}");
        if (uri.Scheme == "ws")
        {
            if (!IPAddress.TryParse(uri.Host, out var ip) || !IPAddress.IsLoopback(ip))
                throw new InvalidOperationException(
                    $"Refusing unencrypted ws:// connection to non-loopback host '{uri.Host}'. Use literal 127.0.0.1 or ::1.");
        }
        return uri;
    }

    public async Task<SessionCreatedData> ConnectAsync(
        string url,
        SessionCreateData handshake,
        string? ownerToken = null,
        CancellationToken ct = default)
    {
        var uri = ValidateLoopbackUri(url);
        string? nonce = null;
        if (!string.IsNullOrEmpty(ownerToken))
        {
            nonce = OwnerAuth.GenerateNonce();
            handshake = handshake with
            {
                OwnerNonce = nonce,
                OwnerProof = OwnerAuth.AppProof(ownerToken, nonce)
            };
        }

        _ws.Options.Proxy = null; // Never route loopback brain traffic through system proxy
        await _ws.ConnectAsync(uri, ct);

        await SendEventAsync("session.create", handshake, ct);

        // Must receive and authenticate session.created before sending any frames or commands
        var first = await ReceiveOneTextAsync(ct)
            ?? throw new InvalidOperationException("Brain closed the connection before session.created.");
        if (first.Type != "session.created")
            throw new InvalidOperationException($"Expected session.created, got '{first.Type}'.");

        var created = first.Data.Deserialize<SessionCreatedData>(WireJson.Options)
            ?? throw new InvalidOperationException("Malformed session.created payload.");

        if (!string.IsNullOrEmpty(ownerToken))
        {
            if (!OwnerAuth.VerifyBrainProof(ownerToken, nonce!, created.OwnerProof))
            {
                await _ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "invalid owner proof", CancellationToken.None);
                throw new UnauthorizedAccessException(
                    "Brain failed mutual HMAC owner proof verification. Refusing to send screen or voice.");
            }
        }

        SessionId = created.Session;
        Created = created;

        _rxCts = new CancellationTokenSource();
        _rxLoop = Task.Run(() => ReceiveLoopAsync(_rxCts.Token));
        return created;
    }

    public async Task SendEventAsync<T>(string type, T data, CancellationToken ct = default)
    {
        var envelope = new OutgoingEnvelope<T>(
            Type: type,
            Data: data,
            Id: $"w_{Interlocked.Increment(ref _msgId):D8}",
            Session: SessionId,
            Ts: SessionNowSeconds);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, WireJson.Options);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws.State != WebSocketState.Open) return;
            await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task SendBinaryAsync(MediaKind kind, uint seq, ReadOnlyMemory<byte> payload, double? timestamp = null, CancellationToken ct = default)
    {
        var packet = MediaFrame.Encode(kind, timestamp ?? SessionNowSeconds, seq, payload.Span);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (_ws.State != WebSocketState.Open) return;
            await _ws.SendAsync(packet, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public Task SendTextRequestAsync(string text, CancellationToken ct = default) =>
        SendEventAsync("input.text.append", new InputTextAppendData(text), ct);

    public Task SendAudioEndAsync(CancellationToken ct = default) =>
        SendEventAsync("input.audio.end", new EmptyData(), ct);

    public Task SendConfirmReplyAsync(string confirmId, bool approved, CancellationToken ct = default) =>
        SendEventAsync("confirm.reply", new ConfirmReplyData(confirmId, approved), ct);

    public Task SendInputNackAsync(string scope, List<string> cmdIds, List<string> released, CancellationToken ct = default) =>
        SendEventAsync("computer.input.nack", new InputNackData(scope, cmdIds, released), ct);

    public Task SendCommandResultsAsync(List<CommandResult> results, CancellationToken ct = default) =>
        SendEventAsync("computer.command.results", new CommandResultsData(results), ct);

    public Task SendDrawEventAsync(string kind, List<string>? ids = null, string by = "user", CancellationToken ct = default) =>
        SendEventAsync("draw.event", new DrawEventData(kind, ids, by), ct);

    public Task SendLiveStartAsync(string? provider = null, bool speak = false, bool allowCloud = false, CancellationToken ct = default) =>
        SendEventAsync("live.start", new LiveStartData(provider, speak, allowCloud ? true : null), ct);

    public Task SendLiveStopAsync(CancellationToken ct = default) =>
        SendEventAsync("live.stop", new EmptyData(), ct);

    private async Task<Envelope?> ReceiveOneTextAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var res = await _ws.ReceiveAsync(buffer, ct);
            if (res.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
            {
                if (res.MessageType != WebSocketMessageType.Text)
                    return null;
                return JsonSerializer.Deserialize<Envelope>(ms.ToArray(), WireJson.Options);
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(buffer, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        Disconnected?.Invoke(res.CloseStatusDescription ?? "closed");
                        return;
                    }
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                var bytes = ms.ToArray();
                if (res.MessageType == WebSocketMessageType.Binary)
                {
                    if (MediaFrame.TryDecode(bytes, out var mf) && mf.Kind == MediaKind.VoiceOut)
                        VoiceOutReceived?.Invoke(mf);
                    continue;
                }

                var env = JsonSerializer.Deserialize<Envelope>(bytes, WireJson.Options);
                if (env is null) continue;
                DispatchEnvelope(env);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Disconnected?.Invoke(ex.Message);
        }
    }

    private void DispatchEnvelope(Envelope env)
    {
        switch (env.Type)
        {
            case "computer.label.updated":
                if (env.Data.Deserialize<LabelUpdatedData>(WireJson.Options) is { } lbl) LabelUpdated?.Invoke(lbl);
                break;
            case "computer.commands":
                if (env.Data.Deserialize<CommandsData>(WireJson.Options) is { } cmds) CommandsReceived?.Invoke(cmds);
                break;
            case "computer.safety.started":
                if (env.Data.Deserialize<SafetyEventData>(WireJson.Options) is { } ss) SafetyStarted?.Invoke(ss);
                break;
            case "computer.safety.finished":
                if (env.Data.Deserialize<SafetyEventData>(WireJson.Options) is { } sf) SafetyFinished?.Invoke(sf);
                break;
            case "confirm.request":
                if (env.Data.Deserialize<ConfirmRequestData>(WireJson.Options) is { } cf) ConfirmRequested?.Invoke(cf);
                break;
            case "say":
                if (env.Data.Deserialize<SayData>(WireJson.Options) is { } say) Said?.Invoke(say);
                break;
            case "error":
                if (env.Data.Deserialize<ErrorData>(WireJson.Options) is { } err) ErrorReceived?.Invoke(err);
                break;
            case "task.updated":
                if (env.Data.Deserialize<TaskUpdatedData>(WireJson.Options) is { } tu) TaskUpdated?.Invoke(tu);
                break;
            case "ink.draw":
                if (env.Data.Deserialize<InkDrawData>(WireJson.Options) is { } ink) InkDrawReceived?.Invoke(ink);
                break;
            case "live.state":
                if (env.Data.Deserialize<LiveStateData>(WireJson.Options) is { } ls) LiveStateChanged?.Invoke(ls);
                break;
            case "live.transcript":
                if (env.Data.Deserialize<LiveTranscriptData>(WireJson.Options) is { } lt) LiveTranscriptReceived?.Invoke(lt);
                break;
            case "ax.query":
                if (env.Data.Deserialize<AxQueryData>(WireJson.Options) is { } axq) AxQueryReceived?.Invoke(axq);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _rxCts?.Cancel();
        if (_ws.State == WebSocketState.Open)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token);
            }
            catch { }
        }
        if (_rxLoop is not null)
        {
            try { await _rxLoop; } catch { }
        }
        _rxCts?.Dispose();
        _ws.Dispose();
        _sendLock.Dispose();
    }
}
