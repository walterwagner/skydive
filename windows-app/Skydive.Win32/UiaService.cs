using System.Diagnostics;
using System.Text;
using System.Windows.Automation;
using Skydive.Core.Protocol;

namespace Skydive.Win32;

public sealed record VisibleWindow(
    nint Handle,
    uint ProcessId,
    string ProcessName,
    string Title,
    NativeMethods.RECT Bounds,
    bool IsMinimized = false,
    bool IsElevated = false);

/// <summary>
/// Windows UI Automation reader & Background executor with fail-closed password protection.
/// Password field values are NEVER read; password bounding boxes are returned for pixel blackout.
/// </summary>
public sealed class UiaService
{
    private readonly object _cacheLock = new();
    private readonly Dictionary<int, (AutomationElement Element, AxElementInfo Info, int ProcessId)> _lastTable = new();
    private string _lastTableId = "";
    private int _tableSeq;

    public static List<VisibleWindow> ListVisibleWindows(uint excludePid) =>
        ListDesktopWindows(excludePid, includeMinimized: false);

    public static List<VisibleWindow> ListDesktopWindows(uint excludePid, bool includeMinimized = true)
    {
        var results = new List<VisibleWindow>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
                return true;

            var minimized = NativeMethods.IsIconic(hwnd);
            if (minimized && !includeMinimized)
                return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == excludePid) return true;

            // Skip DWM-cloaked UWP background windows (unless minimized real app windows)
            if (!minimized && NativeMethods.DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            // Skip tool windows and owned helper popups (only real taskbar/app windows)
            var exStyle = NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
                return true;
            if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != 0)
                return true;

