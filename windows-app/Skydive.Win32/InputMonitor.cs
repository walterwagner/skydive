using System.Diagnostics;
using System.Runtime.InteropServices;
using Skydive.Core.Safety;

namespace Skydive.Win32;

/// <summary>
/// Dedicated Win32 message-pump thread for WH_KEYBOARD_LL and WH_MOUSE_LL hooks.
/// Calls PeekMessageW BEFORE signaling ready so Dispose/PostThreadMessageW can never race.
/// </summary>
public sealed class InputMonitor : IDisposable
{
    private readonly KillSwitch _killSwitch;
    private readonly Func<AgentMode> _getMode;
    private readonly Func<bool> _getBusy;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private Thread? _thread;
    private uint _threadId;
    private nint _kbHook;
    private nint _mouseHook;
    private NativeMethods.LowLevelHookProc? _kbProc;
    private NativeMethods.LowLevelHookProc? _mouseProc;
    private bool _disposed;

    public event Action<MonitorDecision>? DecisionRaised;

    public InputMonitor(KillSwitch killSwitch, Func<AgentMode> getMode, Func<bool> getBusy)
    {
        _killSwitch = killSwitch;
        _getMode = getMode;
        _getBusy = getBusy;
    }

    public void Start()
    {
        if (_thread is not null) return;
        using var ready = new ManualResetEventSlim(false);
        Exception? startError = null;

        _thread = new Thread(() =>
        {
            try
            {
                _threadId = NativeMethods.GetCurrentThreadId();
                // Create the Win32 message queue BEFORE signaling ready (prevents shutdown race)
                NativeMethods.PeekMessageW(out _, 0, NativeMethods.WM_USER, NativeMethods.WM_USER, 0);

                _kbProc = KeyboardHookCallback;
                _mouseProc = MouseHookCallback;
                var hMod = NativeMethods.GetModuleHandleW(null);
                _kbHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_KEYBOARD_LL, _kbProc, hMod, 0);
                _mouseHook = NativeMethods.SetWindowsHookExW(NativeMethods.WH_MOUSE_LL, _mouseProc, hMod, 0);

                if (_kbHook == 0 || _mouseHook == 0)
                    throw new InvalidOperationException($"Failed to install Win32 low-level input hooks (err={Marshal.GetLastWin32Error()}).");

                ready.Set();

                while (NativeMethods.GetMessageW(out var msg, 0, 0, 0) > 0)
                {
                    // Message pump keeps LL hooks responsive
                }
            }
            catch (Exception ex)
            {
                startError = ex;
                ready.Set();
            }
            finally
            {
                if (_kbHook != 0) { NativeMethods.UnhookWindowsHookEx(_kbHook); _kbHook = 0; }
                if (_mouseHook != 0) { NativeMethods.UnhookWindowsHookEx(_mouseHook); _mouseHook = 0; }
            }
        })
        {
            Name = "Skydive-InputMonitor",
            IsBackground = true
        };
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
        if (startError is not null) throw startError;
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && (wParam == NativeMethods.WM_KEYDOWN || wParam == NativeMethods.WM_SYSKEYDOWN))
        {
            var info = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            var decision = _killSwitch.OnKeyDown((int)info.vkCode, info.dwExtraInfo, _clock.Elapsed.TotalSeconds, _getMode(), _getBusy());
            if (decision != MonitorDecision.None)
                ThreadPool.QueueUserWorkItem(_ => DecisionRaised?.Invoke(decision));
        }
        return NativeMethods.CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            var isBtnOrWheel = wParam != NativeMethods.WM_MOUSEMOVE;
            var decision = _killSwitch.OnMouseEvent(isBtnOrWheel, info.dwExtraInfo, _clock.Elapsed.TotalSeconds, _getMode(), _getBusy());
            if (decision != MonitorDecision.None)
                ThreadPool.QueueUserWorkItem(_ => DecisionRaised?.Invoke(decision));
        }
        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_threadId != 0)
            NativeMethods.PostThreadMessageW(_threadId, NativeMethods.WM_QUIT, 0, 0);
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }
}
