using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Skydive.App.Services;
using Skydive.Core.Safety;
using Skydive.Win32;
using Color = System.Windows.Media.Color;

namespace Skydive.App.Views;

public partial class FloatingPanelWindow : Window
{
    private const int HotKeyId = 0x534B; // "SK"
    private readonly SkydiveCoordinator _coordinator;
    private readonly List<VisibleWindow> _windows = [];
    private bool _initializing = true;
    private HwndSource? _hwndSource;

    public event Action<bool>? PanelVisibilityChanged;

    public FloatingPanelWindow(SkydiveCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        _coordinator.StatusChanged += OnCoordinatorStatusChanged;
        _coordinator.ActivityAppended += AppendActivity;
        _coordinator.StreamChunkReceived += AppendStreamChunk;
        _coordinator.LiveStateUpdated += OnLiveStateUpdated;
        _coordinator.VoiceRecordingUpdated += OnVoiceRecordingUpdated;
        _coordinator.ContinuousVoiceUpdated += OnContinuousVoiceUpdated;
        _coordinator.VoiceLevelChanged += OnVoiceLevelChanged;
        _coordinator.PanelActionRequested += OnPanelActionRequested;
        _coordinator.ProfileChanged += tag => Dispatcher.Invoke(() =>
        {
            _initializing = true;
            SelectComboTag(EngineCombo, tag);
            _initializing = false;
        });

        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        // Keep Skydive's own panel out of screenshots sent to the model
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

        // Register global Ctrl+Space hotkey (fallback Ctrl+Shift+Space if taken)
        if (!NativeMethods.RegisterHotKey(hwnd, HotKeyId, NativeMethods.MOD_CONTROL | NativeMethods.MOD_NOREPEAT, 0x20))
            NativeMethods.RegisterHotKey(hwnd, HotKeyId, NativeMethods.MOD_CONTROL | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT, 0x20);

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && wParam.ToInt32() == HotKeyId)
        {
            TogglePanelVisibility();
            handled = true;
        }
        return 0;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - ActualWidth) / 2;
        Top = work.Top + 14;

        SelectComboTag(ModeCombo, _coordinator.CurrentMode.ToWire());
        SelectComboTag(EngineCombo, _coordinator.CurrentProfileTag);
        RefreshWindowList();
        _initializing = false;
        PromptBox.Focus();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (System.Windows.Application.Current is App app && !app.IsExiting)
        {
            e.Cancel = true;
            _ = app.ExitApplicationAsync();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_hwndSource is not null)
        {
            NativeMethods.UnregisterHotKey(_hwndSource.Handle, HotKeyId);
            _hwndSource.RemoveHook(WndProc);
        }
    }

    private void OnPanelActionRequested(string action)
    {
        Dispatcher.Invoke(() =>
        {
            var work = SystemParameters.WorkArea;
            switch (action)
            {
                case "hide":
                    HideToPill();
                    break;
                case "show":
                    ShowFromPill();
                    break;
                case "corner-br":
                    ShowFromPill();
                    Left = Math.Max(work.Left + 8, work.Right - ActualWidth - 12);
                    Top = Math.Max(work.Top + 8, work.Bottom - ActualHeight - 12);
                    break;
                case "corner-tr":
                    ShowFromPill();
                    Left = Math.Max(work.Left + 8, work.Right - ActualWidth - 12);
                    Top = work.Top + 12;
                    break;
                case "corner-tl":
                    ShowFromPill();
                    Left = work.Left + 12;
                    Top = work.Top + 12;
                    break;
                case "corner-bl":
                    ShowFromPill();
                    Left = work.Left + 12;
                    Top = Math.Max(work.Top + 8, work.Bottom - ActualHeight - 12);
                    break;
                case "quit":
                    if (System.Windows.Application.Current is App app)
                        _ = app.ExitApplicationAsync();
                    break;
            }
        });
    }

    public void HideToPill()
    {
        _coordinator.IsPanelHidden = true;
        Hide();
        PanelVisibilityChanged?.Invoke(false);
    }

    public void ShowFromPill()
    {
        _coordinator.IsPanelHidden = false;
        Show();
        Activate();
        Topmost = false;
        Topmost = true;
        PromptBox.Focus();
        PanelVisibilityChanged?.Invoke(true);
    }

    public void TogglePanelVisibility()
    {
        if (Visibility == Visibility.Visible && IsActive)
            HideToPill();
        else
        {
            ShowFromPill();
            PromptBox.SelectAll();
        }
    }

    public void OpenSettings()
    {
        var win = new SettingsWindow(_coordinator) { Owner = this };
        win.ShowDialog();
        _initializing = true;
        SelectComboTag(ModeCombo, _coordinator.CurrentMode.ToWire());
        SelectComboTag(EngineCombo, _coordinator.CurrentProfileTag);
        _initializing = false;
    }

    public void AppendActivity(string line)
    {
        Dispatcher.Invoke(() =>
        {
            LogBorder.Visibility = Visibility.Visible;
            if (LogText.Text.Length > 0 && !LogText.Text.EndsWith('\n'))
                LogText.Text += "\n";
            LogText.Text += line + "\n";
            if (LogText.Text.Length > 8000)
                LogText.Text = LogText.Text[^6000..];
            LogScroller.ScrollToEnd();
        });
    }

    private void AppendStreamChunk(string chunk)
    {
        Dispatcher.Invoke(() =>
        {
            LogBorder.Visibility = Visibility.Visible;
            LogText.Text += chunk;
            LogScroller.ScrollToEnd();
        });
    }

    private void OnCoordinatorStatusChanged(string text, CompanionVisualState visual)
    {
        Dispatcher.Invoke(() =>
        {
            StatusLabel.Text = text;
            var color = visual switch
            {
                CompanionVisualState.Listening => Color.FromRgb(56, 189, 248),
                CompanionVisualState.Thinking => Color.FromRgb(129, 140, 248),
                CompanionVisualState.Working => Color.FromRgb(34, 211, 238),
                CompanionVisualState.Paused => Color.FromRgb(251, 191, 36),
                CompanionVisualState.Error => Color.FromRgb(248, 113, 113),
                CompanionVisualState.Done => Color.FromRgb(52, 211, 153),
                _ => Color.FromRgb(56, 189, 248)
            };
            StatusDot.Fill = new SolidColorBrush(color);
        });
    }

    private void OnLiveStateUpdated(bool active)
    {
        Dispatcher.Invoke(() =>
        {
            LiveBtn.Background = active
                ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
                : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            LiveBtn.Content = active ? "● Live ON" : "● Live";
        });
    }

    private void OnVoiceRecordingUpdated(bool recording)
    {
        Dispatcher.Invoke(() =>
        {
            MicBtn.Background = recording
                ? new SolidColorBrush(Color.FromRgb(2, 132, 199))
                : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            MicBtn.Content = recording ? "⏹ Ouvindo" : "🎤";
            VoiceMeterTrack.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
            if (!recording) VoiceMeterFill.Width = 0;
        });
    }

    private void OnContinuousVoiceUpdated(bool active)
    {
        Dispatcher.Invoke(() =>
        {
            ContinuousBtn.Background = active
                ? new SolidColorBrush(Color.FromRgb(5, 150, 105))
                : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            ContinuousBtn.Content = active ? "🎙 Contínua ON" : "🎙 Contínua";
        });
    }

    private void OnVoiceLevelChanged(float rms)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (VoiceMeterTrack.Visibility != Visibility.Visible) return;
            var maxW = Math.Max(100, VoiceMeterTrack.ActualWidth);
            VoiceMeterFill.Width = Math.Clamp(rms, 0f, 1f) * maxW;
        });
    }

    private void OnContinuousVoiceClick(object sender, RoutedEventArgs e) => _coordinator.ToggleContinuousVoice();

    private void RefreshWindowList()
    {
        var ownPid = (uint)Environment.ProcessId;
        _windows.Clear();
        _windows.AddRange(UiaService.ListVisibleWindows(ownPid));

        var prevHandle = _coordinator.PrivateTarget?.Handle ?? 0;
        var wasInit = _initializing;
        _initializing = true;
        PrivateAppCombo.Items.Clear();
        PrivateAppCombo.Items.Add(new ComboBoxItem { Content = "Tela inteira", Tag = 0L });
        var selIdx = 0;
        for (var i = 0; i < _windows.Count; i++)
        {
            var w = _windows[i];
            var label = $"{w.ProcessName} — {(w.Title.Length > 28 ? w.Title[..28] + "…" : w.Title)}";
            PrivateAppCombo.Items.Add(new ComboBoxItem { Content = label, Tag = (long)w.Handle });
            if (w.Handle == prevHandle) selIdx = i + 1;
        }
        PrivateAppCombo.SelectedIndex = selIdx;
        _initializing = wasInit;
    }

    private void OnDragBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void OnPromptTextChanged(object sender, TextChangedEventArgs e)
    {
        PromptPlaceholder.Visibility = string.IsNullOrEmpty(PromptBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnPromptKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(PromptBox.Text))
        {
            e.Handled = true;
            await SubmitCurrentPromptAsync();
        }
        else if (e.Key == Key.Escape)
        {
            HideToPill();
        }
    }

    private async void OnSendClick(object sender, RoutedEventArgs e) => await SubmitCurrentPromptAsync();

    private async Task SubmitCurrentPromptAsync()
    {
        var text = PromptBox.Text.Trim();
        if (string.IsNullOrEmpty(text)) return;
        PromptBox.Text = "";
        await _coordinator.SubmitPromptAsync(text);
    }

    private async void OnMicClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator.IsRecordingVoice)
            await _coordinator.StopVoicePushToTalkAsync();
        else
            _coordinator.StartVoicePushToTalk();
    }

    private async void OnStopClick(object sender, RoutedEventArgs e) => await _coordinator.EmergencyStopAsync("escape");

    private async void OnLiveClick(object sender, RoutedEventArgs e) => await _coordinator.ToggleLiveModeAsync();

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettings();

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => HideToPill();

    private void OnQuitClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
            _ = app.ExitApplicationAsync();
    }

    private void OnRefreshAppsClick(object sender, RoutedEventArgs e) => RefreshWindowList();

    private async void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || ModeCombo.SelectedItem is not ComboBoxItem item) return;
        var mode = AgentModeExtensions.ParseWire(item.Tag?.ToString());
        await _coordinator.SetModeAsync(mode);
        _initializing = true;
        SelectComboTag(ModeCombo, _coordinator.CurrentMode.ToWire());
        _initializing = false;
    }

    private async void OnEngineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || EngineCombo.SelectedItem is not ComboBoxItem item) return;
        var tag = item.Tag?.ToString() ?? "acp:gemini-4-hydrogen:low";
        await _coordinator.SetSpeedProfileAsync(tag);
    }

    private async void OnPrivateAppChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || PrivateAppCombo.SelectedItem is not ComboBoxItem item) return;
        var handle = (nint)(long)(item.Tag ?? 0L);
        var win = handle == 0 ? null : _windows.FirstOrDefault(w => w.Handle == handle);
        await _coordinator.SetPrivateTargetAsync(win);
    }

    private static void SelectComboTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }
}
