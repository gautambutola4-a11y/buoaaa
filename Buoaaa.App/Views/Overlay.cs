using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Buoaaa.Automation;
using Buoaaa.Core;

namespace Buoaaa.App.Views;

/// <summary>Full-screen, click-through layer for numbers, circles, boxes, arrows and notes.</summary>
public sealed class Overlay : Window
{
    readonly Canvas canvas = new(); readonly DispatcherTimer timer = new();
    double scale = 1; bool numbered;

    static Brush Find(string key) => (Brush)Application.Current.Resources[key];

    public Overlay()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = null; Topmost = true;
        ShowInTaskbar = false; ShowActivated = false; IsHitTestVisible = false; Title = AppInfo.Name + " overlay"; Content = canvas;
        Left = SystemParameters.VirtualScreenLeft; Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth; Height = SystemParameters.VirtualScreenHeight;
        timer.Tick += (_, _) => Clear();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        Native.AddExStyle(new WindowInteropHelper(this).Handle, Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
        scale = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice.M11;
    }

    public void Clear() { numbered = false; timer.Stop(); canvas.Children.Clear(); Hide(); }

    void Keep(int seconds) { timer.Stop(); timer.Interval = TimeSpan.FromSeconds(seconds); timer.Start(); }
    double PX(double x) => x / scale - Left;
    double PY(double y) => y / scale - Top;
    void Put(UIElement e, double left, double top) { Canvas.SetLeft(e, left); Canvas.SetTop(e, top); canvas.Children.Add(e); }

    static Border Chip(string s, double size, double max = 320) => new() {
        Background = Find("Accent"), CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 2, 8, 4), MaxWidth = max,
        Child = new TextBlock { Text = s, FontFamily = (FontFamily)Application.Current.Resources["Text"], FontSize = size, FontWeight = FontWeights.SemiBold, Foreground = Find("Ink"), TextWrapping = TextWrapping.Wrap } };

    public void Numbers(List<ScreenControl> controls)
    {
        Clear(); numbered = true; Show();
        foreach (var c in controls) { var chip = Chip(c.Id.ToString(), 11.5); chip.Padding = new Thickness(5, 1, 5, 2); Put(chip, PX(c.Box.X), PY(c.Box.Y)); }
        Keep(20);
    }

    public void Draw(ScreenMark m)
    {
        if (numbered) Clear(); // drawings and numbers together would be a muddle
        if (!IsVisible) { canvas.Children.Clear(); Show(); }
        double x = PX(m.X), y = PY(m.Y), x2 = PX(m.X2), y2 = PY(m.Y2);
        double left = x, top = y; // where the label goes
        switch (m.Kind)
        {
            case "arrow":
                double angle = Math.Atan2(y2 - y, x2 - x);
                if (Math.Abs(x2 - x) + Math.Abs(y2 - y) < 40) { x = x2 - 90; y = y2 - 70; angle = Math.Atan2(70, 90); } // no length given: come in from the upper left
                Point Tip(double turn) => new(x2 + 20 * Math.Cos(angle + turn), y2 + 20 * Math.Sin(angle + turn));
                var figure = new GeometryGroup();
                figure.Children.Add(new LineGeometry(new Point(x, y), new Point(x2, y2)));
                figure.Children.Add(new LineGeometry(Tip(Math.PI - .5), new Point(x2, y2)));
                figure.Children.Add(new LineGeometry(Tip(Math.PI + .5), new Point(x2, y2)));
                Put(Stroke(new Path { Data = figure, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round }), 0, 0);
                left = x - 20; top = y - 34;
                break;
            case "box":
                double w = Math.Max(24, Math.Abs(x2 - x)), h = Math.Max(20, Math.Abs(y2 - y));
                left = Math.Min(x, x2); top = Math.Min(y, y2);
                Put(Stroke(new Rectangle { Width = w + 8, Height = h + 8, RadiusX = 8, RadiusY = 8 }), left - 4, top - 4);
                top -= 38;
                break;
            case "note": break;
            default:
                var ring = Stroke(new Ellipse { Width = 56, Height = 56, RenderTransformOrigin = new Point(.5, .5) });
                if (SystemParameters.ClientAreaAnimation)
                {
                    var grow = new ScaleTransform(1, 1); ring.RenderTransform = grow;
                    var a = new DoubleAnimation(1.7, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                    grow.BeginAnimation(ScaleTransform.ScaleXProperty, a); grow.BeginAnimation(ScaleTransform.ScaleYProperty, a);
                }
                Put(ring, x - 28, y - 28);
                left = x + 36; top = y - 14;
                break;
        }
        if (!string.IsNullOrWhiteSpace(m.Label))
        {
            var chip = Chip(m.Label, 14); chip.Measure(new Size(320, 400));
            Put(chip, Math.Clamp(left, 4, Math.Max(4, Width - chip.DesiredSize.Width - 4)), Math.Clamp(top, 4, Math.Max(4, Height - chip.DesiredSize.Height - 4)));
        }
        Keep(14);
    }

    static Shape Stroke(Shape s)
    {
        s.Stroke = Find("Accent"); s.StrokeThickness = 4;
        s.Effect = new DropShadowEffect { BlurRadius = 14, ShadowDepth = 0, Color = Color.FromRgb(0x1C, 0x9C, 0xFF), Opacity = .9 };
        return s;
    }
}

