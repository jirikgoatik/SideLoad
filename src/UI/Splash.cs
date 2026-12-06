using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace SideLoad.UI;

/// <summary>
/// The start screen: the worm crawls out of the bitten apple and the view zooms in on it
/// (assets\worm_eats_apple_*.svg, drawn here with the same 120×120 geometry and timing).
/// It covers the window, plays once and fades away.
/// </summary>
public sealed class Splash : Grid
{
    public const string AppleData = "M23.713 74.997C26.949 93.812 39.893 108 50 108C55 108 56 105 60 105C64 105 65 108 70 108"
        + "C82 108 98 88 97 64C96 34 70 32 60 42C52.005 34.005 33.783 33.680 26.286 49.203"
        + "C32.971 50.396 37.611 56.534 36.937 63.291C36.263 70.048 30.502 75.147 23.713 74.997Z";

    private const double Duration = 2.0;           // seconds, like the SVG
    private readonly Canvas _scene = new() { Width = 120, Height = 120 };
    private readonly TranslateTransform _wormMove = new(36, 48);
    private readonly MatrixTransform _camera = new();
    private DateTime _start;
    private bool _finishing;

    public Splash()
    {
        SetResourceReference(BackgroundProperty, "WindowBg");
        bool dark = Theme.IsDark;
        var worm = Brush(dark ? "#A98BFF" : "#7C4DFF");
        var ink = Brush(dark ? "#0A84FF" : "#007AFF");
        var appleFill = Brush(dark ? "#172A4D" : "#D9E7FF");
        var leafFill = Brush(dark ? "#24467F" : "#9CC3FF");

        // worm behind the apple: a mirrored, half-size copy of the icon
        var wormInner = Worm(worm, headOnBackground: true);
        wormInner.RenderTransform = new MatrixTransform(-0.5, 0, 0, 0.5, 60, 0);
        var wormOuter = new Canvas { RenderTransform = _wormMove };
        wormOuter.Children.Add(wormInner);
        _scene.Children.Add(wormOuter);

        _scene.Children.Add(Stroked(AppleData, ink, 4, appleFill));
        _scene.Children.Add(Stroked("M60 42C59 34 60 28 63 24", ink, 4, null));
        _scene.Children.Add(Stroked("M62 30C67 22 77 21 82 25C76 32 68 34 62 30Z", ink, 4, leafFill));
        _scene.RenderTransform = _camera;

        // not clipped to the 120×120 box: while zooming the apple grows past it to the window's edges
        ClipToBounds = true;
        var frame = new Grid { Width = 120, Height = 120 };
        frame.Children.Add(_scene);
        Children.Add(new Viewbox { Child = frame, Width = 300, Height = 300, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });

        Loaded += (_, _) => { _start = DateTime.UtcNow; CompositionTarget.Rendering += OnFrame; };
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnFrame;
        MouseLeftButtonUp += (_, _) => Finish();     // a click skips it
    }

    /// <summary>Raised once the splash has faded out; the owner removes it.</summary>
    public event Action? Done;

    private void OnFrame(object? sender, EventArgs e)
    {
        double t = (DateTime.UtcNow - _start).TotalSeconds / Duration;
        Show(t);
        if (t >= 1.25) Finish();                     // hold the last frame a moment
    }

    /// <summary>Puts the scene at time <paramref name="t"/> (0–1 of the 2 s animation).</summary>
    public void Show(double t)
    {
        // worm: holds until 12 %, crawls out until 60 %
        double w = Segment(t, 0.12, 0.60, 0.4, 0, 0.6, 1);
        _wormMove.X = Lerp(36, -2, w);
        _wormMove.Y = Lerp(48, 20, w);

        // camera: viewBox 0 0 120 120 → -6 22 46 46 between 62 % and 86 %
        double c = Segment(t, 0.62, 0.86, 0.45, 0, 0.55, 1);
        double vx = Lerp(0, -6, c), vy = Lerp(0, 22, c), vw = Lerp(120, 46, c);
        double s = 120 / vw;
        _camera.Matrix = new Matrix(s, 0, 0, s, -vx * s, -vy * s);
    }

    private void Finish()
    {
        if (_finishing) return;
        _finishing = true;
        IsHitTestVisible = false;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(320)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        fade.Completed += (_, _) => { CompositionTarget.Rendering -= OnFrame; Done?.Invoke(); };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>The worm from assets\worm_icon.svg in its own 120×120 space.</summary>
    public static Canvas Worm(Brush stroke, bool headOnBackground = false, double weight = 1)
    {
        var c = new Canvas { Width = 120, Height = 120 };
        foreach (var (x, y, r) in new[] { (32, 92, 7), (44, 80, 7), (58, 74, 7), (72, 80, 7), (82, 88, 7), (88, 74, 7), (90, 58, 6) })
            c.Children.Add(Circle(x, y, r, stroke, 4 * weight, null));
        var head = Circle(96, 38, 17, stroke, 5 * weight, null);
        if (headOnBackground) head.SetResourceReference(Shape.FillProperty, "WindowBg");   // hides the body behind it
        c.Children.Add(head);
        c.Children.Add(Stroked("M90 22C91 16 95 13 100 11", stroke, 3 * weight, null));
        c.Children.Add(Dot(101, 10, 2.5, stroke));
        c.Children.Add(Dot(89, 35, 3.5, stroke));
        c.Children.Add(Dot(103, 35, 3.5, stroke));
        c.Children.Add(Stroked("M82 45L86 44", stroke, 2.5 * weight, null));
        c.Children.Add(Stroked("M106 45L110 44", stroke, 2.5 * weight, null));
        c.Children.Add(Stroked("M91 45Q96 50 101 45", stroke, 2.5 * weight, null));
        return c;
    }

    private static Ellipse Circle(double x, double y, double r, Brush stroke, double width, Brush? fill)
    {
        var e = new Ellipse { Width = 2 * r, Height = 2 * r, Stroke = stroke, StrokeThickness = width, Fill = fill };
        Canvas.SetLeft(e, x - r); Canvas.SetTop(e, y - r);
        return e;
    }

    private static Ellipse Dot(double x, double y, double r, Brush fill)
    {
        var e = new Ellipse { Width = 2 * r, Height = 2 * r, Fill = fill };
        Canvas.SetLeft(e, x - r); Canvas.SetTop(e, y - r);
        return e;
    }

    private static Path Stroked(string data, Brush stroke, double width, Brush? fill) => new()
    {
        Data = Geometry.Parse(data), Stroke = stroke, StrokeThickness = width, Fill = fill,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
    };

    private static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>Progress between two key times, eased with an SVG keySpline (cubic-bezier).</summary>
    private static double Segment(double t, double from, double to, double x1, double y1, double x2, double y2)
    {
        if (t <= from) return 0;
        if (t >= to) return 1;
        return Bezier((t - from) / (to - from), x1, y1, x2, y2);
    }

    public static double Bezier(double x, double x1, double y1, double x2, double y2)
    {
        static double B(double u, double p1, double p2) => 3 * (1 - u) * (1 - u) * u * p1 + 3 * (1 - u) * u * u * p2 + u * u * u;
        double lo = 0, hi = 1, u = x;
        for (int i = 0; i < 30; i++)
        {
            u = (lo + hi) / 2;
            if (B(u, x1, x2) < x) lo = u; else hi = u;
        }
        return B(u, y1, y2);
    }
}
