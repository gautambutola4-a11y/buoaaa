using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Automation;
using Buoaaa.Core;
using NAudio.CoreAudioApi;

namespace Buoaaa.Automation;

/// <summary>Does things on the desktop. Every method runs on a worker thread.</summary>
public sealed class DesktopController(IDesktopUi ui, ApplicationLauncher apps, ScreenReader screen)
{
    List<ScreenControl> marks = [];

    /// <summary>Set while a job runs, so the assistant waits when the user takes the mouse.</summary>
    public UserActivity User { get; set; }

    /// <summary>The window in front. Replaced only by tests.</summary>
    public Func<IntPtr> Front { get; set; } = Native.GetForegroundWindow;

    // ---------- staying in the right window ----------
    IntPtr seen; bool guarded;

    /// <summary>A new request starts in this window.</summary>
    public void Begin(IntPtr window) { seen = window; marks = []; }

    /// <summary>
    /// Runs a step chosen by the AI. Between its look and its click the user may have moved to another window,
    /// so every such step is refused unless the window in front is still the one the AI knows about.
    /// </summary>
    public T Guard<T>(Func<T> step) { guarded = true; try { return step(); } finally { guarded = false; } }

    /// <summary>A window and the dialogs that belong to it count as one.</summary>
    static bool Together(IntPtr a, IntPtr b)
    {
        if (a == b) return true;
        IntPtr x = Native.GetAncestor(a, 3), y = Native.GetAncestor(b, 3);
        return x != IntPtr.Zero && x == y;
    }

    IntPtr FocusTarget()
    {
        IntPtr now = Front();
        if (now == IntPtr.Zero || Native.IsOurs(now))
        {
            Native.Focus(ui.Target);
            now = Front();
            if (Native.IsOurs(now)) throw new AssistantException("I couldn't switch back to your app. Click it once, then try again.");
        }
        if (!guarded) return now;
        if (seen == IntPtr.Zero) seen = now;
        if (!Together(now, seen)) throw new AssistantException("The window in front has changed to “" + Short(Native.Title(now)) + "”, so nothing was done. Go on there only if that is what the user asked about. Otherwise use switch_window first.");
        return now;
    }

    // ---------- helpers ----------

