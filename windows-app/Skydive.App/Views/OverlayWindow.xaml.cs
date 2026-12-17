using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Skydive.Core.Commands;
using Skydive.Core.Protocol;
using Skydive.Win32;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace Skydive.App.Views;

public enum CompanionVisualState
{
    Idle,
    Listening,
    Thinking,
    Working,
    Paused,
    Error,
    Done
}

public partial class OverlayWindow : Window
{
    private sealed record DrawnEntry(string? Id, UIElement Element, DateTime? ExpiresAtUtc, bool Keep);

    private readonly List<DrawnEntry> _drawings = [];
    private readonly DispatcherTimer _fadeTimer;
    private readonly DispatcherTimer _animTimer;
    private DateTime? _answerCardExpiresUtc;
    private double _curX = 400, _curY = 300;
    private double _targetX = 400, _targetY = 300;
    private bool _orbActive;
    private float _voiceLevel;
    private CompanionVisualState _state = CompanionVisualState.Idle;
    private DateTime _lastTrailUtc = DateTime.MinValue;

    public OverlayWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;

        // 20 FPS timer only runs while orb is active (zero idle overhead, zero DX9 contention)
        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _animTimer.Tick += OnFrameRender;

        _fadeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _fadeTimer.Tick += (_, _) => PruneExpiredDrawings();
        _fadeTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = NativeMethods.GetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongW(hwnd, NativeMethods.GWL_EXSTYLE,
            ex | NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncToPrimaryMonitor();
    }

    public void SyncToPrimaryMonitor()
    {
        var displays = ScreenCaptureService.EnumerateDisplays();
        if (displays.Count == 0) return;
        var primary = displays[0];
        var (leftDip, topDip) = PhysicalToDip(primary.Origin[0], primary.Origin[1]);
        var (rightDip, bottomDip) = PhysicalToDip(primary.Origin[0] + primary.WidthPt, primary.Origin[1] + primary.HeightPt);
        Left = leftDip;
        Top = topDip;
        Width = Math.Max(100, rightDip - leftDip);
        Height = Math.Max(100, bottomDip - topDip);
    }

