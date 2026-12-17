using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Skydive.Core.Acp;
using Skydive.Core.Protocol;
using Xunit;

namespace Skydive.Core.Tests;

public sealed class EndToEndIntegrationTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "pyproject.toml")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Repo root not found.");
    }

    private static int GetFreePort()
    {
        using var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task BrainClient_RealPythonBrain_HmacAuth_And_PortugueseInstantCommand()
    {
        var root = FindRepoRoot();
        var py = Path.Combine(root, ".venv", "Scripts", "python.exe");
        if (!File.Exists(py)) return; // skip if venv absent

        var port = GetFreePort();
        var token = OwnerAuth.GenerateToken();
        var psi = new ProcessStartInfo
        {
            FileName = py,
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-B");
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("freefall.cli");
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add("127.0.0.1");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString());
        psi.ArgumentList.Add("--provider");
        psi.ArgumentList.Add("fake:demo");
        psi.ArgumentList.Add("--decider");
        psi.ArgumentList.Add("local");
        psi.Environment[OwnerAuth.EnvVar] = token;
        psi.Environment["FREEFALL_EXIT_WITH_APP"] = "1";

        using var proc = Process.Start(psi)!;
        try
        {
            // Wait for port readiness
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var tcp = new TcpClient();
                    await tcp.ConnectAsync("127.0.0.1", port);
                    break;
                }
                catch { await Task.Delay(120); }
            }

            // 1. Connect with valid mutual HMAC-SHA256 owner proof
            await using var client = new BrainClient();
            var cmdTcs = new TaskCompletionSource<CommandsData>();
            client.CommandsReceived += c => cmdTcs.TrySetResult(c);

            var handshake = new SessionCreateData(
                Client: "Skydive.Test/0.2",
                Displays: [new DisplayInfo(1, 1920, 1080, 1.0, [0, 0])],
                Modes: ["dry-run", "background", "drive", "guide"],
                Mode: "dry-run",
                InputBackend: "dry-run",
                TargetApp: null,
                Capabilities: ["ax.query", "ax.elements", "draw"],
                DriveConsent: false,
                Capture: "screen",
                Confirmations: true,
                Platform: "windows",
                AppNotes: false,
                OwnerNonce: null,
                OwnerProof: null);

            var created = await client.ConnectAsync($"ws://127.0.0.1:{port}/v1/session", handshake, token);
            Assert.False(string.IsNullOrEmpty(created.Session));
            Assert.False(string.IsNullOrEmpty(created.OwnerProof));

            // 2. Push a real Pillow-valid 16x16 JPEG frame
            byte[] jpeg16 = Convert.FromBase64String(
                "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAAQABADASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDyaiiivUOM/9k=");
            await client.SendEventAsync("media.frame.meta", new FrameMetaData(1, 16, 16, 1, 1.0, Captured: client.SessionNowSeconds));
            await client.SendBinaryAsync(MediaKind.ScreenFrame, 1, jpeg16);

            // 3. Send a Portuguese instant command (runs offline in ~1 ms without any LLM!)
            await client.SendTextRequestAsync("rolar para baixo 3");
            var batch = await cmdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEmpty(batch.Cmds);
            Assert.StartsWith("scroll ", batch.Cmds[0].Line);
            Assert.EndsWith(" 0 360", batch.Cmds[0].Line);

            // 4. Verify an unauthorized client with wrong token is rejected by the brain
            await using var rogue = new BrainClient();
            await Assert.ThrowsAnyAsync<Exception>(() =>
                rogue.ConnectAsync($"ws://127.0.0.1:{port}/v1/session", handshake, OwnerAuth.GenerateToken()));
        }
        finally
        {
            // Close stdin -> triggers graceful Windows shutdown in exit_with_app
            try { proc.StandardInput.Close(); } catch { }
            if (!proc.WaitForExit(4000))
                try { proc.Kill(entireProcessTree: true); } catch { }
        }

        // Verify control-<port>.json was cleaned up gracefully on Windows!
        var controlPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".freefall", $"control-{port}.json");
        Assert.False(File.Exists(controlPath), $"Stale Windows control file leaked: {controlPath}");
    }

    [Fact]
    public async Task AgyAcpClient_RealOfficialAgyInitializeAndSessionNew()
    {
        var agy = AgyAcpClient.FindAgyExecutable();
        if (agy is null) return;
        var root = FindRepoRoot();
        var py = Path.Combine(root, ".venv", "Scripts", "python.exe");
        if (!File.Exists(py)) return;

        await using var acp = new AgyAcpClient();
        var mcp = new AcpMcpServer(
            Name: "freefall",
            Command: py,
            Args: ["-m", "freefall.cli", "mcp"],
            Env: new Dictionary<string, string> { ["FREEFALL_PORT"] = "18766" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await acp.StartAsync(agy, root, [mcp], cts.Token);
        Assert.True(acp.IsRunning);
        Assert.False(string.IsNullOrEmpty(acp.SessionId));
    }
}
