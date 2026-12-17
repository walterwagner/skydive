using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Skydive.Core.Commands;

public enum InterruptDecision
{
    /// <summary>Cancel active work now, merge user's refinement/correction into the goal, and redo cleanly.</summary>
    InterruptAndMerge,
    /// <summary>Cancel active work now and switch immediately to the new unrelated request.</summary>
    InterruptAndReplace,
    /// <summary>Let active work finish, then execute the new request next in order.</summary>
    QueueAfter,
    /// <summary>Pure exclamation or impatient nudge while work is already underway; let active work finish undisturbed.</summary>
    Ignore
}

/// <summary>
/// Intelligent mid-turn triage when the user speaks a new message while Skydive is already working.
/// Uses instant 0 ms local rules for unambiguous cases, and falls back to a fast (~350 ms) text-only
/// Gemini Flash Lite classifier for nuanced decisions so corrections/refinements immediately steer
/// the active work while sequential requests ("depois disso...") wait cleanly in order.
/// </summary>
public sealed class TurnInterruptTriage
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(2.5) };

    // Pure exclamations, filler, or impatient nudges while an action is already running
    // MUST NOT cancel the in-flight turn and throw away progress!
    private static readonly Regex IgnoreExclamationOrNudgeRx = new(
        @"^(?:meu\s+deus|nossa|caramba|putz|opa|eita|uau|beleza|show|ok(?:ay)?|legal|valeu|obrigado|obrigada|t[aá](?:\s+bom)?|calma|espera\s+a[ií])[\s,.:!?…]*$|" +
        @"^(?:vai(?:\s+logo)?|vai,\s*rola|anda(?:\s+logo)?|cad[eê]\b|por\s+que\s+(?:n[aã]o|ainda\s+n[aã]o)\b|ainda\s+n[aã]o(?:\s+foi)?|t[aá]\s+demorando)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit sequential follow-ups -> let the current job finish, then run next
    private static readonly Regex ExplicitQueueRx = new(
        @"^(?:(?:e\s+)?depois(?:\s+disso)?|quando\s+(?:terminar|acabar|ficar\s+pronto)|na\s+sequ[eê]ncia|em\s+seguida|assim\s+que\s+terminar|enquanto\s+isso)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit abandonment -> stop current task immediately and switch
    private static readonly Regex ExplicitReplaceRx = new(
        @"^(?:esquece(?:\s+isso)?|deixa\s+(?:para|pra)\s+l[aá]|cancela\s+(?:isso\s+)?e\s+|para\s+(?:isso\s+)?e\s+|muda\s+de\s+assunto|esquece\s+e\s+|em\s+vez\s+disso)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit correction / negative feedback / refinement on the active task -> stop & redo with correction
    private static readonly Regex ExplicitCorrectionRx = new(
        @"(?:^n[aã]o[\s,]+|\bn[aã]o\s+(?:[eé]|s[aã]o|muda|faz|fa[cç]a|era|quero)\b|\beu\s+falei\b|\bt[aá]\s+(?:feio|errado|ruim|horr[ií]vel)\b|\bficou\s+(?:feio|errado|ruim|horr[ií]vel)\b|\bfaz\s+direito\b|\bcorrig(?:e|ir|a)\b|\bmuda\s+(?:a\s+cor|para|pra)\b|\bna\s+verdade\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Fast 0 ms heuristic check. Returns null when ambiguous so the fast LLM classifier can decide.
    /// </summary>
    public static InterruptDecision? TryClassifyFast(string newMessage)
    {
        if (string.IsNullOrWhiteSpace(newMessage)) return InterruptDecision.Ignore;
        var text = newMessage.Trim();

        if (IgnoreExclamationOrNudgeRx.IsMatch(text))
            return InterruptDecision.Ignore;

        if (ExplicitQueueRx.IsMatch(text))
            return InterruptDecision.QueueAfter;

        if (ExplicitReplaceRx.IsMatch(text))
            return InterruptDecision.InterruptAndReplace;

        if (ExplicitCorrectionRx.IsMatch(text))
            return InterruptDecision.InterruptAndMerge;

        return null;
    }

    /// <summary>
    /// Classifies how a new user message should interact with the currently running task.
    /// </summary>
    public static async Task<InterruptDecision> ClassifyAsync(
        string activeTaskPrompt,
        string newMessage,
        string? geminiApiKey,
        CancellationToken ct = default)
    {
        var fast = TryClassifyFast(newMessage);
        if (fast is { } decided)
            return decided;

        if (string.IsNullOrWhiteSpace(geminiApiKey))
            return InterruptDecision.QueueAfter;

        try
        {
            var prompt =
                "You triage a desktop voice assistant's active task when the user speaks mid-task.\n" +
                $"Active task: \"{Truncate(activeTaskPrompt, 240)}\"\n" +
                $"New message: \"{Truncate(newMessage, 240)}\"\n" +
                "Reply with EXACTLY ONE token:\n" +
                "- INTERRUPT_MERGE : user is correcting, refining, criticizing, or adding a detail/constraint to the active task (must restart with this detail).\n" +
                "- INTERRUPT_REPLACE : user wants to abandon the active task and urgently do something else.\n" +
                "- QUEUE_AFTER : user wants this done AFTER the active task finishes, or asks a separate question without cancelling the active work.\n" +
                "- IGNORE : pure exclamation, reaction, or impatient nudge ('vai', 'cadê?', 'meu deus', 'por que não foi?') while the active task is already running — do NOT cancel or restart!";

            var payload = new JsonObject
            {
                ["contents"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray { new JsonObject { ["text"] = prompt } }
                    }
                },
                ["generationConfig"] = new JsonObject
                {
                    ["temperature"] = 0.0,
                    ["maxOutputTokens"] = 16
                }
            };

            using var req = new HttpRequestMessage(
                HttpMethod.Post,
                "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-goog-api-key", geminiApiKey);

            using var resp = await SharedHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return InterruptDecision.QueueAfter;

            var json = await resp.Content.ReadAsStringAsync(ct);
            var root = JsonNode.Parse(json);
            var parts = root?["candidates"]?[0]?["content"]?["parts"] as JsonArray;
            var reply = "";
            if (parts is not null)
            {
                foreach (var p in parts)
                {
                    if (p?["thought"]?.GetValue<bool>() == true) continue;
                    reply += p?["text"]?.GetValue<string>() ?? "";
                }
            }
            var token = reply.Trim().ToUpperInvariant();
            if (token.Contains("IGNORE")) return InterruptDecision.Ignore;
            if (token.Contains("INTERRUPT_MERGE")) return InterruptDecision.InterruptAndMerge;
            if (token.Contains("INTERRUPT_REPLACE")) return InterruptDecision.InterruptAndReplace;
            if (token.Contains("QUEUE_AFTER")) return InterruptDecision.QueueAfter;
        }
        catch
        {
            // Fast timeout or offline: never block the user, default safely to QueueAfter
        }

        return InterruptDecision.QueueAfter;
    }

    public static string MergePrompts(string activePrompt, string refinement) =>
        $"{activePrompt.Trim()}\n[Atualização/correção imediata do usuário]: {refinement.Trim()}";

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";
}
