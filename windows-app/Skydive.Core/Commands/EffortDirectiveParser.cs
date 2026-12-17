using System.Text.RegularExpressions;

namespace Skydive.Core.Commands;

public sealed record EffortDirective(
    bool IsStandalone,
    string? ModelId,
    string? ThoughtLevel,
    string CleanedPrompt,
    string HumanLabel);

/// <summary>
/// Parses Portuguese/English voice commands that either:
/// 1) Permanently change Skydive's own model/effort level ("muda o esforço do Skydive para médio"), OR
/// 2) Override effort for ONE single request ("faz uma logomarca da WW no esforço alto"),
///    automatically reverting to the normal default effort after that turn completes.
/// </summary>
public static class EffortDirectiveParser
{
    private static readonly Regex ExplicitlyTargetsAntigravityIde = new(
        @"(?<!n[aã]o\s+(?:[eé]\s+)?)\b(?:no|do)\s+antigravity\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StandaloneEffortRx = new(
        @"^(?:(?:ok(?:ay)?|ent[aã]o|agora|por\s+favor|voc[eê]\s+consegue|voc[eê]\s+pode|pode|consegue)[\s,]+)*" +
        @"(?:mud(?:a|ar|e)|alter(?:a|ar|e)|troc(?:a|ar|e)|coloc(?:a|ar|e)|bot(?:a|ar|e)|deix(?:a|ar|e)|set(?:a|ar)?|ativ(?:a|ar|e))\s+" +
        @"(?:o\s+)?(?:(?:seu\s+)?esfor[cç]o|n[ií]vel(?:\s+de\s+esfor[cç]o)?|modelo|racioc[ií]nio|skydive|neon|hydrogen|carbon|orchestrator)" +
        @"(?:\s+(?:do\s+(?:skydive|neon|meu\s+um|modelo)|no\s+skydive|aqui|dele|pr[oó]prio))*" +
        @"(?:\s+(?:para|pra|em|no|pro))?\s+" +
        @"(?<level>extra[\s-]*high|extra[\s-]*alto|m[aá]ximo|high|alto|m[eé]dio|medium|low|baixo|r[aá]pido|neon|hydrogen|carbon|orchestrator)" +
        @"(?:\s+(?:no\s+skydive|por\s+favor|pfv|aqui))?[.!?\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StandaloneModelSwitchRx = new(
        @"^(?:(?:ok(?:ay)?|agora|pode)[\s,]+)*(?:us(?:a|ar|e)|mud(?:a|ar|e)\s+(?:para|pra)|troc(?:a|ar|e)\s+(?:para|pra))\s+(?:o\s+)?(?<model>neon|hydrogen|carbon|orchestrator)(?:\s+(?:no\s+)?(?<level>extra[\s-]*high|extra[\s-]*alto|m[aá]ximo|high|alto|m[eé]dio|medium|low|baixo|r[aá]pido))?(?:\s+no\s+skydive|\s+por\s+favor)?[.!?\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Inline one-shot effort modifier inside a real task request:
    // e.g. "Agora faz uma logomarca da WW no esforço alto", "Analisa esse bug com esforço médio"
    private static readonly Regex InlineOneShotEffortRx = new(
        @"(?:,?\s*|\b)(?:usando|com|no|em|na|para|pra)\s+(?:o\s+)?(?:esfor[cç]o|n[ií]vel|modo)\s+(?<level>extra[\s-]*high|extra[\s-]*alto|m[aá]ximo|high|alto|m[eé]dio|medium|low|baixo)(?:\s+s[oó]\s+(?:nessa|neste|nesse|essa|esse)\s+(?:pedido|solicita[cç][aã]o|vez|tarefa))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingOneShotEffortRx = new(
        @"(?:,?\s+)(?:s[oó]\s+(?:nessa|nesse|essa|esse)\s+(?:pedido|solicita[cç][aã]o|vez)\s+)?(?:no\s+)?esfor[cç]o\s+(?<level>extra[\s-]*high|extra[\s-]*alto|m[aá]ximo|high|alto|m[eé]dio|medium|low|baixo)\s*[.!?]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static EffortDirective? TryParse(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var text = rawText.Trim();

        // Never intercept if the user explicitly wants to change the Antigravity IDE app's UI
        if (ExplicitlyTargetsAntigravityIde.IsMatch(text)
            && !text.Contains("skydive", StringComparison.OrdinalIgnoreCase))
            return null;

        // 1. Standalone permanent model switch (e.g. "usa o Carbon", "muda para o Neon alto")
        var ms = StandaloneModelSwitchRx.Match(text);
        if (ms.Success && NormalizeModel(ms.Groups["model"].Value) is { } modelId)
        {
            var level = NormalizeLevel(ms.Groups["level"].Value)
                ?? (modelId == "gemini-4-carbon" ? "medium" : "low");
            return new EffortDirective(
                IsStandalone: true,
                ModelId: modelId,
                ThoughtLevel: level,
                CleanedPrompt: "",
                HumanLabel: $"{FriendlyModel(modelId)} ({FriendlyLevel(level)})");
        }

        // 2. Standalone permanent effort change (e.g. "muda o esforço para médio", "coloca o esforço no alto")
        var se = StandaloneEffortRx.Match(text);
        if (se.Success)
        {
            var raw = se.Groups["level"].Value;
            var maybeModel = NormalizeModel(raw);
            if (maybeModel is not null)
            {
                var defLevel = maybeModel == "gemini-4-carbon" ? "medium" : "low";
                return new EffortDirective(true, maybeModel, defLevel, "", $"{FriendlyModel(maybeModel)} ({FriendlyLevel(defLevel)})");
            }
            var level = NormalizeLevel(raw);
            if (level is not null)
                return new EffortDirective(true, null, level, "", FriendlyLevel(level));
        }

        // 3. One-shot per-request effort override (e.g. "faz uma logomarca da WW no esforço alto")
        var inline = InlineOneShotEffortRx.Match(text);
        if (!inline.Success) inline = TrailingOneShotEffortRx.Match(text);
        if (inline.Success)
        {
            var level = NormalizeLevel(inline.Groups["level"].Value);
            if (level is not null)
            {
                var cleaned = (text[..inline.Index] + " " + text[(inline.Index + inline.Length)..]).Trim();
                cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim(' ', ',', ';');
                if (cleaned.Length >= 4)
                {
                    return new EffortDirective(
                        IsStandalone: false,
                        ModelId: null,
                        ThoughtLevel: level,
                        CleanedPrompt: cleaned,
                        HumanLabel: FriendlyLevel(level));
                }
            }
        }

        return null;
    }

    public static string? NormalizeLevel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var k = Regex.Replace(raw.Trim().ToLowerInvariant(), @"[\s-]+", "_");
        return k switch
        {
            "low" or "baixo" or "rapido" or "rápido" => "low",
            "medium" or "medio" or "médio" => "medium",
            "high" or "alto" => "high",
            "extra_high" or "extra_alto" or "maximo" or "máximo" => "extra_high",
            _ => null
        };
    }

    public static string? NormalizeModel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "neon" => "gemini-4-neon",
            "hydrogen" => "gemini-4-hydrogen",
            "carbon" => "gemini-4-carbon",
            "orchestrator" => "gemini-pro-orchestrator",
            _ => null
        };
    }

    public static string FriendlyLevel(string level) => level switch
    {
        "low" => "Low",
        "medium" => "Medium",
        "high" => "High",
        "extra_high" => "Extra High",
        _ => level
    };

    private static string FriendlyModel(string modelId) => modelId switch
    {
        "gemini-4-neon" => "Neon",
        "gemini-4-hydrogen" => "Hydrogen",
        "gemini-4-carbon" => "Carbon",
        "gemini-pro-orchestrator" => "Orchestrator",
        _ => modelId
    };
}
