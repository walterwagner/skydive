using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive.Core.Acp;

public sealed record AcpMcpServer(
    string Name,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Env = null
);

public sealed record AcpConfigOption(
    string Id,
    string Name,
    string CurrentValue,
    IReadOnlyList<(string Value, string Name)> Options
);

public sealed record AcpPermissionRequest(
    JsonNode RequestId,
    string ToolTitle,
    string ToolKind,
    IReadOnlyList<(string OptionId, string Name, string Kind)> Options
);

/// <summary>
/// Official Agent Client Protocol (ACP v1) JSON-RPC 2.0 stdio client for the
/// unmodified Antigravity CLI (`agy acp`). Keeps 100% ToS compliance: never touches
/// OAuth tokens or proxies raw LLM endpoints; wraps the official harness as a desktop UI + MCP host.
/// </summary>
public sealed class AgyAcpClient : IAsyncDisposable
{
    private Process? _proc;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private CancellationTokenSource? _rxCts;
    private Task? _rxLoop;
    private long _nextId;

    public string? SessionId { get; private set; }
    public bool IsRunning => _proc is { HasExited: false } && SessionId is not null;
    public IReadOnlyList<AcpConfigOption> ConfigOptions { get; private set; } = [];

    public event Action<string>? TextChunkReceived;
    public event Action<string>? ThoughtChunkReceived;
    public event Action<string, string>? ToolCallUpdated; // (title, status)
    public event Action<string>? StatusLog;
    public event Func<AcpPermissionRequest, Task<string?>>? PermissionRequested;

