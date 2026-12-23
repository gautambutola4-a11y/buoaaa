using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Automation;
using Buoaaa.Core;
using Forms = System.Windows.Forms;

namespace Buoaaa.Automation;

/// <summary>Takes pictures of the screen and reads the controls on it.</summary>
public sealed class ScreenReader
{
    static readonly ControlType[] kinds = [
        ControlType.Button, ControlType.Hyperlink, ControlType.Edit, ControlType.MenuItem, ControlType.TabItem, ControlType.ListItem,
        ControlType.CheckBox, ControlType.RadioButton, ControlType.ComboBox, ControlType.TreeItem, ControlType.SplitButton, ControlType.Document ];
    static readonly ImageCodecInfo jpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");

    /// <summary>The monitor in the last picture. Positions from the AI are measured on it.</summary>
    public Rectangle Screen { get; private set; }

    /// <summary>Runs a call into another app, but never waits longer than the limit.</summary>
    public static T Within<T>(Func<T> f, int ms, T otherwise)
    {
        var t = Task.Run(f);
        try { return t.Wait(ms) ? t.Result : otherwise; }
        catch (AggregateException e)
        {
            Debug.WriteLine(e.Flatten().InnerException); // the other app closed or refused; carry on without its details
            return otherwise;
        }
    }

    public static List<ScreenControl> ReadControls(IntPtr hwnd, int max)
    {
        var bounds = Forms.Screen.FromHandle(hwnd).Bounds;
        return Within(() =>
        {
            var list = new List<ScreenControl>();
            var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            cache.Add(AutomationElement.NameProperty); cache.Add(AutomationElement.BoundingRectangleProperty); cache.Add(AutomationElement.ControlTypeProperty);
            var cond = new AndCondition(
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new PropertyCondition(AutomationElement.IsEnabledProperty, true),
                new OrCondition([.. kinds.Select(k => (Condition)new PropertyCondition(AutomationElement.ControlTypeProperty, k))]));
            var window = AutomationElement.FromHandle(hwnd); // must be fetched before the cache is active
            AutomationElementCollection found;
            using (cache.Activate()) found = window.FindAll(TreeScope.Descendants, cond);
            foreach (AutomationElement e in found)
            {
                var r = e.Cached.BoundingRectangle;
                if (r.IsEmpty || r.Width < 4 || r.Height < 4) continue;
                var box = Rectangle.Intersect(bounds, new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height));
                if (box.Width < 4 || box.Height < 4) continue;
                string kind = e.Cached.ControlType.ProgrammaticName.Replace("ControlType.", "");
                string name = (e.Cached.Name ?? "").Trim();
                if (name.Length == 0 && kind != "Edit" && kind != "Button") continue;
                if (name.Length > 80) name = name[..80];
                list.Add(new ScreenControl { Id = list.Count + 1, Name = name, Kind = kind, Box = box });
                if (list.Count >= max) break;
            }
            return list;
        }, 1800, []);
    }

    /// <summary>A full-size picture of the monitor that shows the given window.</summary>
    public Bitmap Capture(IntPtr window)
    {
        var area = Forms.Screen.FromHandle(window).Bounds;
        var bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb);
        try { using var g = Graphics.FromImage(bmp); g.CopyFromScreen(area.Location, Point.Empty, area.Size); }
        catch (Exception) { bmp.Dispose(); throw new AssistantException("Windows didn't allow a screenshot just now."); }
        Screen = area;
        return bmp;
    }

    static Bitmap Shrink(Bitmap b, int width)
    {
        double k = Math.Min(1, width / (double)b.Width);
        var small = new Bitmap((int)(b.Width * k), (int)(b.Height * k), PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(small);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(b, 0, 0, small.Width, small.Height);
        return small;
    }

    public static byte[] ToJpeg(Bitmap picture, int width, long quality)
    {
        using var small = Shrink(picture, width);
        using var p = new EncoderParameters(1); p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        var ms = new MemoryStream();
        small.Save(ms, jpegCodec, p);
        return ms.ToArray();
    }

    byte[] lastTiny;

    /// <summary>One frame of the live view, or null when the screen has hardly changed since the last one.</summary>
    public byte[] LiveFrame(IntPtr window, bool always)
    {
        using var full = Capture(window);
        using var tiny = Shrink(full, 96);
        var data = tiny.LockBits(new Rectangle(0, 0, tiny.Width, tiny.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var now = new byte[data.Stride * tiny.Height];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, now, 0, now.Length);
        tiny.UnlockBits(data);
        bool changed = lastTiny == null || lastTiny.Length != now.Length;
        if (!changed)
        {
            int different = 0;
            for (int i = 0; i < now.Length; i++) if (Math.Abs(now[i] - lastTiny[i]) > 14) different++;
            changed = different > now.Length / 250; // a blinking cursor is not worth sending
        }
        if (!changed && !always) return null;
        lastTiny = now;
        return ToJpeg(full, 1280, 68);
    }
}
