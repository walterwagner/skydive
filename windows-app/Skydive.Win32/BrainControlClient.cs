using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive.Win32;

/// <summary>
/// Lightweight client for the Python brain's authenticated loopback control channel
/// (~/.freefall/control-<port>.json). Used for fast local voice transcription (`parakeet:v3`).
/// </summary>
public static class BrainControlClient
{
    public static async Task<(string Text, bool IsInstant, string Backend)> TranscribeAsync(
        int brainPort,
        byte[] pcm16Bytes,
        int sampleRate = 16000,
        CancellationToken ct = default)
    {
        if (pcm16Bytes.Length == 0) return ("", false, "");

        var controlFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".freefall",
            $"control-{brainPort}.json");

        if (!File.Exists(controlFile))
            throw new InvalidOperationException("Canal de controle do cérebro não encontrado.");

        var ep = JsonNode.Parse(await File.ReadAllTextAsync(controlFile, Encoding.UTF8, ct))?.AsObject()
            ?? throw new InvalidOperationException("Arquivo de controle inválido.");
        var port = ep["port"]!.GetValue<int>();
        var token = ep["token"]!.GetValue<string>();

        using var tcp = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));
        await tcp.ConnectAsync("127.0.0.1", port, timeoutCts.Token);

        await using var stream = tcp.GetStream();
        var req = new JsonObject
        {
            ["op"] = "transcribe",
            ["token"] = token,
            ["pcm_b64"] = Convert.ToBase64String(pcm16Bytes),
            ["rate"] = sampleRate
        };
        var payload = Encoding.UTF8.GetBytes(req.ToJsonString() + "\n");
        await stream.WriteAsync(payload, timeoutCts.Token);
        await stream.FlushAsync(timeoutCts.Token);

        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var line = await reader.ReadLineAsync(timeoutCts.Token)
            ?? throw new IOException("Sem resposta do canal de transcrição.");

        var resp = JsonNode.Parse(line)?.AsObject();
        if (resp?["error"] is { } err)
            throw new InvalidOperationException(err.GetValue<string>());

        var val = resp?["value"]?.AsObject();
        var text = val?["text"]?.GetValue<string>() ?? "";
        var isInstant = val?["instant"]?.GetValue<bool>() ?? false;
        var backend = val?["backend"]?.GetValue<string>() ?? "";
        return (text, isInstant, backend);
    }
}
