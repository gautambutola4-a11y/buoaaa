using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Buoaaa.Core;

namespace Buoaaa.App.Controls;

/// <summary>The voice icon: a glowing blue cloud that breathes, with four bars that follow your voice.</summary>
public sealed class Orb : FrameworkElement
{
    static readonly double[] rest = [.16, .30, .23, .13];
    static readonly Color skyTop = Color.FromRgb(0x5C, 0xC2, 0xFF), skyBottom = Color.FromRgb(0x1C, 0x7C, 0xF2);
    static readonly Brush sky = Freeze(new LinearGradientBrush(skyTop, skyBottom, 90)),
        lamp = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80))), ink = Freeze(new SolidColorBrush(Color.FromRgb(0x07, 0x0A, 0x0F))),
        halo = Glow(Color.FromRgb(0x3F, 0xA9, 0xFF), .95), shine = Glow(Colors.White, .85),
        aqua = Glow(Color.FromRgb(0x9B, 0xF0, 0xFF), .8), deep = Glow(Color.FromRgb(0x0B, 0x4F, 0xE0), .7);

    readonly double[] bars = [.16, .30, .23, .13];
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly DispatcherTimer slow = new() { Interval = TimeSpan.FromMilliseconds(66) }; // calm and cheap while idle
    double shown, glow = .4, spin, lastTime; bool fast;

    static Brush Freeze(Brush b) { b.Freeze(); return b; }
    static Brush Glow(Color c, double alpha)
    {
        var g = new RadialGradientBrush();
        foreach (var (at, a) in new[] { (0.0, 1.0), (.45, .55), (.75, .15), (1, 0) })
            g.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(255 * alpha * a), c.R, c.G, c.B), at));
        return Freeze(g);
    }

    public static readonly DependencyProperty MoodProperty = DependencyProperty.Register(nameof(Mood), typeof(Mood), typeof(Orb), new PropertyMetadata(Mood.Idle, (d, _) => ((Orb)d).Pace()));
    public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(nameof(Level), typeof(double), typeof(Orb), new PropertyMetadata(0.0));
    public static readonly DependencyProperty WaitingProperty = DependencyProperty.Register(nameof(Waiting), typeof(bool), typeof(Orb), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public Mood Mood { get => (Mood)GetValue(MoodProperty); set => SetValue(MoodProperty, value); }
    /// <summary>Loudness of the voice, 0 to 1.</summary>
    public double Level { get => (double)GetValue(LevelProperty); set => SetValue(LevelProperty, value); }
    /// <summary>Shows the small green light: the microphone is waiting for the wake phrase.</summary>
    public bool Waiting { get => (bool)GetValue(WaitingProperty); set => SetValue(WaitingProperty, value); }

    public Orb()
    {
        slow.Tick += (_, _) => Step();
        Loaded += (_, _) => Pace();
        Unloaded += (_, _) => { slow.Stop(); if (fast) { fast = false; CompositionTarget.Rendering -= Frame; } };
    }

    /// <summary>Smooth while busy, 15 frames a second while idle, still when Windows animations are off.</summary>
    void Pace()
    {
        bool want = Mood != Mood.Idle;
        if (want != fast) { fast = want; if (fast) CompositionTarget.Rendering += Frame; else CompositionTarget.Rendering -= Frame; }
        if (!fast && SystemParameters.ClientAreaAnimation) slow.Start(); else slow.Stop();
        Step();
    }

    void Frame(object s, EventArgs e) => Step();
    protected override Geometry GetLayoutClip(Size available) => null; // the glow may spill over

    void Step()
    {
        double t = clock.Elapsed.TotalSeconds, dt = Math.Min(.1, t - lastTime); lastTime = t;
        bool still = !SystemParameters.ClientAreaAnimation; var mood = Mood;
        double level = mood is Mood.Listening or Mood.Speaking ? Level : 0, ease = 1 - Math.Exp(-dt * 14);
        shown += (level - shown) * ease;
        double wantGlow = .42 + .14 * Math.Sin(t * 1.5), speed = .5;
        if (mood == Mood.Listening) { wantGlow = .62 + .75 * shown; speed = 1.2 + 2 * shown; }
        else if (mood == Mood.Thinking) { wantGlow = .75 + .2 * Math.Sin(t * 5); speed = 4.2; }
        else if (mood == Mood.Speaking) { wantGlow = .8 + .22 * Math.Sin(t * 7.5) * Math.Sin(t * 2.3) + .3 * shown; speed = 1.8; }
        if (still) { wantGlow = mood == Mood.Idle ? .42 : .8; speed = 0; }
        glow += (wantGlow - glow) * ease; spin += dt * speed;

        for (int i = 0; i < 4; i++)
        {
            double to = rest[i];
            if (mood == Mood.Listening) to = .09 + shown * (.27 + .12 * Math.Sin(t * 13 + i * 1.9)) * (i is 1 or 2 ? 1 : .7);
            else if (mood == Mood.Thinking) to = still ? .16 : .1 + .2 * Math.Pow(Math.Max(0, Math.Sin(t * 5 - i * .8)), 2);
            else if (mood == Mood.Speaking) to = still ? .2 : .17 + (.09 + .16 * shown) * Math.Sin(t * 9 + i * 1.7) + .08 * shown;
            bars[i] += (Math.Clamp(to, .07, .36) - bars[i]) * (dt <= 0 ? 1 : 1 - Math.Exp(-dt * 26));
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext d)
    {
        double s = ActualWidth, r = s * (.62 + .24 * glow); // the glow spills past the edge of the bar
        d.PushOpacity(Math.Min(1, glow)); d.DrawEllipse(halo, null, new Point(s / 2, s * .54), r, r * .92); d.Pop();
        Draw(d, s, bars, spin);
        if (Waiting) { var c = new Point(s * .90, s * .84); d.DrawEllipse(ink, null, c, 6.5, 6.5); d.DrawEllipse(lamp, null, c, 4, 4); }
    }

    static Geometry Cloud(double s, double a)
    {
        double Drift(double k) => .012 * Math.Sin(a * 1.7 + k); // each puff moves a little on its own, so the cloud looks alive
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        g.Children.Add(new RectangleGeometry(new Rect(s * .03, s * .48, s * .94, s * .37), s * .185, s * .185));
        g.Children.Add(new EllipseGeometry(new Point(s * (.27 + Drift(0)), s * (.46 + Drift(1.3))), s * (.195 + Drift(2)), s * (.195 + Drift(2))));
        g.Children.Add(new EllipseGeometry(new Point(s * (.52 + Drift(2.1)), s * (.40 + Drift(3.4))), s * (.275 + Drift(4)), s * (.275 + Drift(4))));
        g.Children.Add(new EllipseGeometry(new Point(s * (.76 + Drift(4.4)), s * (.51 + Drift(5.2))), s * (.185 + Drift(1)), s * (.185 + Drift(1))));
        g.Freeze();
        return g;
    }

    static void Draw(DrawingContext d, double s, double[] h, double a)
    {
        var cloud = Cloud(s, a);
        d.DrawGeometry(sky, null, cloud);
        d.PushClip(cloud); // light moving around inside
        d.DrawEllipse(deep, null, new Point(s * (.5 + .34 * Math.Cos(a + 2.6)), s * (.82 + .06 * Math.Sin(a))), s * .42, s * .30);
        d.DrawEllipse(aqua, null, new Point(s * (.5 + .36 * Math.Cos(a)), s * (.52 + .2 * Math.Sin(a * 1.3))), s * .36, s * .32);
        d.DrawEllipse(shine, null, new Point(s * (.44 + .1 * Math.Sin(a * .8)), s * .2), s * .34, s * .2);
        d.Pop();

        double w = s * .068, gap = s * .058, x = s * .5 - (4 * w + 3 * gap) / 2, mid = s * .575;
        for (int i = 0; i < 4; i++)
        {
            double bh = Math.Max(w, s * h[i] * 1.25);
            d.DrawRoundedRectangle(Brushes.White, null, new Rect(x + i * (w + gap), mid - bh / 2, w, bh), w / 2, w / 2);
        }
    }

    // ---------- the app icon, from the same drawing ----------
    public static BitmapSource Icon(int size)
    {
        var v = new DrawingVisual();
        using (var d = v.RenderOpen()) Draw(d, size, rest, .6);
        var b = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32); b.Render(v); b.Freeze();
        return b;
    }

    public static void WriteIcon(string path)
    {
        int[] sizes = [16, 20, 24, 32, 48, 64, 256];
        var pictures = sizes.Select(n =>
        {
            var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(Icon(n)));
            var ms = new MemoryStream(); e.Save(ms); return ms.ToArray();
        }).ToArray();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int at = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] % 256)); w.Write((byte)(sizes[i] % 256)); w.Write((short)0); w.Write((short)1); w.Write((short)32);
            w.Write(pictures[i].Length); w.Write(at); at += pictures[i].Length;
        }
        foreach (var p in pictures) w.Write(p);
    }
}