    public static string? FindAgyExecutable()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var defaultPath = Path.Combine(userProfile, ".gemini", "bin", "agy.exe");
        if (File.Exists(defaultPath)) return defaultPath;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "agy.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public async Task StartAsync(
        string agyExecutablePath,
        string workingDirectory,
        IReadOnlyList<AcpMcpServer> mcpServers,
        CancellationToken ct = default)
    {
        if (!File.Exists(agyExecutablePath))
            throw new FileNotFoundException($"Antigravity CLI not found at '{agyExecutablePath}'.");

        var psi = new ProcessStartInfo
        {
            FileName = agyExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("acp");

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start agy acp.");
        _rxCts = new CancellationTokenSource();
        _rxLoop = Task.Run(() => ReadLoopAsync(_rxCts.Token));
        _ = Task.Run(() => DrainStderrAsync(_rxCts.Token));

        // 1. ACP initialize
        var initParams = new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "skydive-windows",
                ["version"] = "0.2.0"
            }
        };
        await SendRequestAsync("initialize", initParams, ct);

        // 2. ACP session/new with our Skydive/Freefall MCP server
        var mcpArr = new JsonArray();
        foreach (var srv in mcpServers)
        {
            var argsArr = new JsonArray();
            foreach (var a in srv.Args) argsArr.Add(a);
            var envArr = new JsonArray();
            if (srv.Env is not null)
            {
                foreach (var (k, v) in srv.Env)
                    envArr.Add(new JsonObject { ["name"] = k, ["value"] = v });
            }
            mcpArr.Add(new JsonObject
            {
                ["name"] = srv.Name,
                ["command"] = srv.Command,
                ["args"] = argsArr,
                ["env"] = envArr
            });
        }

        var sessionRes = await SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = workingDirectory,
            ["mcpServers"] = mcpArr
        }, ct);

        SessionId = sessionRes?["sessionId"]?.GetValue<string>()
            ?? throw new InvalidOperationException("agy acp session/new did not return a sessionId.");

        ParseConfigOptions(sessionRes);
        StatusLog?.Invoke($"Antigravity ACP conectado (sessão {SessionId[..Math.Min(8, SessionId.Length)]})");
    }

    /// <summary>
    /// Creates a fresh ACP session on the already-running `agy acp` process (&lt;150 ms)
    /// to purge accumulated old screenshots and keep latency fast and constant.
    /// </summary>
    public async Task ResetSessionAsync(
        string workingDirectory,
        IReadOnlyList<AcpMcpServer> mcpServers,
        CancellationToken ct = default)
    {
        if (_proc is null || _proc.HasExited)
            throw new InvalidOperationException("agy acp process is not running.");

        var mcpArr = new JsonArray();
        foreach (var srv in mcpServers)
        {
            var argsArr = new JsonArray();
            foreach (var a in srv.Args) argsArr.Add(a);
            var envArr = new JsonArray();
            if (srv.Env is not null)
            {
                foreach (var (k, v) in srv.Env)
                    envArr.Add(new JsonObject { ["name"] = k, ["value"] = v });
            }
            mcpArr.Add(new JsonObject
            {
                ["name"] = srv.Name,
                ["command"] = srv.Command,
                ["args"] = argsArr,
                ["env"] = envArr
            });
        }

        var sessionRes = await SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = workingDirectory,
            ["mcpServers"] = mcpArr
        }, ct);

        SessionId = sessionRes?["sessionId"]?.GetValue<string>()
            ?? throw new InvalidOperationException("agy acp session/new did not return a sessionId.");
        ParseConfigOptions(sessionRes);
    }

    public async Task SetConfigOptionAsync(string configId, string value, CancellationToken ct = default)
    {
        if (SessionId is null) return;
        var res = await SendRequestAsync("session/set_config_option", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["configId"] = configId,
            ["value"] = value
        }, ct);
        ParseConfigOptions(res);
    }

    public async Task<string> PromptAsync(
        string userPrompt,
        string modeInstruction,
        byte[]? screenshotJpeg = null,
        CancellationToken ct = default)
    {
        if (SessionId is null)
            throw new InvalidOperationException("ACP session not started.");

        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "text",
                ["text"] = $"{modeInstruction}\n\nPedido do usuário: {userPrompt}"
            }
        };

        if (screenshotJpeg is { Length: > 0 })
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(screenshotJpeg),
                ["mimeType"] = "image/jpeg"
            });
        }

        var res = await SendRequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = SessionId,
            ["prompt"] = content
        }, ct);

        return res?["stopReason"]?.GetValue<string>() ?? "end_turn";
    }

    public async Task CancelTurnAsync(CancellationToken ct = default)
    {
        if (SessionId is null) return;
        await SendNotificationAsync("session/cancel", new JsonObject
        {
            ["sessionId"] = SessionId
        }, ct);
    }

    private async Task<JsonNode?> SendRequestAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var msg = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = @params
        };

        try
        {
            await WriteLineAsync(msg.ToJsonString(), ct);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private Task SendNotificationAsync(string method, JsonObject @params, CancellationToken ct)
    {
        var msg = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = @params
        };
        return WriteLineAsync(msg.ToJsonString(), ct);
    }

    private async Task WriteLineAsync(string jsonLine, CancellationToken ct)
    {
        if (_proc is null || _proc.HasExited)
            throw new InvalidOperationException("agy acp process is not running.");
        await _writeLock.WaitAsync(ct);
        try
        {
            await _proc.StandardInput.WriteLineAsync(jsonLine.AsMemory(), ct);
            await _proc.StandardInput.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _proc is not null)
            {
                var line = await _proc.StandardOutput.ReadLineAsync(ct);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch { continue; }
                if (node is not JsonObject obj) continue;

                var hasMethod = obj.ContainsKey("method");
                var hasId = obj.ContainsKey("id");

                if (!hasMethod && hasId)
                {
                    // Response to our request
                    var id = obj["id"]!.GetValue<long>();
                    if (_pending.TryRemove(id, out var tcs))
                    {
                        if (obj["error"] is { } err)
                            tcs.TrySetException(new InvalidOperationException(err["message"]?.GetValue<string>() ?? err.ToJsonString()));
                        else
                            tcs.TrySetResult(obj["result"]);
                    }
                }
                else if (hasMethod && hasId)
                {
                    // Request from agent -> client (e.g. session/request_permission)
                    var method = obj["method"]!.GetValue<string>();
                    if (method == "session/request_permission")
                        _ = HandlePermissionRequestAsync(obj["id"]!.DeepClone(), obj["params"] as JsonObject);
                    else
                        await SendErrorResponseAsync(obj["id"]!.DeepClone(), -32601, $"Unsupported client method {method}");
                }
                else if (hasMethod)
                {
                    HandleNotification(obj["method"]!.GetValue<string>(), obj["params"] as JsonObject);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusLog?.Invoke($"ACP encerrado: {ex.Message}");
        }
        finally
        {
            foreach (var kv in _pending)
                kv.Value.TrySetException(new IOException("agy acp process exited."));
        }
    }

    private void HandleNotification(string method, JsonObject? @params)
    {
        if (method != "session/update" || @params?["update"] is not JsonObject upd) return;
        var kind = upd["sessionUpdate"]?.GetValue<string>();
        switch (kind)
        {
            case "agent_message_chunk":
                var txt = upd["content"]?["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(txt)) TextChunkReceived?.Invoke(txt);
                break;
            case "agent_thought_chunk":
                var th = upd["content"]?["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(th)) ThoughtChunkReceived?.Invoke(th);
                break;
            case "tool_call":
            case "tool_call_update":
                var title = upd["title"]?.GetValue<string>() ?? upd["toolCallId"]?.GetValue<string>() ?? "tool";
                var status = upd["status"]?.GetValue<string>() ?? "running";
                ToolCallUpdated?.Invoke(title, status);
                break;
            case "config_option_update":
                ParseConfigOptions(upd);
                break;
        }
    }

    private async Task HandlePermissionRequestAsync(JsonNode reqId, JsonObject? @params)
    {
        try
        {
            var toolCall = @params?["toolCall"] as JsonObject;
            var title = toolCall?["title"]?.GetValue<string>() ?? "tool";
            var kind = toolCall?["kind"]?.GetValue<string>() ?? "other";
            var options = new List<(string OptionId, string Name, string Kind)>();
            if (@params?["options"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonObject o)
                    {
                        options.Add((
                            o["optionId"]?.GetValue<string>() ?? "",
                            o["name"]?.GetValue<string>() ?? "",
                            o["kind"]?.GetValue<string>() ?? ""));
                    }
                }
            }

            string? chosen = null;
            if (PermissionRequested is not null)
                chosen = await PermissionRequested.Invoke(new AcpPermissionRequest(reqId, title, kind, options));

            // Default safe fallback: reject unless callback selected an option
            chosen ??= options.FirstOrDefault(o => o.Kind.Contains("reject", StringComparison.OrdinalIgnoreCase)).OptionId
                ?? options.LastOrDefault().OptionId;

            var reply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["result"] = new JsonObject
                {
                    ["outcome"] = string.IsNullOrEmpty(chosen)
                        ? new JsonObject { ["outcome"] = "cancelled" }
                        : new JsonObject { ["outcome"] = "selected", ["optionId"] = chosen }
                }
            };
            await WriteLineAsync(reply.ToJsonString(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            StatusLog?.Invoke($"Erro ao responder permissão ACP: {ex.Message}");
        }
    }

    private Task SendErrorResponseAsync(JsonNode reqId, int code, string message)
    {
        var reply = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = reqId,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        };
        return WriteLineAsync(reply.ToJsonString(), CancellationToken.None);
    }

    private void ParseConfigOptions(JsonNode? node)
    {
        if (node?["configOptions"] is not JsonArray arr) return;
        var list = new List<AcpConfigOption>();
        foreach (var item in arr)
        {
            if (item is not JsonObject o) continue;
            var id = o["id"]?.GetValue<string>();
            var name = o["name"]?.GetValue<string>() ?? id;
            var cur = o["currentValue"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
            var opts = new List<(string, string)>();
            if (o["options"] is JsonArray oArr)
            {
                foreach (var opt in oArr)
                {
                    if (opt is JsonObject oo && oo["value"]?.GetValue<string>() is { } ov)
                        opts.Add((ov, oo["name"]?.GetValue<string>() ?? ov));
                }
            }
            list.Add(new AcpConfigOption(id, name, cur, opts));
        }
        if (list.Count > 0) ConfigOptions = list;
    }

    private async Task DrainStderrAsync(CancellationToken ct)
    {
        if (_proc is null) return;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await _proc.StandardError.ReadLineAsync(ct);
                if (line is null) break;
            }
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _rxCts?.Cancel();
        if (_proc is not null)
        {
            try { _proc.StandardInput.Close(); } catch { }
            try
            {
                if (!_proc.HasExited && !_proc.WaitForExit(1500))
                    _proc.Kill(entireProcessTree: true);
            }
            catch { }
            _proc.Dispose();
            _proc = null;
        }
        if (_rxLoop is not null) { try { await _rxLoop; } catch { } }
        _rxCts?.Dispose();
        _writeLock.Dispose();
    }
}
