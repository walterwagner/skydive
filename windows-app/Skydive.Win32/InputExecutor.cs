using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Skydive.Core.Commands;
using Skydive.Core.Protocol;
using Skydive.Core.Safety;

namespace Skydive.Win32;

/// <summary>
/// Executes validated Freefall commands across Dry-run, Guide, Background (UIA + PostMessageW),
/// and Drive (SendInput with ABNT2-aware VkKeyScanExW and 15 ms Unicode typing pacing).
/// </summary>
public sealed class InputExecutor
{
    public const int TypeGapMs = 15;

    private readonly UiaService _uia;
    private readonly WindowsAppResolver _appResolver = new();
    private readonly object _heldLock = new();
    private readonly HashSet<ushort> _heldVks = new();
    private readonly HashSet<string> _heldButtons = new();

    public nuint OwnEventTag { get; }

    public InputExecutor(UiaService uia)
    {
        _uia = uia;
        // Per-session unpredictable non-zero tag so other processes cannot spoof our input
        Span<byte> buf = stackalloc byte[8];
        RandomNumberGenerator.Fill(buf);
        var val = BitConverter.ToUInt64(buf) & 0x7FFF_FFFF_FFFF_FFFFUL;
        OwnEventTag = (nuint)(val == 0 ? 0x05C7_D1FEUL : val);
    }

    public List<string> HeldSummary
    {
        get
        {
            lock (_heldLock)
            {
                var list = new List<string>(_heldVks.Count + _heldButtons.Count);
                foreach (var b in _heldButtons) list.Add($"mouse:{b}");
                foreach (var vk in _heldVks) list.Add($"vk:0x{vk:X2}");
                return list;
            }
        }
    }

    public async Task<CommandResult> ExecuteAsync(
        WireCommand wireCmd,
        ParsedCommand cmd,
        AgentMode mode,
        bool driveConsent,
        CapturedFrame? lastFrame,
        nint privateTargetHwnd,
        double nowSeconds,
        CancellationToken ct)
    {
        if (cmd.Category == CommandCategory.NoInput)
            return new CommandResult(wireCmd.CmdId, true, nowSeconds, Observed: new() { ["via"] = "noop" });

        // Guide mode NEVER posts OS input, whatever the brain sends
        if (mode == AgentMode.Guide)
            return new CommandResult(wireCmd.CmdId, false, nowSeconds, Error: "guide mode never posts input");

        if (mode == AgentMode.DryRun)
        {
            return new CommandResult(wireCmd.CmdId, true, nowSeconds, Observed: new()
            {
                ["via"] = "dry-run",
                ["planned"] = new[] { cmd.Raw }
            });
        }

        if (mode == AgentMode.Drive && !driveConsent)
            return new CommandResult(wireCmd.CmdId, false, nowSeconds, Error: "drive mode requires explicit user consent in Settings");

        // Handle clipboard image copy (`copy X Y W H`)
        if (cmd.Verb == "copy" && wireCmd.Image?.Png is { Length: > 0 } b64)
        {
            try
            {
                var bytes = Convert.FromBase64String(b64);
                SetClipboardPng(bytes);
                return new CommandResult(wireCmd.CmdId, true, nowSeconds, Observed: new() { ["via"] = "noop" });
            }
            catch (Exception ex)
            {
                return new CommandResult(wireCmd.CmdId, false, nowSeconds, Error: $"clipboard_error: {ex.Message}");
            }
        }

        // Handle safe `open`
        if (cmd.Verb == "open" && !string.IsNullOrWhiteSpace(cmd.Text))
            return ExecuteOpen(wireCmd.CmdId, cmd.Text, nowSeconds);

        // Handle wait
        if (cmd.Verb == "wait" && cmd.WaitMs is { } ms)
        {
            await Task.Delay(ms, ct);
            return new CommandResult(wireCmd.CmdId, true, nowSeconds, Observed: new() { ["via"] = "noop" });
        }

        // Handle element commands (#N) via UIA first
        if (cmd.Category == CommandCategory.ElementAction && cmd.ElementId is { } elId)
        {
            var (ok, viaOrErr) = _uia.ExecuteElementAction(
                cmd.Verb, elId, cmd.Text, wireCmd.Element?.Table, backgroundMode: mode == AgentMode.Background);
            if (ok)
                return new CommandResult(wireCmd.CmdId, true, nowSeconds, Observed: new() { ["via"] = viaOrErr });
            return new CommandResult(wireCmd.CmdId, false, nowSeconds, Error: viaOrErr);
        }

        if (lastFrame is null && cmd.X.HasValue)
            return new CommandResult(wireCmd.CmdId, false, nowSeconds, Error: "no_frame_mapping");

        if (mode == AgentMode.Background)
            return ExecuteBackground(wireCmd.CmdId, cmd, lastFrame, privateTargetHwnd, nowSeconds);

        return await ExecuteDriveAsync(wireCmd.CmdId, cmd, lastFrame, nowSeconds, ct);
    }

