using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Buoaaa.App.Controls;
using Buoaaa.App.Services;
using Buoaaa.App.ViewModels;
using Buoaaa.App.Views;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Data;
using Buoaaa.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Buoaaa.Tests;

/// <summary>
/// Runs the real app against Calculator for half a minute. Pictures show only Buoaaa's own windows.
///   --desktop picture-folder                  without the AI
///   --desktop-live picture-folder settings    a spoken request to the real live AI; Calculator fills the screen, so little else is seen
/// </summary>
static class DesktopTest
{
    static string dir;
    static void Is(string a, object b, object c) => Tests.Is(a, b, c);

    static void Picture(FrameworkElement e, string file, Brush behind = null)
    {
        e.UpdateLayout();
        int w = (int)(e.ActualWidth * 1.5), h = (int)(e.ActualHeight * 1.5);
        var v = new DrawingVisual(); using (var d = v.RenderOpen()) { if (behind != null) d.DrawRectangle(behind, null, new Rect(0, 0, w, h)); d.DrawRectangle(new VisualBrush(e) { Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, e.ActualWidth, e.ActualHeight) }, null, new Rect(0, 0, w, h)); }
        var b = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32); b.Render(v);
        var p = new PngBitmapEncoder(); p.Frames.Add(BitmapFrame.Create(b));
        using var f = File.Create(Path.Combine(dir, file)); p.Save(f);
    }

    public static int Start(string[] args)
    {
        dir = args[1]; Directory.CreateDirectory(dir); bool live = args[0] == "--desktop-live";
        new Thread(() => { Thread.Sleep(80000); Console.WriteLine("TIMED OUT"); Environment.Exit(2); }) { IsBackground = true }.Start();
        var set = new SettingsService(Path.Combine(Path.GetTempPath(), "buoaaa-desktop-test"), new MemorySecrets());
        if (Directory.Exists(set.Folder)) Directory.Delete(set.Folder, true);
        set.Load(live ? args[2] : null);
        set.Current.SpeakReplies = false; set.Current.AlwaysListen = false; set.Current.X = set.Current.Y = null;

        var app = new App.App();
        var services = new ServiceCollection(); App.Program.AddServices(services, set);
        var mic = new LiveTests.Script(); var speakers = new FakeSpeakers();
        if (live) { services.AddSingleton<ISpeechOutput>(speakers); services.AddSingleton<Func<IMicrophone>[]>([() => new FakeMicrophone(mic.Next)]); }
        App.App.Services = services.BuildServiceProvider();
        var bar = App.App.Services.GetRequiredService<BarWindow>(); bar.Show();
        app.Dispatcher.BeginInvoke(async () =>
        {
            try { if (args[0] == "--desktop-picture") await Readme(bar); else if (args[0] == "--desktop-idle") await Idle(bar, set); else if (live) await Live(bar, set, mic, speakers); else await Offline(bar, set); } catch (Exception e) { Is("finished", e.ToString(), "without an error"); }
            app.Shutdown();
        }, DispatcherPriority.ApplicationIdle);
        app.Run();
        return Tests.Report();
    }

    static T Get<T>() => App.App.Services.GetRequiredService<T>();
    static async Task<bool> Until(Func<bool> f, int ms) { for (int t = 0; t < ms; t += 20) { if (f()) return true; await Task.Delay(20); } return f(); }

    static async Task<IntPtr> OpenCalculator(Assistant assistant)
    {
        var apps = Get<ApplicationLauncher>(); await Until(() => apps.Find("calculator") != null, 15000);
        await assistant.Ask("open calculator"); await Task.Delay(800);
        return Native.Windows().FirstOrDefault(w => w.Value == "Calculator").Key;
    }
    static Task<string> Display(IntPtr calc) => Task.Run(() => AutomationElement.FromHandle(calc).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "CalculatorResults"))?.Current.Name ?? "?");
    static Task Close(IntPtr calc) => Task.Run(() => { if (calc != IntPtr.Zero && Native.IsWindow(calc)) ((WindowPattern)AutomationElement.FromHandle(calc).GetCurrentPattern(WindowPattern.Pattern)).Close(); });

    /// <summary>How busy the processor is while nothing happens, and which threads are to blame.</summary>
    static async Task Load(string when)
    {
        var p = Process.GetCurrentProcess(); Dictionary<int, double> Threads() { p.Refresh(); var d = new Dictionary<int, double>(); foreach (ProcessThread x in p.Threads) try { d[x.Id] = x.TotalProcessorTime.TotalMilliseconds; } catch (Exception) { } return d; }
        var a = Threads(); await Task.Delay(3000); var b = Threads();
        var top = b.Select(x => (x.Key, Used: x.Value - a.GetValueOrDefault(x.Key))).OrderByDescending(x => x.Used).Take(4);
        Console.WriteLine("  " + when + ": " + (int)(b.Sum(x => x.Value - a.GetValueOrDefault(x.Key)) / 30) + "% of one core, busiest threads " + string.Join(" ", top.Select(x => (int)(x.Used / 30) + "%")) + ", memory " + p.PrivateMemorySize64 / 1048576 + " MB");
    }

    static async Task Idle(BarWindow bar, SettingsService set)
    {
        var assistant = Get<Assistant>(); var apps = Get<ApplicationLauncher>(); await Until(() => apps.Find("calculator") != null, 15000); await Task.Delay(4000);
        await Load("icon only"); set.Current.AlwaysListen = true; assistant.SettingsChanged(); await Task.Delay(1500); await Load("waiting for its name");
        bar.Hide(); await Load("waiting, icon hidden"); set.Current.AlwaysListen = false; assistant.SettingsChanged();
    }

    /// <summary>The picture in the README. Clicks nothing.</summary>
    static async Task Readme(BarWindow bar)
    {
        var vm = Get<BarViewModel>(); bar.Expand(false); await Task.Delay(400);
        vm.InLive = true; vm.Mood = Mood.Listening; vm.Level = .8; vm.Hint = Lines.Listening; vm.ShowCard("Certainly, sir. Calculator is open, and twelve times twelve is one hundred and forty-four.");
        await Task.Delay(600); Picture((FrameworkElement)bar.Content, "live.png", Brushes.SlateGray); vm.InLive = false;
    }

    static async Task Offline(BarWindow bar, SettingsService set)
    {
        var vm = Get<BarViewModel>(); var assistant = Get<Assistant>(); var ui = Get<DesktopUi>(); var t = Stopwatch.StartNew();
        Console.WriteLine("  ready " + (int)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds + " ms after launch, shortcut: " + assistant.HotkeyText);
        async Task Ask(string s) { t.Restart(); await assistant.Ask(s); Console.WriteLine("  " + s + " -> " + vm.Card.Replace("\n", " / ") + "  (" + t.ElapsedMilliseconds + " ms)"); }

        bar.Expand(false); await Task.Delay(400);
        await Ask("what time is it"); Is("tells the time", vm.Card.StartsWith("It is "), true);
        IntPtr calc = await OpenCalculator(assistant); Is("opens Calculator", calc != IntPtr.Zero, true);
        try
        {
            foreach (var s in new[] { "click Seven", "click Plus", "click Five", "click Equals" }) await Ask(s);
            Is("presses the right buttons", await Display(calc), "Display is 12");
            await Ask("show numbers");
            var overlay = Application.Current.Windows.OfType<Overlay>().First(); Is("shows numbers", ((Canvas)overlay.Content).Children.Count > 15, true);

            // Closing must wait for an answer; say no.
            var closing = assistant.Ask("close window"); await Until(() => ui.Asking || closing.IsCompleted, 5000); await Task.Delay(150);
            Is("asks before closing", ui.Asking, true); Picture((FrameworkElement)bar.Content, "confirm.png", Brushes.SlateGray);
            if (ui.Asking) vm.Actions[0].Command.Execute(null);
            await closing; Is("no means no", Native.IsWindow(calc), true); Console.WriteLine("  after no: " + vm.Card);
            await Ask("who invented tea"); Is("offers a key when it needs the AI", vm.Actions.Count == 1 && vm.Actions[0].Text == "Add free key", true);

            // Drawings and the glowing pointer.
            var screen = Get<ScreenReader>(); using (screen.Capture(calc)) { }
            var desktop = Get<DesktopController>();
            await Task.Run(() => { desktop.Draw("circle", 200, 300, 200, 300, "Circle"); desktop.Draw("box", 400, 250, 560, 420, "Box"); desktop.Draw("arrow", 640, 250, 760, 420, "Arrow"); desktop.Draw("note", 300, 600, 300, 600, "A short note for you"); });
            ui.MoveCursor(900, 500, "x"); await Task.Delay(700);
            Is("draws four marks", ((Canvas)overlay.Content).Children.Count, 7); Picture((FrameworkElement)overlay.Content, "drawings.png", Brushes.DimGray);
            var cursor = Application.Current.Windows.OfType<CursorWindow>().First(); Is("shows its own pointer", cursor.IsVisible, true); Picture(cursor, "pointer.png", Brushes.DimGray);
            ui.ClearMarks();
        }
        finally { await Close(calc); }

        // Microphone: one second, only the loudness is looked at, nothing is kept.
        int frames = 0; string mic = "ok"; var stop = new CancellationTokenSource(2500); t.Restart(); long first = 0;
        try { await Task.Run(() => new Recorder().Record(_ => { if (frames++ == 0) first = t.ElapsedMilliseconds; }, stop.Token)); } catch (OperationCanceledException) { } catch (AssistantException e) { mic = e.Message; }
        Console.WriteLine("  microphone: first sound after " + first + " ms, " + frames + " frames"); Is("microphone", mic + (frames > 15), "okTrue");

        vm.CardVisible = false; vm.InLive = true; vm.Mood = Mood.Listening; vm.Level = .8; vm.Hint = Lines.Listening; vm.ShowCard("Certainly, sir. Calculator is open, and twelve times twelve is one hundred and forty-four.");
        await Task.Delay(500); Picture((FrameworkElement)bar.Content, "live.png", Brushes.SlateGray); vm.InLive = false; vm.Mood = Mood.Idle; vm.CardVisible = false;

        // The whole hands-free round: hear the name, answer, listen for a request, go back to waiting.
        var ears = Get<WakeWordService>(); set.Current.AlwaysListen = true; ears.TestMicrophone = new MemoryStream(Tests.Speak("Hello Jarvis")); assistant.SettingsChanged(); t.Restart();
        Is("hears its name and listens", await Until(() => assistant.Recording, 6000), true); Console.WriteLine("  after " + t.ElapsedMilliseconds + " ms, said: " + vm.Card);
        ears.TestMicrophone = null; assistant.Dismiss(); await Task.Delay(600); Is("Esc stops listening", assistant.Recording, false);

        var window = Get<SettingsWindow>(); window.Show(); await Task.Delay(900);
        Picture(window, "settings.png", (Brush)Application.Current.Resources["Ink"]); window.Close();
        await Task.Delay(700);
        await Load("waiting for its name"); await Load("3 s later");
        set.Current.AlwaysListen = false; assistant.SettingsChanged();
    }

    static async Task Live(BarWindow bar, SettingsService set, LiveTests.Script mic, FakeSpeakers speakers)
    {
        var vm = Get<BarViewModel>(); var assistant = Get<Assistant>(); var talk = Get<LiveTalk>(); var clock = Stopwatch.StartNew();
        void Log(string s) => Console.WriteLine($"  {clock.ElapsedMilliseconds,6} ms  {s}");
        set.Current.Permission = Permission.Always; set.Current.ShareScreen = true; set.Current.Live = true; set.Current.Voice = VoiceKind.Gemini; set.Current.LiveQuietSeconds = 6;
        IntPtr calc = await OpenCalculator(assistant); Native.ShowWindow(calc, 3); await Task.Delay(700);
        try
        {
            talk.Trace = Log; await Until(() => !assistant.Busy, 5000);
            if (Native.GetForegroundWindow() != calc) { Is("Calculator is in front", false, true); return; }
            // Someone may be using this PC: the moment another window comes to the front, everything stops and no more pictures are sent.
            var watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            watch.Tick += (_, _) => { var now = Native.GetForegroundWindow(); if (now == calc || now == IntPtr.Zero || Native.IsOurs(now)) return; watch.Stop(); set.Current.ShareScreen = false; assistant.Stop(); Is("stayed in Calculator", "another window came to the front, so the test stopped", "stayed"); };
            watch.Start();
            assistant.Summon(); Is("a live talk starts", await Until(() => vm.InLive, 3000), true);
            mic.Say("Please use the calculator on the screen to work out twelve times twelve, and tell me the answer.");
            await Until(() => mic.Finished > 0, 12000); Log("last word said");
            string shown = ""; for (int i = 0; i < 120 && !shown.Contains("144"); i++) { await Task.Delay(200); shown = await Display(calc); }
            Log("Calculator says: " + shown); Is("the AI works the Calculator", shown.Contains("144"), true);
            await Until(() => vm.Card.Contains("144") || vm.Card.Contains("forty", StringComparison.OrdinalIgnoreCase), 9000); Log("it says: " + vm.Card); await Until(() => !speakers.Playing, 9000);
            Picture((FrameworkElement)bar.Content, "live-real.png", Brushes.SlateGray);

            mic.Finished = 0; int before = 0; var overlay = Application.Current.Windows.OfType<Overlay>().First();
            mic.Say("Now show me where the square root button is. Mark it for me."); await Until(() => mic.Finished > 0, 9000);
            bool drew = await Until(() => ((Canvas)overlay.Content).Children.Count > before, 12000); Is("the AI draws on the screen", drew, true);
            if (drew) { await Task.Delay(1500); Picture((FrameworkElement)overlay.Content, "live-drawing.png", Brushes.DimGray); }
            await Until(() => !speakers.Playing, 6000); Log("it says: " + vm.Card);
            Is("then it goes quiet by itself", await Until(() => !vm.InLive && !assistant.Busy, 20000), true); Log("ended");
        }
        finally { assistant.Stop(); await Close(calc); }
    }
}