/// <summary>The assistant's own pointer: a small glowing arrow that glides to where it works.</summary>
public sealed class CursorWindow : Window
{
    readonly DispatcherTimer rest = new() { Interval = TimeSpan.FromSeconds(3.5) };
    readonly TextBlock name; double scale = 1; bool placed;
    const double Pad = 22;

    public CursorWindow()
    {
        WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = null; Topmost = true; ShowInTaskbar = false; ShowActivated = false;
        IsHitTestVisible = false; ResizeMode = ResizeMode.NoResize; SizeToContent = SizeToContent.WidthAndHeight; Title = AppInfo.Name + " pointer";
        var arrow = new Path {
            Data = Geometry.Parse("M0,0 L0,21 L5.6,16 L14.5,15.4 Z"), Fill = new LinearGradientBrush(Color.FromRgb(0x7C, 0xE0, 0xFF), Color.FromRgb(0x1C, 0x7C, 0xF2), 60),
            Stroke = Brushes.White, StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round,
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 0, Color = Color.FromRgb(0x2B, 0xA6, 0xFF), Opacity = 1 } };
        name = new TextBlock { Text = AppInfo.Name, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)Application.Current.Resources["Ink"] };
        var chip = new Border { Background = (Brush)Application.Current.Resources["Accent"], CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 1, 7, 2.5), Child = name, Margin = new Thickness(14, 20, 0, 0) };
        var grid = new Grid { Margin = new Thickness(Pad) }; grid.Children.Add(chip); grid.Children.Add(arrow);
        arrow.HorizontalAlignment = HorizontalAlignment.Left; arrow.VerticalAlignment = VerticalAlignment.Top;
        Content = grid;
        rest.Tick += (_, _) => { rest.Stop(); placed = false; Hide(); };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        Native.AddExStyle(new WindowInteropHelper(this).Handle, Native.WS_EX_TRANSPARENT | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
        scale = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice.M11;
    }

    public void GoTo(int x, int y)
    {
        double left = x / scale - Pad, top = y / scale - Pad;
        if (!placed) { Native.GetCursorPos(out var p); BeginAnimation(LeftProperty, null); BeginAnimation(TopProperty, null); Left = p.X / scale - Pad; Top = p.Y / scale - Pad; }
        if (!IsVisible) Show();
        placed = true;
        var time = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 170 : 1); var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(LeftProperty, new DoubleAnimation(left, time) { EasingFunction = ease });
        BeginAnimation(TopProperty, new DoubleAnimation(top, time) { EasingFunction = ease });
        rest.Stop(); rest.Start();
    }
}