    private CommandResult ExecuteOpen(string cmdId, string target, double nowSeconds)
    {
        try
        {
            var res = _appResolver.ResolveAndOpen(target);
            if (res.Ok)
            {
                return new CommandResult(cmdId, true, nowSeconds, Observed: new()
                {
                    ["via"] = res.Via,
                    ["target"] = res.Detail
                });
            }
            return new CommandResult(cmdId, false, nowSeconds, Error: res.Detail);
        }
        catch (Exception ex)
        {
            return new CommandResult(cmdId, false, nowSeconds, Error: $"open_failed: {ex.Message}");
        }
    }

    private CommandResult ExecuteBackground(string cmdId, ParsedCommand cmd, CapturedFrame? frame, nint targetHwnd, double nowSeconds)
    {
        if (targetHwnd == 0 || !NativeMethods.IsWindowVisible(targetHwnd))
            return new CommandResult(cmdId, false, nowSeconds, Error: "no_target_app");

        NativeMethods.GetWindowThreadProcessId(targetHwnd, out var targetPid);

        switch (cmd.Verb)
        {
            case "click":
            case "double":
            {
                var (sx, sy) = MapToScreen(cmd.X!.Value, cmd.Y!.Value, frame!);
                var pt = new NativeMethods.POINT { X = sx, Y = sy };
                var hit = NativeMethods.WindowFromPoint(pt);
                if (hit == 0) return new CommandResult(cmdId, false, nowSeconds, Error: "off_target_window");
                NativeMethods.GetWindowThreadProcessId(hit, out var hitPid);
                if (hitPid != targetPid) return new CommandResult(cmdId, false, nowSeconds, Error: "off_target_window");
                if (!NativeMethods.ScreenToClient(hit, ref pt)) return new CommandResult(cmdId, false, nowSeconds, Error: "off_target_window");

                nint lParam = ((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF);
                var (downMsg, upMsg, wBtn) = cmd.Button switch
                {
                    "right" => ((uint)NativeMethods.WM_RBUTTONDOWN, (uint)NativeMethods.WM_RBUTTONUP, (nint)0x0002),
                    "middle" => ((uint)NativeMethods.WM_MBUTTONDOWN, (uint)NativeMethods.WM_MBUTTONUP, (nint)0x0010),
                    _ => ((uint)NativeMethods.WM_LBUTTONDOWN, (uint)NativeMethods.WM_LBUTTONUP, (nint)0x0001)
                };
                var clicks = cmd.Count ?? 1;
                for (var i = 0; i < clicks; i++)
                {
                    NativeMethods.PostMessageW(hit, downMsg, wBtn, lParam);
                    NativeMethods.PostMessageW(hit, upMsg, 0, lParam);
                }
                return new CommandResult(cmdId, true, nowSeconds, Observed: new() { ["via"] = "pid-events" });
            }

            case "scroll":
            {
                var (sx, sy) = MapToScreen(cmd.X!.Value, cmd.Y!.Value, frame!);
                var pt = new NativeMethods.POINT { X = sx, Y = sy };
                var hit = NativeMethods.WindowFromPoint(pt);
                if (hit == 0) return new CommandResult(cmdId, false, nowSeconds, Error: "off_target_window");
                NativeMethods.GetWindowThreadProcessId(hit, out var hitPid);
                if (hitPid != targetPid) return new CommandResult(cmdId, false, nowSeconds, Error: "off_target_window");

                nint lParam = ((sy & 0xFFFF) << 16) | (sx & 0xFFFF);
                if (cmd.Dy is { } dy && dy != 0)
                {
                    var scaled = Math.Abs(dy) <= 24 ? -dy * 120 : -dy;
                    short delta = (short)Math.Clamp(scaled, -3600, 3600);
                    NativeMethods.PostMessageW(hit, NativeMethods.WM_MOUSEWHEEL, (nint)(delta << 16), lParam);
                }
                if (cmd.Dx is { } dx && dx != 0)
                {
                    var scaled = Math.Abs(dx) <= 24 ? dx * 120 : dx;
                    short delta = (short)Math.Clamp(scaled, -3600, 3600);
                    NativeMethods.PostMessageW(hit, NativeMethods.WM_MOUSEHWHEEL, (nint)(delta << 16), lParam);
                }
                return new CommandResult(cmdId, true, nowSeconds, Observed: new() { ["via"] = "pid-events" });
            }

            case "type" when cmd.Text is not null:
            {
                var focus = ResolveFocusWindow(targetHwnd);
                foreach (var ch in cmd.Text)
                {
                    if (ch == '\n' || ch == '\r')
                    {
                        NativeMethods.PostMessageW(focus, NativeMethods.WM_KEYDOWN, 0x0D, 0);
                        NativeMethods.PostMessageW(focus, NativeMethods.WM_KEYUP, 0x0D, 0);
                    }
                    else
                    {
                        NativeMethods.PostMessageW(focus, NativeMethods.WM_CHAR, ch, 0);
                    }
                }
                return new CommandResult(cmdId, true, nowSeconds, Observed: new() { ["via"] = "pid-events" });
            }

            case "press" when cmd.Keys is { Count: > 0 }:
            {
                if (cmd.Keys.Count > 1)
                    return new CommandResult(cmdId, false, nowSeconds, Error: "background mode cannot post modifier shortcuts; switch to Drive");
                var focus = ResolveFocusWindow(targetHwnd);
                var vk = ResolveVirtualKey(cmd.Keys[0], focus, out _);
                if (vk == 0) return new CommandResult(cmdId, false, nowSeconds, Error: $"unknown key '{cmd.Keys[0]}'");
                NativeMethods.PostMessageW(focus, NativeMethods.WM_KEYDOWN, vk, 0);
                NativeMethods.PostMessageW(focus, NativeMethods.WM_KEYUP, vk, 0);
                return new CommandResult(cmdId, true, nowSeconds, Observed: new() { ["via"] = "pid-events" });
            }

            default:
                return new CommandResult(cmdId, false, nowSeconds, Error: $"verb '{cmd.Verb}' requires Drive mode");
        }
    }

    private async Task<CommandResult> ExecuteDriveAsync(string cmdId, ParsedCommand cmd, CapturedFrame? frame, double nowSeconds, CancellationToken ct)
    {
        // Detect Windows UIPI elevation block BEFORE sending keystrokes/clicks into an Admin window
        // (Exempt global Windows shell shortcuts like Win+D, Win+M, Alt+Tab which Explorer handles globally)
        var isGlobalShellShortcut = cmd.Verb == "press" && cmd.Keys is { Count: >= 2 }
            && (cmd.Keys.Any(k => k is "win" or "cmd" or "super" or "command" or "meta")
                || (cmd.Keys.Contains("alt") && cmd.Keys.Contains("tab")));

        if (cmd.Verb is "type" or "press" or "hold" && !isGlobalShellShortcut)
        {
            var fgHwnd = NativeMethods.GetForegroundWindow();
            if (fgHwnd != 0)
            {
                NativeMethods.GetWindowThreadProcessId(fgHwnd, out var fgPid);
                if (NativeMethods.IsHigherPrivilegeProcess(fgPid))
                {
                    var fgName = NativeMethods.GetProcessName(fgPid) ?? "janela elevada";
                    return new CommandResult(cmdId, false, nowSeconds,
                        Error: $"uipi_admin_blocked: a janela ativa '{fgName}' está em modo Administrador; o Windows bloqueia teclas/cliques de apps não-admin. Abra um novo terminal/app normal (ex: open \"wsl\" ou open \"novo terminal\") ou rode o Skydive como Administrador (skydive-admin.cmd).");
                }
            }
        }
        else if (cmd.Verb is "click" or "double" or "drag" && cmd.X.HasValue && cmd.Y.HasValue && frame is not null)
        {
            var (tx, ty) = MapToScreen(cmd.X.Value, cmd.Y.Value, frame);
            var hitHwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = tx, Y = ty });
            if (hitHwnd != 0)
            {
                NativeMethods.GetWindowThreadProcessId(hitHwnd, out var hitPid);
                if (NativeMethods.IsHigherPrivilegeProcess(hitPid))
                {
                    var hitName = NativeMethods.GetProcessName(hitPid) ?? "janela elevada";
                    return new CommandResult(cmdId, false, nowSeconds,
                        Error: $"uipi_admin_blocked: o ponto clicado está dentro da janela '{hitName}' em modo Administrador; o Windows bloqueia cliques sem elevar o Skydive. Abra um app/terminal normal ou rode skydive-admin.cmd.");
                }
            }
        }

