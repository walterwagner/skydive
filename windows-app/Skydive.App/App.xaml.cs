using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Skydive.App.Services;
using Skydive.App.Views;
using Skydive.Win32;
using Color = System.Drawing.Color;
using Forms = System.Windows.Forms;

namespace Skydive.App;

public partial class App : System.Windows.Application
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(nint hIcon);

    private Mutex? _singleInstance;
    private Forms.NotifyIcon? _tray;
    private Icon? _trayIcon;
    private SkydiveCoordinator? _coordinator;
    private OverlayWindow? _overlay;
    private FloatingPanelWindow? _panel;
    private MiniPillWindow? _miniPill;
    private int _exiting;

    public bool IsExiting => Volatile.Read(ref _exiting) != 0;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Prevent fatal UCEERR_RENDERTHREADFAILURE (0x88980406) on 4K AllowsTransparency WPF overlays + NVIDIA/Chrome
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        DispatcherUnhandledException += (_, args) =>
        {
            LogUnhandled("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogUnhandled("UnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogUnhandled("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DpiAwarenessContextPerMonitorAwareV2);

        _singleInstance = new Mutex(true, "Local\\SkydiveWindowsAppSingleInstance", out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("O Skydive já está em execução (use Ctrl+Space ou o ícone na barra de tarefas/bandeja).",
                "Skydive", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _overlay = new OverlayWindow();
        _overlay.Show();

        _coordinator = new SkydiveCoordinator(_overlay, Dispatcher);
        _panel = new FloatingPanelWindow(_coordinator)
        {
            Icon = CreateWindowIconSource()
        };
        _miniPill = new MiniPillWindow(_coordinator, () => _panel.ShowFromPill());
        _panel.PanelVisibilityChanged += visible =>
        {
            if (visible) _miniPill?.Hide();
            else _miniPill?.ShowDocked();
        };
        _coordinator.SubtitleEmitted += (header, text) => _miniPill?.ShowSubtitle(header, text);
        _panel.Show();

        SetupTrayIcon();

        try
        {
            await _coordinator.StartAsync();
        }
        catch (Exception ex)
        {
            _panel.AppendActivity($"Erro ao iniciar: {ex.Message}");
        }
    }

    public async Task ExitApplicationAsync()
    {
        if (Interlocked.Exchange(ref _exiting, 1) != 0) return;

        try
        {
            if (_tray is not null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            _trayIcon?.Dispose();
            _trayIcon = null;

            _panel?.Hide();
            _miniPill?.Hide();
            _overlay?.Hide();

            if (_coordinator is not null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try { await _coordinator.DisposeAsync().AsTask().WaitAsync(cts.Token); } catch { }
                _coordinator = null;
            }
        }
        finally
        {
            try { _miniPill?.Close(); } catch { }
            try { _overlay?.Close(); } catch { }
            try { _panel?.Close(); } catch { }
            try { _singleInstance?.Dispose(); } catch { }
            Shutdown();
        }
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Abrir / Ocultar Painel (Ctrl+Space)", null, (_, _) => Dispatcher.Invoke(() => _panel?.TogglePanelVisibility()));
        menu.Items.Add("Limpar Desenhos (Esc)", null, (_, _) => Dispatcher.Invoke(() => _overlay?.ClearAllDrawings()));
        menu.Items.Add("Configurações...", null, (_, _) => Dispatcher.Invoke(() => _panel?.OpenSettings()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Parar Ação Atual (Esc 2x)", null, (_, _) => _ = _coordinator?.EmergencyStopAsync("escape"));
        menu.Items.Add("Encerrar Skydive", null, (_, _) => Dispatcher.Invoke(() => _ = ExitApplicationAsync()));

        _trayIcon = CreateSkydiveIcon();
        _tray = new Forms.NotifyIcon
        {
            Text = "Skydive para Windows (Ctrl+Space)",
            Icon = _trayIcon,
            Visible = true,
            ContextMenuStrip = menu
        };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                Dispatcher.Invoke(() => _panel?.TogglePanelVisibility());
        };
    }

    private static Bitmap RenderBadgeBitmap(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
            new Rectangle(0, 0, size, size),
            Color.FromArgb(255, 14, 165, 233),
            Color.FromArgb(255, 79, 70, 229),
            45f);
        g.FillEllipse(bgBrush, 1, 1, size - 2, size - 2);

        using var ringPen = new System.Drawing.Pen(Color.FromArgb(220, 224, 242, 254), Math.Max(1.5f, size / 18f));
        g.DrawEllipse(ringPen, 2, 2, size - 4, size - 4);

        using var font = new Font("Segoe UI", size * 0.52f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
        using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("S", font, System.Drawing.Brushes.White, new RectangleF(0, size * 0.03f, size, size), fmt);
        return bmp;
    }

    private static Icon CreateSkydiveIcon()
    {
        using var bmp = RenderBadgeBitmap(32);
        var hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static ImageSource CreateWindowIconSource()
    {
        using var bmp = RenderBadgeBitmap(64);
        var hIcon = bmp.GetHicon();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static void LogUnhandled(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skydive");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "skydive.log"),
                $"[{DateTime.Now:HH:mm:ss}] [erro:{source}] {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
