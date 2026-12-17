using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Skydive.Win32;

namespace Skydive.App.Views;

public partial class ConfirmPillWindow : Window
{
    private readonly TaskCompletionSource<bool> _tcs = new();
    private readonly DispatcherTimer _timer;
    private double _remainingSeconds;
    private bool _answered;

    public ConfirmPillWindow(string summary, double countdownSeconds)
    {
        InitializeComponent();
        SummaryText.Text = summary;
        _remainingSeconds = Math.Clamp(countdownSeconds, 5, 120);
        CountdownText.Text = $"{Math.Ceiling(_remainingSeconds):0}s";

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) =>
        {
            _remainingSeconds -= 0.25;
            if (_remainingSeconds <= 0)
                Complete(false);
            else
                CountdownText.Text = $"{Math.Ceiling(_remainingSeconds):0}s";
        };

        Loaded += (_, _) =>
        {
            var work = SystemParameters.WorkArea;
            Left = work.Left + (work.Width - ActualWidth) / 2;
            Top = work.Top + 128;
            _timer.Start();
            Activate();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    public Task<bool> WaitForDecisionAsync() => _tcs.Task;

    private void Complete(bool approved)
    {
        if (_answered) return;
        _answered = true;
        _timer.Stop();
        _tcs.TrySetResult(approved);
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Complete(false);
    private void OnApproveClick(object sender, RoutedEventArgs e) => Complete(true);

    private void OnKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Complete(false);
        else if (e.Key == Key.Enter) Complete(true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        if (!_answered) _tcs.TrySetResult(false);
        base.OnClosed(e);
    }
}
