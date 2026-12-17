namespace Skydive.Core.Safety;

public enum AgentMode
{
    DryRun,
    Background,
    Drive,
    Guide
}

public static class AgentModeExtensions
{
    public static string ToWire(this AgentMode mode) => mode switch
    {
        AgentMode.DryRun => "dry-run",
        AgentMode.Background => "background",
        AgentMode.Drive => "drive",
        AgentMode.Guide => "guide",
        _ => "dry-run"
    };

    public static AgentMode ParseWire(string? wire) => wire?.ToLowerInvariant() switch
    {
        "background" => AgentMode.Background,
        "drive" => AgentMode.Drive,
        "guide" => AgentMode.Guide,
        _ => AgentMode.DryRun
    };

    public static bool AllowsUserTakeover(this AgentMode mode) =>
        mode is AgentMode.Drive or AgentMode.DryRun;
}

public enum EngineKind
{
    /// <summary>Official unmodified Antigravity harness via `agy acp` + MCP (Google AI Ultra safe).</summary>
    AntigravityAcp,
    /// <summary>Direct Freefall streaming brain (`freefall serve`, Gemini / OpenAI / OpenCode Go / Ollama).</summary>
    FreefallDirect
}