        switch (cmd.Verb)
        {
            case "move":
            {
                var (sx, sy) = MapToScreen(cmd.X!.Value, cmd.Y!.Value, frame!);
                SendMouseMove(sx, sy);
                return OkHid(cmdId, nowSeconds);
            }

            case "click":
            case "double":
            {
                var (sx, sy) = MapToScreen(cmd.X!.Value, cmd.Y!.Value, frame!);
                SendMouseMove(sx, sy);
                var (down, up) = MouseFlags(cmd.Button ?? "left");
                var count = cmd.Count ?? 1;
                for (var i = 0; i < count; i++)
                {
                    SendMouseButton(down);
                    SendMouseButton(up);
                    if (i + 1 < count) await Task.Delay(35, ct);
                }
                return OkHid(cmdId, nowSeconds);
            }

            case "drag":
            {
                var (x1, y1) = MapToScreen(cmd.X!.Value, cmd.Y!.Value, frame!);
                var (x2, y2) = MapToScreen(cmd.X2!.Value, cmd.Y2!.Value, frame!);
                SendMouseMove(x1, y1);
                SendMouseButton(NativeMethods.MOUSEEVENTF_LEFTDOWN);
                lock (_heldLock) _heldButtons.Add("left");
                try
                {
                    var dist = Math.Sqrt((double)(x2 - x1) * (x2 - x1) + (double)(y2 - y1) * (y2 - y1));
                    var steps = Math.Clamp((int)Math.Round(dist / 24.0), 10, 40);
                    for (var i = 1; i <= steps; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var mx = x1 + (x2 - x1) * i / steps;
                        var my = y1 + (y2 - y1) * i / steps;
                        SendMouseMove(mx, my);
                        await Task.Delay(8, ct);
                    }
                }
                finally
                {
                    SendMouseButton(NativeMethods.MOUSEEVENTF_LEFTUP);
                    lock (_heldLock) _heldButtons.Remove("left");
                }
                return OkHid(cmdId, nowSeconds);
            }

            case "scroll":
            {
                var (sx, sy) = MapToScreen(cmd.X!.Value, cmd.Y!.Value, frame!);
                SendMouseMove(sx, sy);
                // Freefall convention: DY > 0 scrolls DOWN, DY < 0 scrolls UP.
                // Convert small notch counts (|dy| <= 24) to Windows WHEEL_DELTA (120 per notch).
                if (cmd.Dy is { } dy && dy != 0)
                {
                    var wheelDelta = Math.Abs(dy) <= 24 ? -dy * 120 : -dy;
                    SendMouseWheel(NativeMethods.MOUSEEVENTF_WHEEL, Math.Clamp(wheelDelta, -3600, 3600));
                }
                if (cmd.Dx is { } dx && dx != 0)
                {
                    var hDelta = Math.Abs(dx) <= 24 ? dx * 120 : dx;
                    SendMouseWheel(NativeMethods.MOUSEEVENTF_HWHEEL, Math.Clamp(hDelta, -3600, 3600));
                }
                return OkHid(cmdId, nowSeconds);
            }

            case "hold_mouse":
            {
                var btn = cmd.Button ?? "left";
                var (down, _) = MouseFlags(btn);
                SendMouseButton(down);
                lock (_heldLock) _heldButtons.Add(btn);
                return OkHid(cmdId, nowSeconds);
            }

            case "release_mouse":
            {
                var btn = cmd.Button ?? "left";
                var (_, up) = MouseFlags(btn);
                SendMouseButton(up);
                lock (_heldLock) _heldButtons.Remove(btn);
                return OkHid(cmdId, nowSeconds);
            }

            case "type" when cmd.Text is not null:
            {
                // Pace 1 char per SendInput with TYPE_GAP_MS = 15 ms (fixes Win11 Notepad drop bug #939)
                foreach (var ch in cmd.Text)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ch == '\n' || ch == '\r')
                        SendVkTap(0x0D);
                    else if (ch == '\t')
                        SendVkTap(0x09);
                    else
                        SendUnicodeChar(ch);
                    await Task.Delay(TypeGapMs, ct);
                }
                return OkHid(cmdId, nowSeconds);
            }

            case "press" when cmd.Keys is { Count: > 0 }:
            {
                var fg = NativeMethods.GetForegroundWindow();
                var vks = new List<(ushort Vk, bool Extended, bool NeedsShift, bool NeedsAltGr)>();
                foreach (var k in cmd.Keys)
                {
                    var vk = ResolveVirtualKey(k, fg, out var shiftState);
                    if (vk == 0) return new CommandResult(cmdId, false, nowSeconds, Error: $"unavailable key on Windows: '{k}'");
                    var ext = IsExtendedVk(vk);
                    var needShift = cmd.Keys.Count == 1 && (shiftState & 1) != 0;
                    var needAltGr = cmd.Keys.Count == 1 && (shiftState & 6) == 6;
                    vks.Add((vk, ext, needShift, needAltGr));
                }

                // Press down modifiers + main key, then release in reverse order
                var downSeq = new List<(ushort Vk, bool Ext)>();
                foreach (var item in vks)
                {
                    if (item.NeedsAltGr) { downSeq.Add((0x11, false)); downSeq.Add((0x12, true)); }
                    if (item.NeedsShift) downSeq.Add((0x10, false));
                    downSeq.Add((item.Vk, item.Extended));
                }
                foreach (var (vk, ext) in downSeq)
                {
                    if (!SendVk(vk, keyUp: false, extended: ext))
                        return new CommandResult(cmdId, false, nowSeconds, Error: "sendinput_blocked (janela elevada/admin pode estar em foco)");
                }
                await Task.Delay(35, ct);
                for (var i = downSeq.Count - 1; i >= 0; i--) SendVk(downSeq[i].Vk, keyUp: true, extended: downSeq[i].Ext);
                return OkHid(cmdId, nowSeconds);
            }

            case "hold" when cmd.Keys is { Count: 1 }:
            {
                var vk = ResolveVirtualKey(cmd.Keys[0], NativeMethods.GetForegroundWindow(), out _);
                if (vk == 0) return new CommandResult(cmdId, false, nowSeconds, Error: $"unknown key '{cmd.Keys[0]}'");
                SendVk(vk, keyUp: false, extended: IsExtendedVk(vk));
                lock (_heldLock) _heldVks.Add(vk);
                return OkHid(cmdId, nowSeconds);
            }

            case "release" when cmd.Keys is { Count: 1 }:
            {
                if (cmd.Keys[0] == "all")
                {
                    ReleaseAllHeld();
                    return OkHid(cmdId, nowSeconds);
                }
                var vk = ResolveVirtualKey(cmd.Keys[0], NativeMethods.GetForegroundWindow(), out _);
                if (vk != 0)
                {
                    SendVk(vk, keyUp: true, extended: IsExtendedVk(vk));
                    lock (_heldLock) _heldVks.Remove(vk);
                }
                return OkHid(cmdId, nowSeconds);
            }

            default:
                return new CommandResult(cmdId, false, nowSeconds, Error: $"unsupported drive verb '{cmd.Verb}'");
        }
    }

    public List<string> ReleaseAllHeld()
    {
        var released = new List<string>();
        lock (_heldLock)
        {
            foreach (var btn in _heldButtons.ToList())
            {
                var (_, up) = MouseFlags(btn);
                SendMouseButton(up);
                released.Add($"mouse:{btn}");
            }
            _heldButtons.Clear();

            foreach (var vk in _heldVks.ToList())
            {
                SendVk(vk, keyUp: true, extended: IsExtendedVk(vk));
                released.Add($"vk:0x{vk:X2}");
            }
            _heldVks.Clear();
        }
        return released;
    }

    public static (int ScreenX, int ScreenY) MapToScreen(int frameX, int frameY, CapturedFrame frame)
    {
        var sx = frame.SourceRect.Left + (int)Math.Round(frameX * (double)frame.SourceRect.Width / Math.Max(1, frame.Width));
        var sy = frame.SourceRect.Top + (int)Math.Round(frameY * (double)frame.SourceRect.Height / Math.Max(1, frame.Height));
        return (sx, sy);
    }

    private static nint ResolveFocusWindow(nint targetHwnd)
    {
        var tid = NativeMethods.GetWindowThreadProcessId(targetHwnd, out _);
        var info = new NativeMethods.GUITHREADINFO { cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>() };
        if (NativeMethods.GetGUIThreadInfo(tid, ref info))
        {
            if (info.hwndFocus != 0) return info.hwndFocus;
            if (info.hwndCaret != 0) return info.hwndCaret;
            if (info.hwndActive != 0) return info.hwndActive;
        }
        return targetHwnd;
    }

    /// <summary>
    /// Resolves key names to Win32 Virtual Keys using VkKeyScanExW on the foreground
    /// thread's active keyboard layout (native support for Brazilian ABNT2, US, etc.).
    /// </summary>
    public static ushort ResolveVirtualKey(string name, nint foregroundHwnd, out byte shiftState)
    {
        shiftState = 0;
        var k = name.ToLowerInvariant();
        ushort named = k switch
        {
            "return" or "enter" => 0x0D,
            "tab" => 0x09,
            "space" => 0x20,
            "escape" or "esc" => 0x1B,
            "delete" or "backspace" => 0x08,
            "forwarddelete" or "del" => 0x2E,
            "insert" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" => 0x21,
            "pagedown" => 0x22,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "shift" => 0x10,
            "control" or "ctrl" => 0x11,
            "alt" or "option" => 0x12,
            "cmd" or "command" or "super" or "win" or "meta" => 0x5B,
            "capslock" => 0x14,
            "mute" or "volumemute" => 0xAD,
            "voldown" or "volumedown" => 0xAE,
            "volup" or "volumeup" => 0xAF,
            "nexttrack" or "medianext" => 0xB0,
            "prevtrack" or "mediaprev" => 0xB1,
            "playpause" or "mediaplaypause" => 0xB3,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
            "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
            "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            "plus" => 0xBB,
            "minus" => 0xBD,
            _ => 0
        };
        if (named != 0) return named;

        if (k.Length == 1)
        {
            var ch = k[0];
            if (ch is >= 'a' and <= 'z') return (ushort)(ch - 'a' + 0x41);
            if (ch is >= '0' and <= '9') return (ushort)(ch - '0' + 0x30);

            // Layout-aware resolution via VkKeyScanExW (supports ABNT2 punctuation!)
            var tid = foregroundHwnd != 0 ? NativeMethods.GetWindowThreadProcessId(foregroundHwnd, out _) : 0;
            var hkl = NativeMethods.GetKeyboardLayout(tid);
            var scan = NativeMethods.VkKeyScanExW(ch, hkl);
            if (scan != -1)
            {
                shiftState = (byte)((scan >> 8) & 0xFF);
                return (ushort)(scan & 0xFF);
            }
        }
        return 0;
    }

    private static bool IsExtendedVk(ushort vk) =>
        vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C
            or 0xAD or 0xAE or 0xAF or 0xB0 or 0xB1 or 0xB3;

    /// <summary>
    /// Executes an unambiguous local media, window, or single-app open action immediately (&lt;20 ms)
    /// without waiting for an LLM turn or busy queue.
    /// </summary>
    public (bool Ok, string Detail) ExecuteFastLocalAction(FastLocalAction action)
    {
        switch (action.Kind)
        {
            case FastLocalActionKind.MediaPlayPause:
                SendVkTap(0xB3);
                return (true, "media-playpause");
            case FastLocalActionKind.VolumeUp:
                for (var i = 0; i < 4; i++) SendVkTap(0xAF);
                return (true, "media-volup");
            case FastLocalActionKind.VolumeDown:
                for (var i = 0; i < 4; i++) SendVkTap(0xAE);
                return (true, "media-voldown");
            case FastLocalActionKind.VolumeMute:
                SendVkTap(0xAD);
                return (true, "media-mute");
            case FastLocalActionKind.MediaNextTrack:
                SendVkTap(0xB0);
                return (true, "media-next");
            case FastLocalActionKind.MediaPrevTrack:
                SendVkTap(0xB1);
                return (true, "media-prev");
            case FastLocalActionKind.ShowDesktop:
                SendChord(0x5B, 0x44); // Win+D
                return (true, "win+d");
            case FastLocalActionKind.MaximizeWindow:
                SendChord(0x5B, 0x26); // Win+Up
                return (true, "win+up");
            case FastLocalActionKind.MinimizeWindow:
                SendChord(0x5B, 0x28); // Win+Down
                return (true, "win+down");
            case FastLocalActionKind.SwitchWindow:
                SendChord(0x12, 0x09); // Alt+Tab
                return (true, "alt+tab");
            case FastLocalActionKind.CloseWindow:
                SendChord(0x12, 0x73); // Alt+F4
                return (true, "alt+f4");
            case FastLocalActionKind.OpenApp when !string.IsNullOrWhiteSpace(action.Target):
            {
                var res = _appResolver.ResolveAndOpen(action.Target);
                return (res.Ok, res.Ok ? $"{res.Via}: {res.Detail}" : res.Detail);
            }
            case FastLocalActionKind.ScrollDown:
                EnsureCursorInForegroundWindow();
                SendMouseWheel(NativeMethods.MOUSEEVENTF_WHEEL, -600);
                return (true, "wheel-down-600");
            case FastLocalActionKind.ScrollUp:
                EnsureCursorInForegroundWindow();
                SendMouseWheel(NativeMethods.MOUSEEVENTF_WHEEL, 600);
                return (true, "wheel-up-600");
            default:
                return (false, "unsupported");
        }
    }

    private void EnsureCursorInForegroundWindow()
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == 0 || !NativeMethods.GetWindowRect(fg, out var r) || r.Width <= 40 || r.Height <= 40)
            return;
        var cur = System.Windows.Forms.Cursor.Position;
        if (cur.X < r.Left + 20 || cur.X > r.Right - 20 || cur.Y < r.Top + 60 || cur.Y > r.Bottom - 20)
            SendMouseMove(r.Left + r.Width / 2, r.Top + r.Height / 2);
    }

    private void SendChord(ushort modifierVk, ushort keyVk)
    {
        SendVk(modifierVk, keyUp: false, extended: IsExtendedVk(modifierVk));
        SendVk(keyVk, keyUp: false, extended: IsExtendedVk(keyVk));
        SendVk(keyVk, keyUp: true, extended: IsExtendedVk(keyVk));
        SendVk(modifierVk, keyUp: true, extended: IsExtendedVk(modifierVk));
    }

    private static (uint Down, uint Up) MouseFlags(string btn) => btn.ToLowerInvariant() switch
    {
        "right" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP),
        "middle" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP),
        _ => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP)
    };

    private void SendMouseMove(int screenX, int screenY)
    {
        var vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

        var nx = (int)Math.Round((screenX - vx) * 65535.0 / Math.Max(1, vw - 1));
        var ny = (int)Math.Round((screenY - vy) * 65535.0 / Math.Max(1, vh - 1));

        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    dwFlags = NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = OwnEventTag
                }
            }
        };
        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private void SendMouseButton(uint flags)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT { dwFlags = flags, dwExtraInfo = OwnEventTag }
            }
        };
        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private void SendMouseWheel(uint wheelFlag, int delta)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            u = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT { mouseData = delta, dwFlags = wheelFlag, dwExtraInfo = OwnEventTag }
            }
        };
        NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private void SendVkTap(ushort vk)
    {
        SendVk(vk, keyUp: false, extended: IsExtendedVk(vk));
        SendVk(vk, keyUp: true, extended: IsExtendedVk(vk));
    }

    private bool SendVk(ushort vk, bool keyUp, bool extended)
    {
        uint flags = (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0) | (extended ? NativeMethods.KEYEVENTF_EXTENDEDKEY : 0);
        ushort scan = (ushort)NativeMethods.MapVirtualKeyW(vk, 0);
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            u = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags, dwExtraInfo = OwnEventTag }
            }
        };
        return NativeMethods.SendInput(1, [input], Marshal.SizeOf<NativeMethods.INPUT>()) == 1;
    }

    private void SendUnicodeChar(char ch)
    {
        var inputs = new NativeMethods.INPUT[]
        {
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wScan = ch,
                        dwFlags = NativeMethods.KEYEVENTF_UNICODE,
                        dwExtraInfo = OwnEventTag
                    }
                }
            },
            new()
            {
                type = NativeMethods.INPUT_KEYBOARD,
                u = new NativeMethods.InputUnion
                {
                    ki = new NativeMethods.KEYBDINPUT
                    {
                        wScan = ch,
                        dwFlags = NativeMethods.KEYEVENTF_UNICODE | NativeMethods.KEYEVENTF_KEYUP,
                        dwExtraInfo = OwnEventTag
                    }
                }
            }
        };
        NativeMethods.SendInput(2, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static void SetClipboardPng(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes);
        using var img = Image.FromStream(ms);
        var thread = new Thread(() => System.Windows.Forms.Clipboard.SetImage((Image)img.Clone()));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(2000);
    }

    private static CommandResult OkHid(string cmdId, double now) =>
        new(cmdId, true, now, Observed: new() { ["via"] = "hid-events" });
}