            var sb = new StringBuilder(256);
            NativeMethods.GetWindowTextW(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            // Skip Windows shell desktop/taskbar chrome
            var procName = NativeMethods.GetProcessName(pid) ?? $"pid-{pid}";
            if (procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)
                || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
                return true;

            NativeMethods.GetWindowRect(hwnd, out var rect);
            if (!minimized && (rect.Width < 80 || rect.Height < 50))
                return true;

            var isElevated = NativeMethods.IsHigherPrivilegeProcess(pid);
            results.Add(new VisibleWindow(hwnd, pid, procName, title, rect, minimized, isElevated));
            return true;
        }, 0);
        return results;
    }

    public static string? GetForegroundAppName(string? privateTargetApp)
    {
        var fg = NativeMethods.GetForegroundWindow();
        if (fg == 0) return null;
        NativeMethods.GetWindowThreadProcessId(fg, out var pid);
        if (pid == 0) return null;
        var name = NativeMethods.GetProcessName(pid);
        if (!string.IsNullOrEmpty(privateTargetApp))
            return string.Equals(name, privateTargetApp, StringComparison.OrdinalIgnoreCase) ? privateTargetApp : null;
        return name;
    }

    /// <summary>
    /// Returns physical pixel rectangles of password fields in the focused/target window
    /// so ScreenCaptureService can black them out BEFORE JPEG compression.
    /// </summary>
    public List<NativeMethods.RECT> GetPasswordFieldRects(nint targetHwnd = 0)
    {
        var rects = new List<NativeMethods.RECT>();
        try
        {
            // 1. Always check the currently focused element globally (e.g. UAC-less credential dialogs)
            var focused = AutomationElement.FocusedElement;
            if (focused is not null && IsPasswordFailClosed(focused))
            {
                if (TryGetRect(focused, out var r)) rects.Add(r);
            }

            // 2. Scan password controls inside the foreground or bound target window
            var hwnd = targetHwnd != 0 ? targetHwnd : NativeMethods.GetForegroundWindow();
            if (hwnd != 0)
            {
                var root = AutomationElement.FromHandle(hwnd);
                var cond = new PropertyCondition(AutomationElement.IsPasswordProperty, true);
                var found = root.FindAll(TreeScope.Descendants, cond);
                for (var i = 0; i < Math.Min(found.Count, 32); i++)
                {
                    if (TryGetRect(found[i], out var r)) rects.Add(r);
                }
            }
        }
        catch
        {
            // UIA transient errors during window transitions are tolerated per-frame;
            // caller may treat repeated errors as frames_held if needed.
        }
        return rects;
    }

    public AxFocusInfo? GetFocusedElementInfo(string? privateTargetApp, string? afterCmdId = null)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null) return null;

            var pid = focused.Current.ProcessId;
            if (!string.IsNullOrEmpty(privateTargetApp))
            {
                var procName = NativeMethods.GetProcessName((uint)pid);
                if (!string.Equals(procName, privateTargetApp, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            if (IsPasswordFailClosed(focused))
                return new AxFocusInfo("password", "Password field", null, afterCmdId);

            var role = MapControlType(focused.Current.ControlType);
            var title = Clean(focused.Current.Name) ?? Clean(focused.Current.HelpText) ?? "";
            return new AxFocusInfo(role, title, null, afterCmdId);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Reads numbered interactive UIA elements from `hwnd` (converting screen coords to frame pixels).
    /// Password elements and their subtrees are NEVER listed and NEVER have values read.
    /// </summary>
    public AxElementsData? ReadElementTable(
        nint hwnd,
        uint frameSeq,
        int frameWidth,
        int frameHeight,
        NativeMethods.RECT captureOriginRect,
        double scaleX,
        double scaleY)
    {
        if (hwnd == 0) return null;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var walker = TreeWalker.ControlViewWalker;
            var items = new List<(AutomationElement El, AxElementInfo Info, int Pid)>();
            var stack = new Stack<(AutomationElement El, int Depth)>();
            stack.Push((root, 0));

            var sw = Stopwatch.StartNew();
            var visited = 0;
            while (stack.Count > 0 && items.Count < 110 && visited < 400 && sw.ElapsedMilliseconds < 950)
            {
                var (el, depth) = stack.Pop();
                visited++;
                if (depth > 14) continue;

                // Fail-closed password guard: skip element AND entire subtree
                if (IsPasswordFailClosed(el)) continue;

                if (TryGetRect(el, out var r) && r.Width > 2 && r.Height > 2)
                {
                    var role = MapControlType(el.Current.ControlType);
                    if (IsActionableRole(role))
                    {
                        var fx = (int)Math.Round((r.Left - captureOriginRect.Left) * scaleX);
                        var fy = (int)Math.Round((r.Top - captureOriginRect.Top) * scaleY);
                        var fw = Math.Max(1, (int)Math.Round(r.Width * scaleX));
                        var fh = Math.Max(1, (int)Math.Round(r.Height * scaleY));
                        var cx = fx + fw / 2;
                        var cy = fy + fh / 2;

                        if (cx >= 0 && cx < frameWidth && cy >= 0 && cy < frameHeight)
                        {
                            var n = items.Count + 1;
                            var title = Clean(el.Current.Name);
                            var help = Clean(el.Current.HelpText);
                            string? val = null;
                            if (role is "field" or "combobox" && el.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
                            {
                                val = Clean(vp.Current.Value);
                            }

                            var info = new AxElementInfo(
                                N: n,
                                Role: role,
                                X: Math.Max(0, fx),
                                Y: Math.Max(0, fy),
                                W: Math.Min(fw, frameWidth - Math.Max(0, fx)),
                                H: Math.Min(fh, frameHeight - Math.Max(0, fy)),
                                Title: title,
                                Value: val,
                                Enabled: el.Current.IsEnabled,
                                Help: help);
                            items.Add((el, info, el.Current.ProcessId));
                        }
                    }
                }

                // Traverse children (reversed so stack pops in visual order)
                try
                {
                    var children = new List<AutomationElement>();
                    var child = walker.GetFirstChild(el);
                    while (child is not null && children.Count < 60)
                    {
                        children.Add(child);
                        child = walker.GetNextSibling(child);
                    }
                    for (var i = children.Count - 1; i >= 0; i--)
                        stack.Push((children[i], depth + 1));
                }
                catch { }
            }

            var tableId = $"t{Interlocked.Increment(ref _tableSeq)}";
            lock (_cacheLock)
            {
                _lastTableId = tableId;
                _lastTable.Clear();
                foreach (var it in items)
                    _lastTable[it.Info.N] = it;
            }

            return new AxElementsData(
                Table: tableId,
                FrameSeq: frameSeq,
                Frame: [frameWidth, frameHeight],
                Elements: items.Select(i => i.Info).ToList(),
                Truncated: visited >= 800 || items.Count >= 140);
        }
        catch
        {
            return null;
        }
    }

    public bool TryGetCachedElement(int n, out AxElementInfo? info)
    {
        lock (_cacheLock)
        {
            if (_lastTable.TryGetValue(n, out var entry))
            {
                info = entry.Info;
                return true;
            }
        }
        info = null;
        return false;
    }

    public (bool Ok, string ViaOrError) ExecuteElementAction(string verb, int n, string? text, string? expectedTable, bool backgroundMode)
    {
        (AutomationElement El, AxElementInfo Info, int Pid) entry;
        lock (_cacheLock)
        {
            if (!string.IsNullOrEmpty(expectedTable) && expectedTable != _lastTableId)
                return (false, "stale_target");
            if (!_lastTable.TryGetValue(n, out entry))
                return (false, "stale_target");
        }

        try
        {
            var el = entry.El;
            // Live re-verification before acting (fail-closed)
            if (IsPasswordFailClosed(el))
                return (false, "off_target_element");
            if (el.Current.ProcessId != entry.Pid)
                return (false, "stale_target");
            if (!el.Current.IsEnabled)
                return (false, "element_disabled");

            if (verb == "el_focus")
            {
                if (backgroundMode) return (false, "background_focus");
                el.SetFocus();
                return (true, "ax-focus");
            }

            if (verb == "el_press")
            {
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var inv) && inv is InvokePattern invoke)
                {
                    invoke.Invoke();
                    return (true, "ax-press");
                }
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var tog) && tog is TogglePattern toggle)
                {
                    toggle.Toggle();
                    return (true, "ax-press");
                }
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sel) && sel is SelectionItemPattern select)
                {
                    select.Select();
                    return (true, "ax-press");
                }
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var exp) && exp is ExpandCollapsePattern ec)
                {
                    if (ec.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) ec.Expand();
                    else ec.Collapse();
                    return (true, "ax-press");
                }
                if (backgroundMode && entry.Info.Role is "field" or "combobox" or "document")
                    return (false, "background_focus");
                return (false, "ax_focus_failed");
            }

            if (verb == "el_type" && text is not null)
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
                {
                    if (vp.Current.IsReadOnly) return (false, "element_disabled");
                    var current = vp.Current.Value ?? "";
                    vp.SetValue(current + text);
                    return (true, "ax-value");
                }
                return (false, "ax_focus_failed");
            }

            return (false, "bad_command");
        }
        catch (ElementNotAvailableException)
        {
            return (false, "stale_target");
        }
        catch (Exception ex)
        {
            return (false, $"ax_error: {ex.Message}");
        }
    }

    private static bool IsPasswordFailClosed(AutomationElement el)
    {
        try
        {
            return el.Current.IsPassword;
        }
        catch
        {
            return true; // Fail closed: if UIA refuses IsPassword, assume sensitive
        }
    }

    private static bool TryGetRect(AutomationElement el, out NativeMethods.RECT rect)
    {
        rect = default;
        try
        {
            var r = el.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsNaN(r.Left) || double.IsInfinity(r.Width)) return false;
            rect = new NativeMethods.RECT
            {
                Left = (int)Math.Floor(r.Left),
                Top = (int)Math.Floor(r.Top),
                Right = (int)Math.Ceiling(r.Right),
                Bottom = (int)Math.Ceiling(r.Bottom)
            };
            return rect.Width > 0 && rect.Height > 0;
        }
        catch { return false; }
    }

    private static string MapControlType(ControlType ct)
    {
        if (ct == ControlType.Button || ct == ControlType.SplitButton) return "button";
        if (ct == ControlType.Edit) return "field";
        if (ct == ControlType.ComboBox) return "combobox";
        if (ct == ControlType.Document) return "document";
        if (ct == ControlType.CheckBox) return "checkbox";
        if (ct == ControlType.RadioButton) return "radio";
        if (ct == ControlType.TabItem) return "tab";
        if (ct == ControlType.MenuItem) return "menu_item";
        if (ct == ControlType.Hyperlink) return "link";
        if (ct == ControlType.Slider) return "slider";
        return "other";
    }

    private static bool IsActionableRole(string role) => role != "other";

    private static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var collapsed = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length > 200 ? collapsed[..200] : collapsed;
    }
}
