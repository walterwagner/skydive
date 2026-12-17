using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Skydive.Core.Protocol;

namespace Skydive.Win32;

/// <summary>
/// Manages the lifecycle of the bundled Python brain (`python -m freefall.cli serve`)
/// bound to a Win32 Job Object (KILL_ON_JOB_CLOSE) with per-launch mutual HMAC owner auth.
/// </summary>
public sealed class BrainHostProcess : IDisposable
{
    private Process? _proc;
    private nint _jobHandle;
    private readonly List<string> _recentLines = [];
    private readonly object _logLock = new();

    public string OwnerToken { get; private set; } = "";
    public int Port { get; private set; } = 8765;
    public string WebSocketUrl => $"ws://127.0.0.1:{Port}/v1/session";
    public bool IsRunning => _proc is { HasExited: false };

    public event Action<string>? LogLine;

    public static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "pyproject.toml"))
                && Directory.Exists(Path.Combine(dir.FullName, "src", "freefall")))
                return dir.FullName;
            dir = dir.Parent;
        }
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "projetos", "skydive");
        return Directory.Exists(Path.Combine(fallback, "src", "freefall")) ? fallback : null;
    }

    public static string? FindPythonExecutable(string repoRoot)
    {
        var venvPy = Path.Combine(repoRoot, ".venv", "Scripts", "python.exe");
        return File.Exists(venvPy) ? venvPy : null;
    }

    public async Task StartAsync(
        string repoRoot,
        string pythonExe,
        int port,
        string provider,
        string decider,
        string stt,
        string sttLanguage,
        IReadOnlyDictionary<string, string> secretEnvVars,
        CancellationToken ct = default)
    {
        Port = port;
        OwnerToken = OwnerAuth.GenerateToken();

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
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
        if (!string.IsNullOrWhiteSpace(provider))
        {
            psi.ArgumentList.Add("--provider");
            psi.ArgumentList.Add(provider);
        }
        if (!string.IsNullOrWhiteSpace(decider))
        {
            psi.ArgumentList.Add("--decider");
            psi.ArgumentList.Add(decider);
        }
        if (!string.IsNullOrWhiteSpace(stt))
        {
            psi.ArgumentList.Add("--stt");
            psi.ArgumentList.Add(stt);
        }

        // Security hygiene: strip inherited provider API keys before injecting only user-configured ones
        var toRemove = psi.Environment.Keys
            .Where(k => k.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase)
                        || k.Equals("FREEFALL_OWNER_TOKEN", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var k in toRemove) psi.Environment.Remove(k);

        // Preserve GEMINI_API_KEY / OPENAI_API_KEY / OPENROUTER_API_KEY from user environment if not overridden in DPAPI store
        foreach (var envName in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "OPENROUTER_API_KEY", "DEEPSEEK_API_KEY", "OPENCODE_API_KEY" })
        {
            var existing = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(existing))
                psi.Environment[envName] = existing;
        }
        foreach (var (k, v) in secretEnvVars)
        {
            if (!string.IsNullOrWhiteSpace(v))
                psi.Environment[k] = v;
        }

        psi.Environment[OwnerAuth.EnvVar] = OwnerToken;
        // Win32 Job Object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) guarantees brain cleanup on crash/exit
        // without spawning a blocking stdin reader thread that deadlocks Windows UCRT + OpenBLAS/numpy.
        psi.Environment["FREEFALL_EXIT_WITH_APP"] = "0";
        psi.Environment["PYTHONUTF8"] = "1";
        if (!string.IsNullOrWhiteSpace(sttLanguage))
            psi.Environment["FREEFALL_STT_LANGUAGE"] = sttLanguage;

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Python brain process.");
        AttachKillOnCloseJob(_proc);

        _ = Task.Run(() => PumpLogsAsync(_proc.StandardOutput));
        _ = Task.Run(() => PumpLogsAsync(_proc.StandardError));

        // Wait up to 45 s for TCP listener on 127.0.0.1:<port> (includes one-time warm load of local ONNX STT)
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (_proc.HasExited)
            {
                string tail;
                lock (_logLock) tail = string.Join(Environment.NewLine, _recentLines.TakeLast(15));
                throw new InvalidOperationException($"Brain exited early (code {_proc.ExitCode}):\n{tail}");
            }
            if (await TryProbePortAsync(port, ct))
                return;
            await Task.Delay(150, ct);
        }
        throw new TimeoutException($"Python brain did not listen on 127.0.0.1:{port} within 45 seconds.");
    }

    private static async Task<bool> TryProbePortAsync(int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(250);
            await tcp.ConnectAsync("127.0.0.1", port, timeoutCts.Token);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void AttachKillOnCloseJob(Process proc)
    {
        _jobHandle = NativeMethods.CreateJobObjectW(0, null);
        if (_jobHandle == 0) return;

        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };
        var size = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (NativeMethods.SetInformationJobObject(_jobHandle, NativeMethods.JobObjectExtendedLimitInformation, ptr, (uint)size))
                NativeMethods.AssignProcessToJobObject(_jobHandle, proc.Handle);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    private async Task PumpLogsAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (_logLock)
                {
                    _recentLines.Add(line);
                    if (_recentLines.Count > 200) _recentLines.RemoveAt(0);
                }
                LogLine?.Invoke(line);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_proc is not null)
        {
            try { _proc.StandardInput.Close(); } catch { }
            try
            {
                if (!_proc.HasExited && !_proc.WaitForExit(1800))
                    _proc.Kill(entireProcessTree: true);
            }
            catch { }
            _proc.Dispose();
            _proc = null;
        }
        if (_jobHandle != 0)
        {
            NativeMethods.CloseHandle(_jobHandle);
            _jobHandle = 0;
        }
        try
        {
            var ctrl = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".freefall", $"control-{Port}.json");
            if (File.Exists(ctrl)) File.Delete(ctrl);
        }
        catch { }
    }
}
