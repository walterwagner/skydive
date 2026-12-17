using System.Text.RegularExpressions;
using Skydive.Core.Acp;

namespace Skydive.Core.Safety;

public enum AcpPermissionDecision
{
    AllowAlways,
    AllowOnce,
    AskUser
}

/// <summary>
/// Evaluates Antigravity ACP tool permission requests so normal, safe operations
/// run seamlessly without nagging popups while destructive, elevated, or sensitive
/// commands ALWAYS pause for explicit human confirmation.
/// </summary>
public static class AcpPermissionPolicy
{
    // Commands/paths that ALWAYS require explicit human confirmation — even in Fluid mode.
    private static readonly Regex DangerousCommandRegex = new(
        @"(?ix)" +
        // Destructive file / disk / partition ops
        @"(?:\b(?:rm\s+-[a-z]*[rf]|remove-item|rmdir|deltree|diskpart|format-volume|clear-disk|initialize-disk|remove-partition|remove-volume|cipher|vssadmin)\b" +
        @"|(?:^|[;&|\s])(?:del|erase|rd)(?:\.exe)?\s+" +
        // System power, security, firewall, registry, process kill
        @"|\b(?:shutdown|stop-computer|restart-computer|bcdedit|taskkill|stop-process|set-mppreference|add-mppreference)\b" +
        @"|\breg(?:\.exe)?\s+(?:delete|add|import)\b" +
        @"|\bnetsh\s+advfirewall\b" +
        // Obfuscated / remote shell execution
        @"|\b(?:invoke-expression|iex)\b" +
        @"|-(?:enc|encodedcommand)\b" +
        @"|\b(?:curl|wget|irm|invoke-restmethod|iwr)\b[^\r\n]*\|\s*(?:ba?sh|sh|zsh|pwsh|powershell|iex)\b" +
        // Destructive infra / DB / generic credential or key paths
        @"|\bterraform\s+(?:destroy|apply)\b" +
        @"|\bdrop\s+(?:table|database|schema)\b" +
        @"|\b(?:id_rsa|id_ed25519|secrets\.dat|credentials\.json)\b" +
        @"|\bauth[-_][a-z0-9_-]*\.txt\b)",
        RegexOptions.Compiled);

    // Pure read-only PowerShell / shell inspection prefixes safe even in Conservative mode.
    private static readonly Regex ReadOnlyShellRegex = new(
        @"^\s*(?:Get-(?:ChildItem|Process|Service|NetAdapter|NetIPAddress|NetRoute|Content|Item|Location|Date|Host|CimInstance)|" +
        @"Select-(?:Object|String)|Where-Object|Test-(?:Path|NetConnection|Connection)|Find-NetRoute|Resolve-DnsName|" +
        @"dir|ls|pwd|whoami|hostname|ipconfig|where\.exe|git\s+(?:status|log|diff|branch))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ShellWriteChainRegex = new(
        @"(?:[>|&]|Set-Content|Out-File|Add-Content|New-Item|Copy-Item|Move-Item|Rename-Item|Start-Process|Stop-Service|Restart-Service)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static AcpPermissionDecision Evaluate(AcpPermissionRequest request, bool requireAllConfirmations)
    {
        var title = request.ToolTitle ?? "";
        var kind = request.ToolKind ?? "";

        // 1. Freefall MCP tools already go through Freefall's own SafetyGate + hard deny rules.
        if (title.Contains("freefall", StringComparison.OrdinalIgnoreCase))
            return AcpPermissionDecision.AllowAlways;

        // 2. Hard danger check: destructive/sensitive commands ALWAYS prompt the user.
        if (DangerousCommandRegex.IsMatch(title))
            return AcpPermissionDecision.AskUser;

        // 3. Pure read/search tools are safe in both Fluid and Conservative modes.
        if (IsReadOnlyTool(title, kind))
            return AcpPermissionDecision.AllowOnce;

        // 4. In Fluid mode (default, OpenAI Skydive style), allow non-destructive tools once
        //    (never allow_always on generic shell/edit tools, so future dangerous commands are still checked!).
        return requireAllConfirmations
            ? AcpPermissionDecision.AskUser
            : AcpPermissionDecision.AllowOnce;
    }

    public static string? SelectOptionId(
        IReadOnlyList<(string OptionId, string Name, string Kind)> options,
        AcpPermissionDecision decision,
        bool userApproved = false)
    {
        if (options.Count == 0) return null;

        if (decision == AcpPermissionDecision.AllowAlways)
        {
            var always = options.FirstOrDefault(o =>
                o.Kind.Contains("allow_always", StringComparison.OrdinalIgnoreCase)
                || o.Name.Contains("always", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(always.OptionId)) return always.OptionId;
        }

        if (decision is AcpPermissionDecision.AllowAlways or AcpPermissionDecision.AllowOnce || userApproved)
        {
            var once = options.FirstOrDefault(o =>
                o.Kind.Contains("allow_once", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(once.OptionId)) return once.OptionId;

            var anyAllow = options.FirstOrDefault(o =>
                o.Kind.Contains("allow", StringComparison.OrdinalIgnoreCase)
                || o.Name.Contains("Allow", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(anyAllow.OptionId)) return anyAllow.OptionId;
        }

        var reject = options.FirstOrDefault(o =>
            o.Kind.Contains("reject", StringComparison.OrdinalIgnoreCase)
            || o.Name.Contains("Reject", StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrEmpty(reject.OptionId) ? null : reject.OptionId;
    }

    private static bool IsReadOnlyTool(string title, string kind)
    {
        if (kind.Equals("read", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("search", StringComparison.OrdinalIgnoreCase)
            || kind.Equals("fetch", StringComparison.OrdinalIgnoreCase))
            return true;

        if (title.StartsWith("File ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Read ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("List ", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("Search ", StringComparison.OrdinalIgnoreCase))
            return true;

        // Safe read-only shell command(s) (allow harmless pipelines into Select/Where/Format)
        var segments = title.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length > 0 && segments.All(seg =>
        {
            if (!ReadOnlyShellRegex.IsMatch(seg)) return false;
            var strippedSafePipes = Regex.Replace(
                seg,
                @"\|\s*(?:Select-Object|Where-Object|Format-Table|Format-List|Sort-Object|Measure-Object|Out-String)\b",
                " ",
                RegexOptions.IgnoreCase);
            return !ShellWriteChainRegex.IsMatch(strippedSafePipes);
        }))
        {
            return true;
        }

        return false;
    }
}
