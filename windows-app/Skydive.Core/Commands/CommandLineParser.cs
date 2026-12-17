using System.Globalization;
using System.Text;

namespace Skydive.Core.Commands;

public enum CommandCategory
{
    Action,
    ElementAction,
    Draw,
    NoInput
}

public sealed record ParsedCommand(
    string Verb,
    CommandCategory Category,
    string Raw,
    int? X = null,
    int? Y = null,
    int? X2 = null,
    int? Y2 = null,
    int? W = null,
    int? H = null,
    int? Radius = null,
    int? Dx = null,
    int? Dy = null,
    int? ElementId = null,
    int? StepNumber = null,
    int? Count = null,
    int? WaitMs = null,
    string? Button = null,
    string? Text = null,
    IReadOnlyList<string>? Keys = null,
    IReadOnlyList<(int X, int Y)>? Points = null,
    string? DrawId = null,
    string? Color = null,
    bool Keep = false,
    double? StrokeWidth = null,
    bool Straight = false
);

/// <summary>
/// Parses Freefall command and draw lines (both acting commands and Guide/overlay primitives).
/// </summary>
public static class CommandLineParser
{
    private static readonly HashSet<string> DrawVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "point", "circle", "box", "highlight", "ellipse", "line", "arrow",
        "stroke", "step", "label", "card", "text", "pen", "marker", "erase", "answer", "clear"
    };

    private static readonly HashSet<string> NoInputVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "say", "done", "note", "task", "inspect"
    };

    private static readonly HashSet<string> NamedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        "red", "orange", "yellow", "green", "mint", "teal", "cyan", "blue",
        "indigo", "purple", "pink", "brown", "gray", "white", "black"
    };

    public static bool IsDrawVerb(string verb) => DrawVerbs.Contains(verb);

    public static bool TryParse(string raw, out ParsedCommand? command, out string? error)
    {
        command = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\n') || raw.Contains('\r'))
        {
            error = "empty or multiline command";
            return false;
        }

        var tokens = Tokenize(raw.Trim(), out var tokErr);
        if (tokErr is not null || tokens.Count == 0)
        {
            error = tokErr ?? "empty command";
            return false;
        }

        var verb = tokens[0].Value.ToLowerInvariant();
        if (NoInputVerbs.Contains(verb))
        {
            var text = tokens.Count > 1 ? string.Join(" ", tokens.Skip(1).Select(t => t.Value)) : null;
            command = new ParsedCommand(verb, CommandCategory.NoInput, raw, Text: text);
            return true;
        }

        if (DrawVerbs.Contains(verb))
            return TryParseDraw(verb, raw, tokens, out command, out error);

        return TryParseAction(verb, raw, tokens, out command, out error);
    }

    private static bool TryParseAction(string verb, string raw, List<Token> tokens, out ParsedCommand? cmd, out string? err)
    {
        cmd = null;
        err = null;

        switch (verb)
        {
            case "move" when tokens.Count == 3 && TryInt(tokens[1], out var mx) && TryInt(tokens[2], out var my):
                cmd = new ParsedCommand("move", CommandCategory.Action, raw, X: mx, Y: my);
                return true;

            case "click" when tokens.Count >= 3 && TryInt(tokens[1], out var cx) && TryInt(tokens[2], out var cy):
            {
                var btn = "left";
                var count = 1;
                for (var i = 3; i < tokens.Count; i++)
                {
                    var t = tokens[i].Value.ToLowerInvariant();
                    if (t is "left" or "right" or "middle") btn = t;
                    else if (t.StartsWith('x') && int.TryParse(t[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 4)
                        count = n;
                    else { err = $"invalid click option '{t}'"; return false; }
                }
                cmd = new ParsedCommand("click", CommandCategory.Action, raw, X: cx, Y: cy, Button: btn, Count: count);
                return true;
            }

            case "double" when tokens.Count == 3 && TryInt(tokens[1], out var dx) && TryInt(tokens[2], out var dy):
                cmd = new ParsedCommand("double", CommandCategory.Action, raw, X: dx, Y: dy, Button: "left", Count: 2);
                return true;

            case "drag" when tokens.Count == 5
                && TryInt(tokens[1], out var d1) && TryInt(tokens[2], out var d2)
                && TryInt(tokens[3], out var d3) && TryInt(tokens[4], out var d4):
                cmd = new ParsedCommand("drag", CommandCategory.Action, raw, X: d1, Y: d2, X2: d3, Y2: d4);
                return true;

            case "scroll" when tokens.Count == 5
                && TryInt(tokens[1], out var sx) && TryInt(tokens[2], out var sy)
                && TryInt(tokens[3], out var sdx) && TryInt(tokens[4], out var sdy):
                cmd = new ParsedCommand("scroll", CommandCategory.Action, raw, X: sx, Y: sy, Dx: sdx, Dy: sdy);
                return true;

            case "type" when tokens.Count == 3 && TryElementId(tokens[1], out var tid):
                cmd = new ParsedCommand("el_type", CommandCategory.ElementAction, raw, ElementId: tid, Text: tokens[2].Value);
                return true;

            case "type" when tokens.Count >= 2:
            {
                var text = tokens.Count == 2 ? tokens[1].Value : string.Join(" ", tokens.Skip(1).Select(t => t.Value));
                cmd = new ParsedCommand("type", CommandCategory.Action, raw, Text: text);
                return true;
            }

            case "press" when tokens.Count == 2 && TryElementId(tokens[1], out var pid):
                cmd = new ParsedCommand("el_press", CommandCategory.ElementAction, raw, ElementId: pid);
                return true;

            case "press" when tokens.Count == 2:
            {
                var keys = tokens[1].Value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(k => k.ToLowerInvariant()).ToList();
                if (keys.Count == 0) { err = "empty key combo"; return false; }
                cmd = new ParsedCommand("press", CommandCategory.Action, raw, Keys: keys);
                return true;
            }

            case "focus" when tokens.Count == 2 && TryElementId(tokens[1], out var fid):
                cmd = new ParsedCommand("el_focus", CommandCategory.ElementAction, raw, ElementId: fid);
                return true;

            case "hold" when tokens.Count >= 2:
            {
                if (tokens[1].Value.Equals("mouse", StringComparison.OrdinalIgnoreCase))
                {
                    var btn = tokens.Count >= 3 ? tokens[2].Value.ToLowerInvariant() : "left";
                    cmd = new ParsedCommand("hold_mouse", CommandCategory.Action, raw, Button: btn);
                    return true;
                }
                cmd = new ParsedCommand("hold", CommandCategory.Action, raw, Keys: [tokens[1].Value.ToLowerInvariant()]);
                return true;
            }

            case "release" when tokens.Count >= 2:
            {
                if (tokens[1].Value.Equals("mouse", StringComparison.OrdinalIgnoreCase))
                {
                    var btn = tokens.Count >= 3 ? tokens[2].Value.ToLowerInvariant() : "left";
                    cmd = new ParsedCommand("release_mouse", CommandCategory.Action, raw, Button: btn);
                    return true;
                }
                cmd = new ParsedCommand("release", CommandCategory.Action, raw, Keys: [tokens[1].Value.ToLowerInvariant()]);
                return true;
            }

            case "wait" when tokens.Count == 2 && TryInt(tokens[1], out var ms) && ms >= 0:
                cmd = new ParsedCommand("wait", CommandCategory.Action, raw, WaitMs: Math.Min(ms, 30_000));
                return true;

            case "open" when tokens.Count >= 2:
            {
                var target = tokens.Count == 2 ? tokens[1].Value : string.Join(" ", tokens.Skip(1).Select(t => t.Value));
                cmd = new ParsedCommand("open", CommandCategory.Action, raw, Text: target);
                return true;
            }

            case "copy" when tokens.Count == 5
                && TryInt(tokens[1], out var kx) && TryInt(tokens[2], out var ky)
                && TryInt(tokens[3], out var kw) && TryInt(tokens[4], out var kh):
                cmd = new ParsedCommand("copy", CommandCategory.Action, raw, X: kx, Y: ky, W: kw, H: kh);
                return true;

            default:
                err = $"unrecognized or malformed command '{raw}'";
                return false;
        }
    }

    private static bool TryParseDraw(string verb, string raw, List<Token> tokens, out ParsedCommand? cmd, out string? err)
    {
        cmd = null;
        err = null;

        if (verb == "clear")
        {
            cmd = new ParsedCommand("clear", CommandCategory.Draw, raw);
            return true;
        }

        // Extract trailing draw options (@id, color=..., bare color, keep, width=..., straight, speed=..., icon=...)
        string? drawId = null;
        string? color = null;
        bool keep = false;
        double? width = null;
        bool straight = false;
        var pos = new List<Token>();

        for (var i = 1; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (!tok.Quoted)
            {
                var v = tok.Value;
                if (v.StartsWith('@') && v.Length >= 2) { drawId = v[1..]; continue; }
                if (v.Equals("keep", StringComparison.OrdinalIgnoreCase)) { keep = true; continue; }
                if (v.Equals("straight", StringComparison.OrdinalIgnoreCase)) { straight = true; continue; }
                if (v.StartsWith("color=", StringComparison.OrdinalIgnoreCase)) { color = v[6..]; continue; }
                if (v.StartsWith("width=", StringComparison.OrdinalIgnoreCase) && double.TryParse(v[6..], NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
                { width = Math.Clamp(w, 1, 24); continue; }
                if (v.StartsWith("speed=", StringComparison.OrdinalIgnoreCase) || v.StartsWith("icon=", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (NamedColors.Contains(v) || (v.StartsWith('#') && (v.Length is 7 or 9) && !TryElementId(tok, out _)))
                { color = v; continue; }
            }
            pos.Add(tok);
        }

        ParsedCommand Make(int? x = null, int? y = null, int? x2 = null, int? y2 = null,
            int? w = null, int? h = null, int? r = null, int? el = null, int? step = null,
            string? text = null, List<(int, int)>? pts = null) =>
            new(verb, CommandCategory.Draw, raw, X: x, Y: y, X2: x2, Y2: y2, W: w, H: h,
                Radius: r, ElementId: el, StepNumber: step, Text: text, Points: pts,
                DrawId: drawId, Color: color, Keep: keep, StrokeWidth: width, Straight: straight);

        switch (verb)
        {
            case "erase":
                if (drawId is not null) { cmd = Make(); return true; }
                if (pos.Count >= 4 && TryInt(pos[0], out var ex) && TryInt(pos[1], out var ey) && TryInt(pos[2], out var ew) && TryInt(pos[3], out var eh))
                { cmd = Make(x: ex, y: ey, w: ew, h: eh); return true; }
                err = "invalid erase"; return false;

            case "point":
                if (pos.Count >= 1 && TryElementId(pos[0], out var pel))
                { cmd = Make(el: pel, text: pos.Count >= 2 ? pos[1].Value : null); return true; }
                if (pos.Count >= 2 && TryInt(pos[0], out var px) && TryInt(pos[1], out var py))
                { cmd = Make(x: px, y: py, text: pos.Count >= 3 ? pos[2].Value : null); return true; }
                if (pos.Count == 1 && pos[0].Quoted)
                { cmd = Make(text: pos[0].Value); return true; }
                err = "invalid point"; return false;

            case "circle":
                if (pos.Count >= 1 && TryElementId(pos[0], out var cel))
                { cmd = Make(el: cel, text: pos.Count >= 2 ? pos[1].Value : null); return true; }
                if (pos.Count >= 3 && TryInt(pos[0], out var cx) && TryInt(pos[1], out var cy) && TryInt(pos[2], out var cr))
                { cmd = Make(x: cx, y: cy, r: cr, text: pos.Count >= 4 ? pos[3].Value : null); return true; }
                err = "invalid circle"; return false;

            case "box":
            case "highlight":
            case "ellipse":
                if (pos.Count >= 1 && TryElementId(pos[0], out var bel))
                { cmd = Make(el: bel, text: pos.Count >= 2 ? pos[1].Value : null); return true; }
                if (pos.Count >= 4 && TryInt(pos[0], out var bx) && TryInt(pos[1], out var by) && TryInt(pos[2], out var bw) && TryInt(pos[3], out var bh))
                { cmd = Make(x: bx, y: by, w: bw, h: bh, text: pos.Count >= 5 ? pos[4].Value : null); return true; }
                err = $"invalid {verb}"; return false;

            case "line":
            case "arrow":
                if (pos.Count >= 1 && TryElementId(pos[0], out var ael))
                { cmd = Make(el: ael, text: pos.Count >= 2 ? pos[1].Value : null); return true; }
                if (pos.Count >= 4 && TryInt(pos[0], out var x1) && TryInt(pos[1], out var y1) && TryInt(pos[2], out var x2) && TryInt(pos[3], out var y2))
                { cmd = Make(x: x1, y: y1, x2: x2, y2: y2, text: pos.Count >= 5 ? pos[4].Value : null); return true; }
                err = $"invalid {verb}"; return false;

            case "step":
                if (pos.Count >= 2 && TryInt(pos[0], out var k) && TryElementId(pos[1], out var sel))
                { cmd = Make(step: k, el: sel, text: pos.Count >= 3 ? pos[2].Value : null); return true; }
                if (pos.Count >= 3 && TryInt(pos[0], out var k2) && TryInt(pos[1], out var sx) && TryInt(pos[2], out var sy))
                { cmd = Make(step: k2, x: sx, y: sy, text: pos.Count >= 4 ? pos[3].Value : null); return true; }
                err = "invalid step"; return false;

            case "label":
            case "card":
            case "text":
                if (pos.Count >= 2 && TryElementId(pos[0], out var lel))
                { cmd = Make(el: lel, text: pos[1].Value); return true; }
                if (pos.Count >= 3 && TryInt(pos[0], out var lx) && TryInt(pos[1], out var ly))
                { cmd = Make(x: lx, y: ly, text: pos[2].Value); return true; }
                err = $"invalid {verb}"; return false;

            case "answer":
                if (pos.Count >= 2 && TryElementId(pos[0], out var anel))
                { cmd = Make(el: anel, text: pos[1].Value); return true; }
                if (pos.Count >= 3 && TryInt(pos[0], out var ax) && TryInt(pos[1], out var ay))
                { cmd = Make(x: ax, y: ay, text: pos[2].Value); return true; }
                if (pos.Count >= 1)
                { cmd = Make(text: pos[0].Value); return true; }
                err = "invalid answer"; return false;

            case "stroke":
            case "pen":
            case "marker":
            {
                if (pos.Count < 4 || pos.Count % 2 != 0) { err = $"invalid {verb}"; return false; }
                var pts = new List<(int, int)>();
                if (!TryInt(pos[0], out var curX) || !TryInt(pos[1], out var curY)) { err = $"invalid {verb}"; return false; }
                pts.Add((curX, curY));
                for (var i = 2; i < pos.Count; i += 2)
                {
                    if (!TryInt(pos[i], out var a) || !TryInt(pos[i + 1], out var b)) { err = $"invalid {verb}"; return false; }
                    if (verb == "stroke") pts.Add((a, b));
                    else { curX += a; curY += b; pts.Add((curX, curY)); }
                }
                cmd = Make(x: pts[0].Item1, y: pts[0].Item2, pts: pts);
                return true;
            }
        }

        err = $"unsupported draw verb '{verb}'";
        return false;
    }

    private static bool TryInt(Token tok, out int val)
    {
        val = 0;
        return !tok.Quoted && int.TryParse(tok.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    private static bool TryElementId(Token tok, out int id)
    {
        id = 0;
        return !tok.Quoted && tok.Value.Length >= 2 && tok.Value[0] == '#'
            && int.TryParse(tok.Value[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out id)
            && id >= 1;
    }

    private readonly record struct Token(string Value, bool Quoted);

    private static List<Token> Tokenize(string input, out string? error)
    {
        error = null;
        var list = new List<Token>();
        var i = 0;
        while (i < input.Length)
        {
            while (i < input.Length && char.IsWhiteSpace(input[i])) i++;
            if (i >= input.Length) break;

            if (input[i] == '"')
            {
                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < input.Length)
                {
                    var c = input[i++];
                    if (c == '\\' && i < input.Length)
                    {
                        var next = input[i++];
                        sb.Append(next switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '"' => '"', '\\' => '\\', _ => next });
                    }
                    else if (c == '"')
                    {
                        closed = true;
                        break;
                    }
                    else sb.Append(c);
                }
                if (!closed) { error = "unterminated string literal"; return []; }
                list.Add(new Token(sb.ToString(), true));
            }
            else
            {
                var start = i;
                while (i < input.Length && !char.IsWhiteSpace(input[i])) i++;
                list.Add(new Token(input[start..i], false));
            }
        }
        return list;
    }
}
