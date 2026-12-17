using System.Text.RegularExpressions;

namespace Skydive.Core.Commands;

public enum FastLocalActionKind
{
    MediaPlayPause,
    VolumeUp,
    VolumeDown,
    VolumeMute,
    MediaNextTrack,
    MediaPrevTrack,
    ShowDesktop,
    MaximizeWindow,
    MinimizeWindow,
    SwitchWindow,
    CloseWindow,
    OpenApp,
    ScrollDown,
    ScrollUp
}

public sealed record FastLocalAction(
    FastLocalActionKind Kind,
    string Description,
    string? Target = null);

/// <summary>
/// Matches short, strictly unambiguous media, window, and single-app open commands
/// so they execute locally in &lt;20 ms (bypassing the AI turn queue even while the
/// agent is busy). Multi-step or conditional sentences always return null so the
/// full LLM handles them.
/// </summary>
public static class FastLocalCommands
{
    private static readonly Regex LeadFiller = new(
        @"^(?:(?:ok(?:ay)?|vamos\s+l[aá]|ent[aã]o|agora|ei|hey|oi|skydive|por\s+favor|pfv|voc[eê]\s+pode|pode|d[aá]\s+para|consegue)[\s,.:!?-]+)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailFiller = new(
        @"(?:[\s,.:!?-]+(?:por\s+favor|pfv|por\s+gentileza|a[ií]|agora|j[aá]|please|right\s+now|now))+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Conjunctions / extra clauses that indicate a multi-step instruction for the LLM
    private static readonly Regex MultiStepGuard = new(
        @"\b(?:e\s+(?:depois|coloca|abre|fecha|desenha|faz|escreve|digita|pesquisa|busca|continua|deixa|me\s+avisa|muda|entra|acessa|conecta)|mas|por[eé]m|enquanto|depois|antes|quando|porque|se\s+|para\s+eu|pra\s+eu|and\s+then|while|after)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PlayPauseRx = new(
        @"^(?:(?:d[aá]|dar|d[eê]|aperta|clica\s+em)\s+)?(?:play|pause|pausa)(?:\s+(?:n[oa]|o|a)\s+(?:v[ií]deo|m[uú]sica|youtube|som|[aá]udio|player))?$|" +
        @"^(?:paus(?:a|ar|e)|toc(?:a|ar|e)|continu(?:a|ar|e)|retom(?:a|ar|e)|reproduz(?:ir|a)?)\s+(?:o\s+v[ií]deo|a\s+m[uú]sica|o\s+youtube|o\s+[aá]udio)$|" +
        @"^(?:play|pause|resume)\s+(?:the\s+)?(?:video|music|youtube|audio)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VolUpRx = new(
        @"^(?:(?:aument(?:a|ar|e)|sob(?:e|ir)|sub(?:a|ir))\s+(?:o\s+)?volume|mais\s+alto|volume\s+(?:up|mais))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VolDownRx = new(
        @"^(?:(?:abaix(?:a|ar|e)|baix(?:a|ar|e)|diminu(?:i|ir|a))\s+(?:o\s+)?volume|mais\s+baixo|volume\s+(?:down|menos))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VolMuteRx = new(
        @"^(?:mut(?:a|ar|e)|desmut(?:a|ar|e)|mudo|(?:tir(?:a|ar|e)|deslig(?:a|ar|e)|ativ(?:a|ar|e)|lig(?:a|ar|e))\s+o\s+som|sem\s+som|mute|unmute)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NextTrackRx = new(
        @"^(?:(?:pr[oó]xim[oa]|pass(?:a|ar|e)\s+(?:para|pra)\s+[oa]\s+pr[oó]xim[oa]|pul(?:a|ar|e)\s+[oa])\s+(?:v[ií]deo|m[uú]sica|faixa)|next\s+(?:track|song|video))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PrevTrackRx = new(
        @"^(?:(?:(?:v[ií]deo|m[uú]sica|faixa)\s+anterior|volt(?:a|ar|e)\s+(?:a\s+m[uú]sica|o\s+v[ií]deo|uma\s+faixa))|previous\s+(?:track|song|video))$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ShowDesktopRx = new(
        @"^(?:minimiz(?:a|ar|e)|escond(?:e|er|a))\s+(?:tudo|todas(?:\s+as\s+janelas)?)$|" +
        @"^(?:mostr(?:a|ar|e)|v[aá]\s+(?:para|pra)|vai\s+(?:para|pra))\s+(?:a\s+)?[aá]rea\s+de\s+trabalho$|" +
        @"^(?:minimize\s+all(?:\s+windows)?|show\s+(?:the\s+)?desktop)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MaximizeRx = new(
        @"^(?:maximiz(?:a|ar|e)(?:\s+(?:essa|esta|a)\s+(?:janela|tela))?|maximize(?:\s+(?:the|this)\s+window)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MinimizeWinRx = new(
        @"^(?:minimiz(?:a|ar|e)\s+(?:essa|esta|a)\s+(?:janela|tela)|minimize\s+(?:the|this)\s+window)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SwitchWinRx = new(
        @"^(?:(?:troc(?:a|ar|e)|altern(?:a|ar|e)|mud(?:a|ar|e))\s+(?:de\s+)?janela|volt(?:a|ar|e)\s+(?:para|pra)\s+a?\s*janela\s+anterior|alt\s*\+?\s*tab|switch\s+window|next\s+window)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CloseWinRx = new(
        @"^(?:fech(?:a|ar|e)\s+(?:essa|esta|a)\s+(?:janela|tela)|close\s+(?:the|this)\s+window)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ScrollDownRx = new(
        @"^(?:rol(?:a|ar|e)(?:\s+(?:um\s+pouco|um\s+pouquinho|mais))?(?:\s+(?:a\s+)?(?:tela|p[aá]gina))?(?:\s+(?:para|pra)\s+baixo)?(?:\s+mais)?|" +
        @"rol(?:a|ar|e)\s+mais(?:\s+(?:a\s+)?(?:tela|p[aá]gina))?|" +
        @"desc(?:e|er|a)(?:\s+(?:um\s+pouco|mais))?(?:\s+(?:a\s+)?(?:tela|p[aá]gina))?|" +
        @"scroll\s+down(?:\s+more)?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ScrollUpRx = new(
        @"^(?:rol(?:a|ar|e)(?:\s+(?:um\s+pouco|um\s+pouquinho|mais))?(?:\s+(?:a\s+)?(?:tela|p[aá]gina))?\s+(?:para|pra)\s+cima|" +
        @"sob(?:e|ir)|sub(?:a|ir))(?:\s+(?:um\s+pouco|mais))?(?:\s+(?:a\s+)?(?:tela|p[aá]gina))?$|" +
        @"^scroll\s+up(?:\s+more)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex OpenAppRx = new(
        @"^(?:abr(?:e|ir|a|o)|volt(?:a|ar|e)\s+(?:para|pra|pro)|vai\s+(?:para|pra|pro)|foc(?:a|ar|e)\s+(?:no|na|o|a)?|mostr(?:a|ar|e))\s+(?:(?:o|a|(?:a\s+)?janela\s+d[oa]|o\s+aplicativo|o\s+app)\s+)?([A-Za-z0-9À-ÿ][A-Za-z0-9À-ÿ .+\-]{1,28})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Words inside an `open` target that mean it's a nuanced AI task (not a plain app/window name)
    private static readonly Regex NonSimpleAppTarget = new(
        @"\b(?:skydive|sky\s*dive|nova|novo|outra|outro|guia|aba|site|p[aá]gina|arquivo|pasta|menu|configura|vpn|vm|servidor|projeto|v[ií]deo|e-?mail|mensagem|link|documento|planilha|com|para|pra|no|na|do|da|em|que)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static FastLocalAction? TryMatch(string? rawText, bool allowCloseWindow = true)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        var text = rawText.Trim();
        if (text.Length > 90 || MultiStepGuard.IsMatch(text))
            return null;

        // Strip punctuation & polite filler phrases from edges
        var clean = text.TrimEnd('.', '!', '?', '…', ' ');
        clean = LeadFiller.Replace(clean, "").Trim();
        clean = TrailFiller.Replace(clean, "").Trim();
        clean = clean.TrimEnd('.', '!', '?', '…', ' ');
        if (string.IsNullOrWhiteSpace(clean))
            return null;

        // Guard against long multi-clause phrases after stripping filler
        var wordCount = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        if (wordCount > 7)
            return null;

        if (PlayPauseRx.IsMatch(clean))
            return new(FastLocalActionKind.MediaPlayPause, "Play/Pause mídia (instantâneo)");

        if (VolUpRx.IsMatch(clean))
            return new(FastLocalActionKind.VolumeUp, "Aumentar volume (instantâneo)");

        if (VolDownRx.IsMatch(clean))
            return new(FastLocalActionKind.VolumeDown, "Diminuir volume (instantâneo)");

        if (VolMuteRx.IsMatch(clean))
            return new(FastLocalActionKind.VolumeMute, "Alternar mudo (instantâneo)");

        if (NextTrackRx.IsMatch(clean))
            return new(FastLocalActionKind.MediaNextTrack, "Próxima faixa/vídeo (instantâneo)");

        if (PrevTrackRx.IsMatch(clean))
            return new(FastLocalActionKind.MediaPrevTrack, "Faixa/vídeo anterior (instantâneo)");

        if (ShowDesktopRx.IsMatch(clean))
            return new(FastLocalActionKind.ShowDesktop, "Minimizar tudo / Área de trabalho (Win+D)");

        if (MaximizeRx.IsMatch(clean))
            return new(FastLocalActionKind.MaximizeWindow, "Maximizar janela (Win+Up)");

        if (MinimizeWinRx.IsMatch(clean))
            return new(FastLocalActionKind.MinimizeWindow, "Minimizar janela (Win+Down)");

        if (SwitchWinRx.IsMatch(clean))
            return new(FastLocalActionKind.SwitchWindow, "Trocar de janela (Alt+Tab)");

        if (allowCloseWindow && CloseWinRx.IsMatch(clean))
            return new(FastLocalActionKind.CloseWindow, "Fechar janela atual (Alt+F4)");

        if (ScrollUpRx.IsMatch(clean))
            return new(FastLocalActionKind.ScrollUp, "Rolar para cima (instantâneo)");

        if (ScrollDownRx.IsMatch(clean) && !clean.Equals("rola", StringComparison.OrdinalIgnoreCase))
            return new(FastLocalActionKind.ScrollDown, "Rolar para baixo (instantâneo)");

        var openMatch = OpenAppRx.Match(clean);
        if (openMatch.Success)
        {
            var target = openMatch.Groups[1].Value.Trim();
            var targetWords = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (targetWords.Length is >= 1 and <= 2 && !NonSimpleAppTarget.IsMatch(target))
            {
                // Normalize common Portuguese phonetic spellings for Antigravity
                if (target.Equals("anti gravity", StringComparison.OrdinalIgnoreCase)
                    || target.Equals("anti-gravity", StringComparison.OrdinalIgnoreCase))
                    target = "Antigravity";
                return new(FastLocalActionKind.OpenApp, $"Abrir/focar \"{target}\" (instantâneo)", target);
            }
        }

        return null;
    }
}
