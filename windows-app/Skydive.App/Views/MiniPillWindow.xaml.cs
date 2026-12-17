using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Skydive.App.Services;
using Skydive.Win32;
using Color = System.Windows.Media.Color;

namespace Skydive.App.Views;

/// <summary>
/// Sleek OpenAI Skydive-style top-center compact HUD pill shown whenever the full panel is minimized.
/// Always excluded from screen capture (WDA_EXCLUDEFROMCAPTURE) so it never distracts the vision model.
/// </summary>
public partial class MiniPillWindow : Window
{
    private readonly SkydiveCoordinator _coordinator;
    private readonly Action _onExpandRequested;
    private readonly DispatcherTimer _subtitleTimer;
    private DateTime _subtitleExpiresUtc = DateTime.MinValue;
    private bool _positioned;

    public MiniPillWindow(SkydiveCoordinator coordinator, Action onExpandRequested)
    {
        InitializeComponent();
        _coordinator = coordinator;
        _onExpandRequested = onExpandRequested;

        _coordinator.StatusChanged += OnStatusChanged;
        _coordinator.VoiceRecordingUpdated += OnVoiceRecordingUpdated;
        _coordinator.ContinuousVoiceUpdated += OnContinuousVoiceUpdated;
        _coordinator.LiveStateUpdated += OnLiveStateUpdated;
        _coordinator.VoiceLevelChanged += OnVoiceLevelChanged;

        _subtitleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _subtitleTimer.Tick += (_, _) =>
        {
            if (SubtitleBorder.Visibility == Visibility.Visible && DateTime.UtcNow >= _subtitleExpiresUtc)
            {
                SubtitleBorder.Visibility = Visibility.Collapsed;
                _subtitleTimer.Stop();
            }
        };

        SizeChanged += (_, _) => RecenterHorizontally();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        var ex = NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE,
            ex | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE);
    }

    public void ShowDocked()
    {
        Dispatcher.Invoke(() =>
        {
            Show();
            RecenterHorizontally(force: !_positioned);
            _positioned = true;
            Topmost = false;
            Topmost = true;
        });
    }

    public void ShowSubtitle(string header, string text, int durationSeconds = 8)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Dispatcher.Invoke(() =>
        {
            SubtitleHeader.Text = header;
            SubtitleText.Text = text.Trim();
            SubtitleBorder.Visibility = Visibility.Visible;
            _subtitleExpiresUtc = DateTime.UtcNow.AddSeconds(durationSeconds);
            _subtitleTimer.Start();
            RecenterHorizontally();
        });
    }

    private void RecenterHorizontally(bool force = false)
    {
        var work = SystemParameters.WorkArea;
        if (force || Math.Abs(Top - (work.Top + 10)) < 40)
        {
            Left = work.Left + Math.Max(8, (work.Width - ActualWidth) / 2);
            Top = work.Top + 10;
        }
    }

    private void OnStatusChanged(string text, CompanionVisualState visual)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PillStatus.Text = text;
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
            PillDot.Fill = new SolidColorBrush(color);
            PillBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(170, color.R, color.G, color.B));
        });
    }

    private void OnVoiceRecordingUpdated(bool recording)
    {
        Dispatcher.BeginInvoke(() =>
        {
            MiniMeterTrack.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
            if (!recording) MiniMeterFill.Width = 0;
        });
    }

    private void OnContinuousVoiceUpdated(bool active)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PillMicBtn.Background = active
                ? new SolidColorBrush(Color.FromRgb(5, 150, 105))
                : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        });
    }

    private void OnLiveStateUpdated(bool active)
    {
        Dispatcher.BeginInvoke(() =>
        {
            PillLiveBtn.Background = active
                ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
                : new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            if (active)
            {
                PillDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                PillBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(200, 239, 68, 68));
            }
        });
    }

    private void OnVoiceLevelChanged(float rms)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (MiniMeterTrack.Visibility != Visibility.Visible) return;
            MiniMeterFill.Width = Math.Clamp(rms, 0f, 1f) * 38.0;
        });
    }

    private void OnPillMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            _onExpandRequested();
            return;
        }
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnExpandMouseDown(object sender, MouseButtonEventArgs e) => _onExpandRequested();
    private void OnExpandClick(object sender, RoutedEventArgs e) => _onExpandRequested();
    private void OnMicClick(object sender, RoutedEventArgs e) => _coordinator.ToggleContinuousVoice();
    private async void OnLiveClick(object sender, RoutedEventArgs e) => await _coordinator.ToggleLiveModeAsync();
    private async void OnStopClick(object sender, RoutedEventArgs e) => await _coordinator.EmergencyStopAsync("escape");
}
