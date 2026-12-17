using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Skydive.Core.Safety;

namespace Skydive.Win32;

public sealed class AppSettings
{
    public EngineKind Engine { get; set; } = EngineKind.AntigravityAcp;
    public AgentMode DefaultMode { get; set; } = AgentMode.DryRun;
    public bool DriveConsent { get; set; } = false;
    public bool ConfirmationsEnabled { get; set; } = false;
    public bool StopOnMouseMove { get; set; } = false;
    public bool SpeakReplies { get; set; } = false;
    public string Language { get; set; } = "pt-BR";
    public string DirectProvider { get; set; } = "gemini:gemini-3.5-flash-lite";
    public string DirectDecider { get; set; } = "local";
    public string SttProvider { get; set; } = DefaultSttProvider();
    public string LiveProvider { get; set; } = "gemini-live:gemini-4-live";

    private static string DefaultSttProvider()
    {
        var hfHub = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "huggingface", "hub");
        if (Directory.Exists(Path.Combine(hfHub, "models--mobiuslabsgmbh--faster-whisper-large-v3-turbo")))
            return "faster-whisper:turbo";

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")))
            return "gemini:gemini-3.5-flash";

        var modelsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".freefall", "models");
        if (Directory.Exists(Path.Combine(modelsRoot, "whisper-small-quantized")))
            return "whisper:small";
        return "gemini:gemini-3.5-flash";
    }
    public string AcpModel { get; set; } = "gemini-4-neon";
    public string AcpThoughtLevel { get; set; } = "low";
    public int BrainPort { get; set; } = 8765;
}

/// <summary>
/// Stores non-secret preferences in %LOCALAPPDATA%\Skydive\settings.json and
/// API keys encrypted with Windows DPAPI (CurrentUser) in secrets.dat.
/// </summary>
public sealed class SecretStore
{
    private readonly string _dir;
    private readonly string _settingsPath;
    private readonly string _secretsPath;

    public SecretStore()
    {
        _dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skydive");
        Directory.CreateDirectory(_dir);
        _settingsPath = Path.Combine(_dir, "settings.json");
        _secretsPath = Path.Combine(_dir, "secrets.dat");
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath, Encoding.UTF8)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);
    }

    public Dictionary<string, string> LoadSecrets()
    {
        try
        {
            if (!File.Exists(_secretsPath)) return new();
            var encrypted = File.ReadAllBytes(_secretsPath);
            var plain = UnprotectDpapi(encrypted);
            if (plain is null) return new();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? new();
        }
        catch
        {
            return new();
        }
    }

    public void SaveSecrets(Dictionary<string, string> secrets)
    {
        var clean = secrets
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        var plain = JsonSerializer.SerializeToUtf8Bytes(clean);
        var encrypted = ProtectDpapi(plain);
        File.WriteAllBytes(_secretsPath, encrypted);
    }

    private static byte[] ProtectDpapi(byte[] plain)
    {
        var inBlob = new NativeMethods.DATA_BLOB { cbData = plain.Length, pbData = Marshal.AllocHGlobal(plain.Length) };
        try
        {
            Marshal.Copy(plain, 0, inBlob.pbData, plain.Length);
            if (!NativeMethods.CryptProtectData(ref inBlob, "Skydive Keys", 0, 0, 0, 0x01 /* CRYPTPROTECT_UI_FORBIDDEN */, out var outBlob))
                throw new InvalidOperationException($"DPAPI CryptProtectData failed (err={Marshal.GetLastWin32Error()}).");
            try
            {
                var res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { NativeMethods.LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    private static byte[]? UnprotectDpapi(byte[] encrypted)
    {
        var inBlob = new NativeMethods.DATA_BLOB { cbData = encrypted.Length, pbData = Marshal.AllocHGlobal(encrypted.Length) };
        try
        {
            Marshal.Copy(encrypted, 0, inBlob.pbData, encrypted.Length);
            if (!NativeMethods.CryptUnprotectData(ref inBlob, 0, 0, 0, 0, 0x01, out var outBlob))
                return null;
            try
            {
                var res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { NativeMethods.LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }
}