    public (double X, double Y) PhysicalToDip(double px, double py)
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is { } ct)
        {
            var pt = ct.TransformFromDevice.Transform(new Point(px, py));
            return (pt.X - Left, pt.Y - Top);
        }
        return (px, py);
    }

    public void SetCompanionState(CompanionVisualState state, string? label = null)
    {
        Dispatcher.Invoke(() =>
        {
            _state = state;
            _orbActive = state != CompanionVisualState.Idle;
            CompanionOrb.Visibility = _orbActive ? Visibility.Visible : Visibility.Collapsed;
            if (_orbActive) _animTimer.Start();
            else _animTimer.Stop();

            var accent = state switch
            {
                CompanionVisualState.Listening => Color.FromRgb(56, 189, 248),  // cyan
                CompanionVisualState.Thinking => Color.FromRgb(129, 140, 248),  // indigo
                CompanionVisualState.Working => Color.FromRgb(34, 211, 238),    // bright cyan
                CompanionVisualState.Paused => Color.FromRgb(251, 191, 36),     // amber
                CompanionVisualState.Error => Color.FromRgb(248, 113, 113),     // coral
                CompanionVisualState.Done => Color.FromRgb(52, 211, 153),       // emerald
                _ => Color.FromRgb(56, 189, 248)
            };

            PulseRing.Stroke = new SolidColorBrush(Color.FromArgb(160, accent.R, accent.G, accent.B));
            OrbCore.Fill = new RadialGradientBrush(accent, Color.FromRgb(15, 23, 42));

            if (!string.IsNullOrWhiteSpace(label))
            {
                OrbLabelText.Text = label;
                OrbLabelBorder.Visibility = Visibility.Visible;
            }
            else
            {
                OrbLabelBorder.Visibility = Visibility.Collapsed;
            }
        });
    }

    public void SetVoiceLevel(float rms)
    {
        _voiceLevel = Math.Clamp(rms, 0f, 1f);
    }

    public void MoveCompanionToFramePoint(double frameX, double frameY, CapturedFrame? frame, string? label = null)
    {
        if (frame is null) return;
        var (sx, sy) = InputExecutor.MapToScreen((int)Math.Round(frameX), (int)Math.Round(frameY), frame);
        Dispatcher.Invoke(() =>
        {
            var (dx, dy) = PhysicalToDip(sx, sy);
            _targetX = dx;
            _targetY = dy;
            if (!_orbActive)
            {
                _curX = dx;
                _curY = dy;
                SetCompanionState(CompanionVisualState.Working, label);
            }
            else if (!string.IsNullOrWhiteSpace(label))
            {
                OrbLabelText.Text = label;
                OrbLabelBorder.Visibility = Visibility.Visible;
            }
        });
    }

    public void ShowReplyToast(string text, int durationSeconds = 8)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Dispatcher.Invoke(() =>
        {
            AnswerCardText.Text = text;
            AnswerCard.Visibility = Visibility.Visible;
            Canvas.SetLeft(AnswerCard, Math.Max(24, (Width - 520) / 2));
            Canvas.SetTop(AnswerCard, 22);
            _answerCardExpiresUtc = DateTime.UtcNow.AddSeconds(durationSeconds);
        });
    }

    public void ClearAllDrawings()
    {
        Dispatcher.Invoke(() =>
        {
            DrawLayer.Children.Clear();
            TrailLayer.Children.Clear();
            _drawings.Clear();
            AnswerCard.Visibility = Visibility.Collapsed;
            _answerCardExpiresUtc = null;
        });
    }

    public void RenderInk(InkDrawData ink, CapturedFrame? frame)
    {
        if (ink.Shape == "clear") { ClearAllDrawings(); return; }
        var color = ParseColor(ink.Color, Color.FromRgb(56, 189, 248));
        var ttl = ink.TtlMs is > 0 ? TimeSpan.FromMilliseconds(ink.TtlMs.Value) : TimeSpan.FromSeconds(6);
        int GetInt(string key) => ink.Params.TryGetValue(key, out var el) && el.TryGetInt32(out var v) ? v : 0;

        var parsed = ink.Shape switch
        {
            "circle" => new ParsedCommand("circle", CommandCategory.Draw, "", X: GetInt("x"), Y: GetInt("y"), Radius: Math.Max(12, GetInt("r"))),
            "rect" => new ParsedCommand("box", CommandCategory.Draw, "", X: GetInt("x"), Y: GetInt("y"), W: GetInt("w"), H: GetInt("h")),
            "arrow" => new ParsedCommand("arrow", CommandCategory.Draw, "", X: GetInt("x1"), Y: GetInt("y1"), X2: GetInt("x2"), Y2: GetInt("y2")),
            "line" => new ParsedCommand("line", CommandCategory.Draw, "", X: GetInt("x1"), Y: GetInt("y1"), X2: GetInt("x2"), Y2: GetInt("y2")),
            "text" => new ParsedCommand("label", CommandCategory.Draw, "", X: GetInt("x"), Y: GetInt("y"), Text: ink.Params.TryGetValue("text", out var t) ? t.GetString() : ""),
            _ => null
        };
        if (parsed is not null)
            RenderDrawCommand(parsed, frame, null, colorOverride: color, ttlOverride: ttl);
    }

    public void RenderDrawCommand(
        ParsedCommand cmd,
        CapturedFrame? frame,
        AxElementInfo? resolvedElement,
        Color? colorOverride = null,
        TimeSpan? ttlOverride = null)
    {
        Dispatcher.Invoke(() =>
        {
            if (cmd.Verb == "clear")
            {
                ClearAllDrawings();
                return;
            }

            if (cmd.Verb == "erase")
            {
                if (!string.IsNullOrEmpty(cmd.DrawId))
                    RemoveById(cmd.DrawId);
                return;
            }

            if (!string.IsNullOrEmpty(cmd.DrawId))
                RemoveById(cmd.DrawId);

            // Resolve #N element coordinates if provided
            int x = cmd.X ?? (resolvedElement is not null ? resolvedElement.X + resolvedElement.W / 2 : 0);
            int y = cmd.Y ?? (resolvedElement is not null ? resolvedElement.Y + resolvedElement.H / 2 : 0);
            int w = cmd.W ?? (resolvedElement?.W ?? 80);
            int h = cmd.H ?? (resolvedElement?.H ?? 36);
            int rx = cmd.X ?? (resolvedElement?.X ?? 0);
            int ry = cmd.Y ?? (resolvedElement?.Y ?? 0);

            if (cmd.Verb == "answer")
            {
                AnswerCardText.Text = cmd.Text ?? "";
                AnswerCard.Visibility = Visibility.Visible;
                Canvas.SetLeft(AnswerCard, Math.Max(24, (Width - 520) / 2));
                Canvas.SetTop(AnswerCard, 120);
                return;
            }

            var color = colorOverride ?? ParseColor(cmd.Color, cmd.Verb == "highlight" || cmd.Verb == "marker"
                ? Color.FromRgb(250, 204, 21)
                : Color.FromRgb(56, 189, 248));
            var strokeW = cmd.StrokeWidth ?? (cmd.Verb == "marker" ? 14.0 : 3.0);
            var brush = new SolidColorBrush(color);

            Point ToDip(int fx, int fy)
            {
                if (frame is null) return new Point(fx, fy);
                var (sx, sy) = InputExecutor.MapToScreen(fx, fy, frame);
                var (dx, dy) = PhysicalToDip(sx, sy);
                return new Point(dx, dy);
            }

            UIElement? created = null;

            switch (cmd.Verb)
            {
                case "point":
                {
                    var p = ToDip(x, y);
                    _targetX = p.X;
                    _targetY = p.Y;
                    SetCompanionState(CompanionVisualState.Working, cmd.Text);
                    var ring = new Ellipse
                    {
                        Width = 34, Height = 34,
                        Stroke = brush, StrokeThickness = 3,
                        Fill = new SolidColorBrush(Color.FromArgb(40, color.R, color.G, color.B))
                    };
                    Canvas.SetLeft(ring, p.X - 17);
                    Canvas.SetTop(ring, p.Y - 17);
                    created = ring;
                    break;
                }

                case "circle":
                {
                    var p = ToDip(x, y);
                    var r = cmd.Radius ?? Math.Max(24, Math.Max(w, h) / 2);
                    var pEdge = ToDip(x + r, y);
                    var rDip = Math.Max(14, Math.Abs(pEdge.X - p.X));
                    var container = new Canvas();
                    var el = new Ellipse
                    {
                        Width = rDip * 2, Height = rDip * 2,
                        Stroke = brush, StrokeThickness = strokeW,
                        Fill = new SolidColorBrush(Color.FromArgb(26, color.R, color.G, color.B))
                    };
                    Canvas.SetLeft(el, p.X - rDip);
                    Canvas.SetTop(el, p.Y - rDip);
                    container.Children.Add(el);
                    if (!string.IsNullOrWhiteSpace(cmd.Text))
                        container.Children.Add(MakePillLabel(cmd.Text, p.X - rDip, p.Y - rDip - 30, brush));
                    created = container;
                    break;
                }

                case "box":
                case "highlight":
                case "ellipse":
                {
                    var p1 = ToDip(rx, ry);
                    var p2 = ToDip(rx + w, ry + h);
                    var bw = Math.Max(8, Math.Abs(p2.X - p1.X));
                    var bh = Math.Max(8, Math.Abs(p2.Y - p1.Y));
                    var container = new Canvas();
                    Shape shape = cmd.Verb == "ellipse"
                        ? new Ellipse { Width = bw, Height = bh }
                        : new Rectangle { Width = bw, Height = bh, RadiusX = 6, RadiusY = 6 };
                    shape.Stroke = brush;
                    shape.StrokeThickness = strokeW;
                    shape.Fill = new SolidColorBrush(Color.FromArgb((byte)(cmd.Verb == "highlight" ? 65 : 28), color.R, color.G, color.B));
                    Canvas.SetLeft(shape, Math.Min(p1.X, p2.X));
                    Canvas.SetTop(shape, Math.Min(p1.Y, p2.Y));
                    container.Children.Add(shape);
                    if (!string.IsNullOrWhiteSpace(cmd.Text))
                        container.Children.Add(MakePillLabel(cmd.Text, Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y) - 30, brush));
                    created = container;
                    break;
                }

                case "line":
                case "arrow":
                {
                    var p1 = ToDip(x, y);
                    var p2 = ToDip(cmd.X2 ?? (x + 120), cmd.Y2 ?? y);
                    if (cmd.ElementId is not null && resolvedElement is not null)
                    {
                        p2 = ToDip(x, y);
                        p1 = new Point(Math.Max(20, p2.X - 110), Math.Max(20, p2.Y - 70));
                    }
                    created = MakeArrowOrLine(p1, p2, brush, strokeW, isArrow: cmd.Verb == "arrow", straight: cmd.Straight, cmd.Text);
                    break;
                }

                case "step":
                {
                    var p = ToDip(x, y);
                    var container = new Canvas();
                    var badge = new Border
                    {
                        Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
                        Background = brush,
                        Child = new TextBlock
                        {
                            Text = (cmd.StepNumber ?? 1).ToString(),
                            Foreground = Brushes.Black,
                            FontWeight = FontWeights.Bold,
                            FontSize = 13,
                            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    Canvas.SetLeft(badge, p.X - 14);
                    Canvas.SetTop(badge, p.Y - 14);
                    container.Children.Add(badge);
                    if (!string.IsNullOrWhiteSpace(cmd.Text))
                        container.Children.Add(MakePillLabel(cmd.Text, p.X + 20, p.Y - 13, brush));
                    created = container;
                    break;
                }

                case "label":
                case "text":
                case "card":
                {
                    var p = ToDip(x, y);
                    created = MakePillLabel(cmd.Text ?? "", p.X, p.Y, brush, isCard: cmd.Verb == "card");
                    break;
                }

                case "stroke":
                case "pen":
                case "marker":
                {
                    if (cmd.Points is { Count: >= 2 })
                    {
                        var poly = new Polyline
                        {
                            Stroke = cmd.Verb == "marker"
                                ? new SolidColorBrush(Color.FromArgb(110, color.R, color.G, color.B))
                                : brush,
                            StrokeThickness = strokeW,
                            StrokeStartLineCap = PenLineCap.Round,
                            StrokeEndLineCap = PenLineCap.Round,
                            StrokeLineJoin = PenLineJoin.Round
                        };
                        foreach (var (px, py) in cmd.Points)
                            poly.Points.Add(ToDip(px, py));
                        created = poly;
                    }
                    break;
                }
            }

            if (created is not null)
            {
                // Keep at most 24 active drawings
                while (_drawings.Count >= 24)
                {
                    var oldest = _drawings.FirstOrDefault(d => !d.Keep) ?? _drawings[0];
                    DrawLayer.Children.Remove(oldest.Element);
                    _drawings.Remove(oldest);
                }
                DrawLayer.Children.Add(created);
                DateTime? expires = cmd.Keep ? null : DateTime.UtcNow + (ttlOverride ?? TimeSpan.FromSeconds(6));
                _drawings.Add(new DrawnEntry(cmd.DrawId, created, expires, cmd.Keep));
            }
        });
    }

    private void RemoveById(string id)
    {
        for (var i = _drawings.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_drawings[i].Id, id, StringComparison.OrdinalIgnoreCase))
            {
                DrawLayer.Children.Remove(_drawings[i].Element);
                _drawings.RemoveAt(i);
            }
        }
    }

    private void PruneExpiredDrawings()
    {
        var now = DateTime.UtcNow;
        for (var i = _drawings.Count - 1; i >= 0; i--)
        {
            if (_drawings[i].ExpiresAtUtc is { } exp && now >= exp)
            {
                DrawLayer.Children.Remove(_drawings[i].Element);
                _drawings.RemoveAt(i);
            }
        }
        if (_answerCardExpiresUtc is { } cardExp && now >= cardExp)
        {
            AnswerCard.Visibility = Visibility.Collapsed;
            _answerCardExpiresUtc = null;
        }
    }

    private void OnFrameRender(object? sender, EventArgs e)
    {
        if (!_orbActive) return;

        var dx = _targetX - _curX;
        var dy = _targetY - _curY;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist > 0.5)
        {
            _curX += dx * 0.22;
            _curY += dy * 0.22;

            // Drop subtle comet trail while gliding
            if (dist > 14 && (DateTime.UtcNow - _lastTrailUtc).TotalMilliseconds > 28)
            {
                _lastTrailUtc = DateTime.UtcNow;
                var dot = new Ellipse
                {
                    Width = 8, Height = 8,
                    Fill = new SolidColorBrush(Color.FromArgb(110, 56, 189, 248))
                };
                Canvas.SetLeft(dot, _curX - 4);
                Canvas.SetTop(dot, _curY - 4);
                TrailLayer.Children.Add(dot);
                if (TrailLayer.Children.Count > 14) TrailLayer.Children.RemoveAt(0);
            }
        }
        else if (TrailLayer.Children.Count > 0)
        {
            TrailLayer.Children.RemoveAt(0);
        }

        Canvas.SetLeft(CompanionOrb, _curX - 23);
        Canvas.SetTop(CompanionOrb, _curY - 23);

        // Animate pulse ring (reacts to microphone amplitude when listening)
        var t = Environment.TickCount64 / 1000.0;
        var scale = _state == CompanionVisualState.Listening
            ? 1.0 + _voiceLevel * 0.95
            : 1.0 + 0.14 * Math.Sin(t * 4.2);
        PulseScale.ScaleX = scale;
        PulseScale.ScaleY = scale;
    }

    private static UIElement MakePillLabel(string text, double x, double y, Brush accent, bool isCard = false)
    {
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(232, 18, 20, 28)),
            BorderBrush = accent,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(isCard ? 10 : 8),
            Padding = isCard ? new Thickness(12, 8, 12, 8) : new Thickness(8, 4, 8, 4),
            MaxWidth = isCard ? 360 : 280,
            Child = new TextBlock
            {
                Text = text,
                Foreground = Brushes.White,
                FontSize = isCard ? 12.5 : 12,
                FontWeight = isCard ? FontWeights.Normal : FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            }
        };
        Canvas.SetLeft(border, Math.Max(8, x));
        Canvas.SetTop(border, Math.Max(8, y));
        return border;
    }

    private static UIElement MakeArrowOrLine(Point p1, Point p2, Brush brush, double strokeW, bool isArrow, bool straight, string? label)
    {
        var container = new Canvas();
        var geom = new PathGeometry();
        var fig = new PathFigure { StartPoint = p1 };

        Point ctrl = new((p1.X + p2.X) / 2, (p1.Y + p2.Y) / 2);
        if (!straight && isArrow)
        {
            var nx = -(p2.Y - p1.Y) * 0.15;
            var ny = (p2.X - p1.X) * 0.15;
            ctrl = new Point(ctrl.X + nx, ctrl.Y + ny);
            fig.Segments.Add(new QuadraticBezierSegment(ctrl, p2, true));
        }
        else
        {
            fig.Segments.Add(new LineSegment(p2, true));
        }
        geom.Figures.Add(fig);
        container.Children.Add(new System.Windows.Shapes.Path
        {
            Data = geom,
            Stroke = brush,
            StrokeThickness = strokeW,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });

        if (isArrow)
        {
            var angle = Math.Atan2(p2.Y - ctrl.Y, p2.X - ctrl.X);
            const double headLen = 14;
            var a1 = new Point(p2.X - headLen * Math.Cos(angle - 0.45), p2.Y - headLen * Math.Sin(angle - 0.45));
            var a2 = new Point(p2.X - headLen * Math.Cos(angle + 0.45), p2.Y - headLen * Math.Sin(angle + 0.45));
            var head = new Polygon { Fill = brush, Points = [p2, a1, a2] };
            container.Children.Add(head);
        }

        if (!string.IsNullOrWhiteSpace(label))
            container.Children.Add(MakePillLabel(label, p1.X, p1.Y - 28, brush));

        return container;
    }

    private static Color ParseColor(string? name, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        if (name.StartsWith('#'))
        {
            try { return (Color)System.Windows.Media.ColorConverter.ConvertFromString(name); }
            catch { return fallback; }
        }
        return name.ToLowerInvariant() switch
        {
            "red" => Color.FromRgb(248, 113, 113),
            "orange" => Color.FromRgb(251, 146, 60),
            "yellow" => Color.FromRgb(250, 204, 21),
            "green" => Color.FromRgb(74, 222, 128),
            "mint" => Color.FromRgb(52, 211, 153),
            "teal" => Color.FromRgb(45, 212, 191),
            "cyan" => Color.FromRgb(56, 189, 248),
            "blue" => Color.FromRgb(96, 165, 250),
            "indigo" => Color.FromRgb(129, 140, 248),
            "purple" => Color.FromRgb(192, 132, 252),
            "pink" => Color.FromRgb(244, 114, 182),
            "white" => Colors.White,
            "gray" => Color.FromRgb(148, 163, 184),
            _ => fallback
        };
    }
}