    /// <summary>Asks first when the settings say so, then waits if the user is using the mouse.</summary>
    void Allow(bool risky, string question, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ui.Permission != Permission.Always && (risky || ui.Permission == Permission.AskAll) && !ui.Confirm(question, ct)) throw new DeclinedException();
        ct.ThrowIfCancellationRequested();
        GiveWay(ct);
    }

    void GiveWay(CancellationToken ct) => User?.WaitForUser(() => ui.Status("Paused while you use the mouse"), ct);

    sealed class Focused { public string Name = ""; public bool Password, Button; }

    static Focused FocusedControl() => ScreenReader.Within(() =>
    {
        var e = AutomationElement.FocusedElement;
        return e == null ? new Focused() : new Focused { Name = e.Current.Name ?? "", Password = e.Current.IsPassword, Button = e.Current.ControlType == ControlType.Button };
    }, 1200, new Focused());

    static string Short(string s) => s.Length > 50 ? s[..50] + "…" : s;
    static string ActiveWindow => Native.Title(Native.GetForegroundWindow());

    // ---------- opening ----------
    public string Open(string what, CancellationToken ct)
    {
        var item = apps.Find(what) ?? throw new NotFoundException("I can't find an app called “" + what + "”.");
        Allow(false, "Open " + item.Name + "?", ct);
        ui.Status("Opening " + item.Name);
        IntPtr before = Native.GetForegroundWindow();
        ApplicationLauncher.Open(item);
        for (int i = 0; i < 80; i++)
        {
            if (ct.WaitHandle.WaitOne(50)) ct.ThrowIfCancellationRequested();
            IntPtr now = Native.GetForegroundWindow();
            if (now != before && !Native.IsOurs(now) && Native.Title(now).Length > 0)
            {
                Begin(now);
                return "Opened " + item.Name + ". Active window: " + Native.Title(now);
            }
        }
        return "Started " + item.Name + ". Its window is not in front yet.";
    }

    public string Browse(string url, CancellationToken ct)
    {
        url = ApplicationLauncher.WebAddress(url);
        string host = new Uri(url).Host;
        Allow(false, "Open " + host + "?", ct);
        ui.Status("Opening " + host);
        ApplicationLauncher.OpenLink(url);
        return "Opened " + url + " in the browser. The page may need a moment to load.";
    }

    public string Search(string q, bool youtube, CancellationToken ct) =>
        Browse((youtube ? "https://www.youtube.com/results?search_query=" : "https://www.google.com/search?q=") + Uri.EscapeDataString(q), ct);

    public string FocusWindow(string title)
    {
        string q = PlainText.Of(title);
        var w = Native.Windows().FirstOrDefault(x => PlainText.Of(x.Value).Contains(q));
        if (q.Length == 0 || w.Key == IntPtr.Zero) throw new NotFoundException("No open window matches “" + title + "”.");
        Native.Focus(w.Key); Begin(w.Key);
        return "Switched to " + w.Value;
    }

    // ---------- seeing ----------
    /// <summary>The active window's controls as text, without a picture.</summary>
    public string Describe()
    {
        IntPtr h = FocusTarget();
        marks = ScreenReader.ReadControls(h, 120);
        return List(h);
    }

    string List(IntPtr h) =>
        "Active window: " + Native.Title(h) + "\nControls (id kind name):\n" +
        string.Join("\n", marks.Select(m => m.Id + " " + m.Kind + " " + m.Name)) +
        "\nOther windows: " + string.Join(" | ", Native.Windows().Where(w => w.Key != h).Take(12).Select(w => w.Value));

    /// <summary>Screenshot plus the names of the controls on it.</summary>
    public string Look(out byte[] jpeg)
    {
        ui.Status("Looking at the screen");
        IntPtr h = FocusTarget(); seen = h;
        var reading = Task.Run(() => ScreenReader.ReadControls(h, 120)); // while the picture is being taken
        using (var bmp = CleanPicture(h)) jpeg = ScreenReader.ToJpeg(bmp, 1120, 62);
        marks = reading.Result;
        return List(h);
    }

    /// <summary>A picture without the assistant's own window in it.</summary>
    Bitmap CleanPicture(IntPtr h)
    {
        ui.HideFromCapture(true);
        try { Thread.Sleep(40); return screen.Capture(h); }
        finally { ui.HideFromCapture(false); }
    }

    public string SaveScreenshot()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), AppInfo.Name);
        Directory.CreateDirectory(dir);
        using var b = CleanPicture(FocusTarget());
        b.Save(Path.Combine(dir, "Screenshot " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss") + ".png"), ImageFormat.Png);
        return "Saved to Pictures › " + AppInfo.Name + ".";
    }

    public string ShowNumbers()
    {
        marks = ScreenReader.ReadControls(FocusTarget(), 99);
        if (marks.Count == 0) throw new AssistantException("This app doesn't share its buttons with Windows.");
        ui.ShowMarks(marks);
        return "Say or type “click” and a number.";
    }

    // ---------- pointing and clicking ----------
    public string Click(string what, bool right, int times, bool risky, CancellationToken ct)
    {
        IntPtr h = FocusTarget();
        var c = Pick(marks, what, () => ScreenReader.ReadControls(h, 400));
        if (c == null) throw new NotFoundException("I can't see “" + what + "” in this window.");
        string label = c.Name.Length > 0 ? c.Name : c.Kind.ToLowerInvariant();
        bool direct = !right && times == 1 && c.Kind is "Button" or "Hyperlink";
        return ClickAt(c.Box.X + c.Box.Width / 2, c.Box.Y + c.Box.Height / 2, label, right, times, risky || Risk.Click(c.Name), ct, h, direct ? c : null);
    }

    /// <summary>Finds the control meant by "12", "Save", "12 Button Save" or "id 12". Ids belong to the latest look; names are read afresh.</summary>
    public static ScreenControl Pick(List<ScreenControl> marks, string what, Func<List<ScreenControl>> fresh)
    {
        what = (what ?? "").Trim();
        if (int.TryParse(what, out int id)) return marks.FirstOrDefault(m => m.Id == id);
        string q = PlainText.Of(what);
        var all = fresh();
        var c = all.FirstOrDefault(m => q.Length > 0 && PlainText.Of(m.Name) == q);
        if (c != null) return c;
        var numbered = System.Text.RegularExpressions.Regex.Match(what, @"^\W*(?:id|control)?\W*(\d{1,3})\b\W*(?:(?:button|hyperlink|edit|menuitem|tabitem|listitem|checkbox|radiobutton|combobox|treeitem|splitbutton|document)\b.*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (numbered.Success) return marks.FirstOrDefault(m => m.Id == int.Parse(numbered.Groups[1].Value));
        return all.Where(m => q.Length > 2 && (" " + PlainText.Of(m.Name) + " ").Contains(" " + q + " ")).MinBy(m => m.Name.Length);
    }

    /// <summary>x and y run from 0 to 1000 across the last screenshot.</summary>
    public string ClickPoint(double x, double y, string label, bool right, int times, bool risky, CancellationToken ct)
    {
        FocusTarget();
        var p = ToPixels(x, y);
        string real = NameAt(p);
        return ClickAt(p.X, p.Y, real.Length > 0 ? real : label, right, times, risky || Risk.Click(real) || Risk.Click(label), ct);
    }

    string NameAt(Point p)
    {
        ui.ClickThrough(true);
        try
        {
            return ScreenReader.Within(() =>
            {
                var e = AutomationElement.FromPoint(new System.Windows.Point(p.X, p.Y));
                if (e == null || e.Current.ControlType == ControlType.Window || e.Current.ControlType == ControlType.Pane || e.Current.ControlType == ControlType.Document) return "";
                // The text inside a button is often its own element, so read the parent too.
                string name = e.Current.Name ?? "";
                var up = TreeWalker.ControlViewWalker.GetParent(e);
                if (up != null && (up.Current.ControlType == ControlType.Button || up.Current.ControlType == ControlType.Hyperlink) && up.Current.Name != name) name += " " + up.Current.Name;
                name = name.Trim();
                return name.Length > 80 ? name[..80] : name;
            }, 1200, "");
        }
        finally { ui.ClickThrough(false); }
    }

    Point ToPixels(double x, double y)
    {
        var s = screen.Screen;
        if (s.IsEmpty) throw new AssistantException("Look at the screen before pointing at it.");
        x = Math.Clamp(x, 0, 999); y = Math.Clamp(y, 0, 999);
        return new Point(s.X + (int)(x / 1000 * s.Width), s.Y + (int)(y / 1000 * s.Height));
    }

    string ClickAt(int x, int y, string label, bool right, int times, bool risky, CancellationToken ct, IntPtr inside = default, ScreenControl direct = null)
    {
        ui.ShowMarks(null);
        Allow(risky, "Click “" + label + "”?", ct);
        FocusTarget();
        ui.Status("Clicking " + label);
        ui.MoveCursor(x, y, label);
        ui.ClickThrough(true);
        try
        {
            if (inside != IntPtr.Zero && !Native.Reaches(inside, x, y)) throw new AssistantException("Another window is covering “" + label + "”.");
            Thread.Sleep(120); // the glowing cursor arrives first
            if (direct == null || !PressDirectly(x, y, direct)) Native.Click(x, y, right, times);
        }
        finally { ui.ClickThrough(false); }
        Thread.Sleep(120);
        return "Clicked " + label + ". Active window: " + ActiveWindow;
    }

    /// <summary>Presses a button through Windows itself, leaving the user's mouse where it is.</summary>
    static bool PressDirectly(int x, int y, ScreenControl c)
    {
        var press = ScreenReader.Within(() =>
        {
            var e = AutomationElement.FromPoint(new System.Windows.Point(x, y));
            for (int i = 0; i < 3 && e != null; i++, e = TreeWalker.ControlViewWalker.GetParent(e))
                if ((e.Current.Name ?? "").Trim().StartsWith(c.Name) && c.Name.Length > 0 && e.TryGetCurrentPattern(InvokePattern.Pattern, out object p)) return (InvokePattern)p;
            return null;
        }, 900, null);
        if (press == null) return false;
        // Some apps only return once a dialog they opened is closed, so do not wait for long.
        var t = Task.Run(press.Invoke);
        try { t.Wait(700); return true; } catch (AggregateException) { return false; }
    }

    public string Drag(double x, double y, double x2, double y2, string label, bool risky, CancellationToken ct)
    {
        Point a = ToPixels(x, y), b = ToPixels(x2, y2);
        Allow(risky, "Drag “" + label + "”?", ct);
        FocusTarget(); ui.Status("Dragging " + label); ui.MoveCursor(a.X, a.Y, label);
        ui.ClickThrough(true);
        try { Native.Drag(a.X, a.Y, b.X, b.Y); } finally { ui.ClickThrough(false); }
        Thread.Sleep(120);
        return "Dragged " + label + ". Active window: " + ActiveWindow;
    }

    /// <summary>Draws a circle, box, arrow or note on the screen without touching anything.</summary>
    public string Draw(string kind, double x, double y, double x2, double y2, string label, string target = null)
    {
        // A listed control has an exact place, which beats a position judged from a picture.
        if (!string.IsNullOrWhiteSpace(target))
        {
            IntPtr h = Front();
            var c = seen == IntPtr.Zero || Together(h, seen) ? Pick(marks, target, () => ScreenReader.ReadControls(h, 400)) : null;
            if (c == null) throw new NotFoundException("I can't see “" + target + "” in this window.");
            var r = c.Box; Point middle = new(r.X + r.Width / 2, r.Y + r.Height / 2);
            ui.Draw(kind switch
            {
                "box" => new ScreenMark(kind, r.X, r.Y, r.Right, r.Bottom, label),
                "arrow" => new ScreenMark(kind, middle.X, middle.Y, middle.X, middle.Y, label), // comes in from the upper left
                _ => new ScreenMark(kind, middle.X, middle.Y, middle.X, middle.Y, label),
            });
            return "Drew it on the user's screen, at " + (c.Name.Length > 0 ? c.Name : c.Kind) + ".";
        }
        Point a = ToPixels(x, y), b = ToPixels(x2, y2);
        ui.Draw(new ScreenMark(kind, a.X, a.Y, b.X, b.Y, label));
        return "Drew it on the user's screen.";
    }

    // ---------- keyboard ----------
    public string Type(string text, bool enter, bool risky, CancellationToken ct)
    {
        IntPtr h = FocusTarget();
        var f = FocusedControl();
        if (f.Password) throw new AssistantException("That's a password box. Please type it yourself.");
        string proc = Native.ProcessName(h);
        bool presses = enter || text.Contains('\n');
        string shown = text.Length > 160 ? text[..160] + "…" : text;
        Allow(risky || Risk.Terminal(proc) || (presses && Risk.Enter(proc, f.Name)),
            "Type this in " + Short(Native.Title(h)) + (presses ? " and press Enter" : "") + "?\n“" + shown + "”", ct);
        FocusTarget();
        ui.Status("Typing");
        Native.TypeText(text, ct);
        if (enter) { Thread.Sleep(60); Native.Tap(0x0D); Thread.Sleep(120); }
        return "Typed" + (enter ? " and pressed Enter" : "") + ". Active window: " + ActiveWindow;
    }

    public string Press(string combo, bool risky, CancellationToken ct)
    {
        string k = KeyNames.Normalize(combo) ?? throw new AssistantException("I don't know the key “" + combo + "”.");
        IntPtr h = FocusTarget();
        var parts = k.Split('+');
        var f = parts.Contains("enter") || parts.Contains("space") ? FocusedControl() : new Focused();
        Allow(risky || Risk.Keys(k, Native.ProcessName(h), f.Name) || (f.Button && Risk.Click(f.Name)),
            (k == "alt+f4" ? "Close " : "Press " + k + " in ") + Short(Native.Title(h)) + "?", ct);
        FocusTarget();
        ui.Status("Pressing " + k);
        bool esc = parts.Contains("esc");
        if (esc) ui.EscapeIsOurs(false);
        try { Native.Press(k); Thread.Sleep(80); }
        finally { if (esc) ui.EscapeIsOurs(true); }
        return "Pressed " + k + ". Active window: " + ActiveWindow;
    }

    public string Scroll(string direction, int notches, CancellationToken ct)
    {
        IntPtr h = FocusTarget();
        GiveWay(ct);
        ui.Status("Scrolling " + direction);
        var b = ScreenReader.Within(() => AutomationElement.FromHandle(h).Current.BoundingRectangle, 800, System.Windows.Rect.Empty);
        ui.ClickThrough(true);
        try
        {
            if (!b.IsEmpty) Native.MoveTo((int)(b.X + b.Width / 2), (int)(b.Y + b.Height / 2));
            notches = Math.Clamp(notches, 1, 30);
            for (int i = 0; i < notches; i++) { Native.Scroll(direction == "up" ? 1 : -1); Thread.Sleep(14); }
        }
        finally { ui.ClickThrough(false); }
        return "Scrolled " + direction;
    }

    // ---------- sound and windows ----------
    public string Media(string action)
    {
        switch (action)
        {
            case "play_pause": Native.Tap(0xB3); return "Done.";
            case "next": Native.Tap(0xB0); return "Next track.";
            case "previous": Native.Tap(0xB1); return "Previous track.";
            case "mute": Native.Tap(0xAD); return "Sound switched.";
            case "volume_up": for (int i = 0; i < 5; i++) Native.Tap(0xAF); return "Louder.";
            case "volume_down": for (int i = 0; i < 5; i++) Native.Tap(0xAE); return "Quieter.";
        }
        throw new AssistantException("I don't know that sound control.");
    }

    public string Volume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        try
        {
            using var all = new MMDeviceEnumerator();
            using var speakers = all.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            speakers.AudioEndpointVolume.MasterVolumeLevelScalar = percent / 100f;
        }
        catch (System.Runtime.InteropServices.COMException) { throw new AssistantException("I can't find any speakers."); }
        return "Volume " + percent + "%.";
    }

    public string Window(string action)
    {
        Native.ShowWindow(FocusTarget(), action == "minimize" ? 6 : 3);
        return "Done.";
    }

    /// <summary>Runs one built-in command and returns the line to show.</summary>
    public string Run(LocalCommand c, CancellationToken ct)
    {
        switch (c.Kind)
        {
            case "open": Open(c.Arg, ct); return Lines.Opened(apps.Find(c.Arg).Name);
            case "url": Browse(c.Arg, ct); return Lines.Opened(c.Arg);
            case "search": Search(c.Arg, false, ct); return Lines.Searching(c.Arg);
            case "youtube": Search(c.Arg, true, ct); return Lines.Searching(c.Arg);
            case "scroll": Scroll(c.Arg, 6, ct); return Lines.Done();
            case "media": Media(c.Arg); return Lines.Done();
            case "volume": Volume(int.Parse(c.Arg)); return Lines.Done();
            case "numbers": if (c.Arg == "show") return ShowNumbers(); ui.ShowMarks(null); return Lines.Done();
            case "screenshot": return SaveScreenshot();
            case "press": Press(c.Arg, false, ct); return Lines.Done();
            case "window": Window(c.Arg); return Lines.Done();
            case "type": Type(c.Arg, false, false, ct); return Lines.Done();
            case "click": Click(c.Arg, false, 1, false, ct); return Lines.Done();
            case "time": return Lines.Time();
            case "rest": ui.ShowMarks(null); return Lines.Rest();
        }
        throw new AssistantException("I don't know how to do that.");
    }
}
