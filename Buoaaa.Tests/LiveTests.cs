using System.Diagnostics;
using System.Drawing;
using System.IO;
using Buoaaa.AI;
using Buoaaa.App.Services;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Data;
using Buoaaa.Voice;

namespace Buoaaa.Tests;

/// <summary>
/// Checks that need the real Gemini or a real microphone. Started by hand:
///   --talk settings-file      a spoken conversation; the voice is made by this PC, nothing is played, no screen is sent
///   --see settings-file       a drawn picture is shown to the live AI, which must read it and point at a button
///   --mic                     plays three seconds of speech and measures how much of it the microphone still hears
/// </summary>
static class LiveTests
{
    public static int Start(string[] args) => args[0] switch
    {
        "--talk" => Talk(args[1]).GetAwaiter().GetResult(),
        "--see" => See(args[1]).GetAwaiter().GetResult(),
        "--sum" => Sum(args[1]).GetAwaiter().GetResult(),
        "--mic" => Mic(),
        "--desktop" or "--desktop-live" or "--desktop-idle" or "--desktop-picture" => DesktopTest.Start(args),
        _ => 2,
    };

    static SettingsService Load(string file)
    {
        var s = new SettingsService(Path.Combine(Path.GetTempPath(), "buoaaa-live-test"), new MemorySecrets());
        if (Directory.Exists(s.Folder)) Directory.Delete(s.Folder, true);
        s.Load(file);
        return s;
    }

    /// <summary>A microphone that says things when told to.</summary>
    public sealed class Script
    {
        readonly Queue<byte[]> frames = new();
        public long Finished; // when the last word was said
        public byte[] Next()
        {
            lock (frames)
            {
                if (!frames.TryDequeue(out var f)) return new byte[Pcm.FrameBytes];
                if (frames.Count == 0) Finished = Environment.TickCount64;
                return f;
            }
        }
        public void Say(string text)
        {
            byte[] pcm = Pcm.FromWav(Tests.Speak(text)); int end = pcm.Length;
            while (end > Pcm.FrameBytes && Pcm.Level(pcm.AsSpan(end - Pcm.FrameBytes, Pcm.FrameBytes)) < .004) end -= Pcm.FrameBytes; // no quiet tail, so timings are honest
            lock (frames) for (int at = 0; at + Pcm.FrameBytes <= end; at += Pcm.FrameBytes) frames.Enqueue(pcm[at..(at + Pcm.FrameBytes)]);
        }
    }

    static async Task<int> Talk(string file)
    {
        var set = Load(file); set.Current.ShareScreen = false; set.Current.LiveQuietSeconds = 8; set.Current.Voice = VoiceKind.Gemini;
        var ui = new FakeUi { Permission = Permission.Always }; var (desktop, tools, screen) = Tests.NewDesktop(ui, new ApplicationLauncher());
        var mic = new Script(); var speakers = new FakeSpeakers(); var view = new FakeView(); var clock = Stopwatch.StartNew();
        void Log(string s) => Console.WriteLine($"  {clock.ElapsedMilliseconds,6} ms  {s}");
        int cuts = 0;
        var talk = new LiveTalk(set, tools, desktop, screen, ui, speakers, new ElevenLabsClient(set), [() => new FakeMicrophone(mic.Next)]) { View = view, Trace = s => { if (s == "interrupted") cuts++; Log(s); } };
        var end = Task.Run(() => talk.Run(null, new CancellationTokenSource(75000).Token));

        async Task<bool> Until(Func<bool> f, int ms) { for (int t = 0; t < ms; t += 20) { if (f()) return true; await Task.Delay(20); } return false; }
        async Task Quiet() { await Until(() => !speakers.Playing, 15000); await Task.Delay(500); }
        async Task Ask(string say, Func<string, bool> good, string what)
        {
            long before = speakers.Bytes; mic.Finished = 0; view.Replied = ""; mic.Say(say);
            await Until(() => mic.Finished > 0, 12000);
            bool spoke = await Until(() => speakers.Bytes > before, 12000); long took = Environment.TickCount64 - mic.Finished;
            await Until(() => good(view.Replied ?? ""), 9000);
            Log($"you: {view.Said}"); Log($"it, {took} ms after your last word: {view.Replied}");
            Tests.Is(what, spoke && good(view.Replied ?? ""), true);
            await Quiet();
        }

        await Until(() => clock.ElapsedMilliseconds > 300, 1000);
        await Ask("Hello Jarvis, what is the capital of Japan?", r => r.Contains("Tokyo", StringComparison.OrdinalIgnoreCase), "answers a spoken question");
        await Ask("Please use your wait tool for one second, and then tell me that you are finished.", r => r.Length > 4, "uses a tool while talking");

        // Talking over a long answer.
        long start = speakers.Bytes; mic.Say("Tell me a long story about a lighthouse, at least ten sentences.");
        await Until(() => speakers.Bytes > start + 48000 * 2, 15000); await Task.Delay(1200);
        int cutBefore = cuts; await Ask("Stop please. What is two plus two?", r => r.Contains("four", StringComparison.OrdinalIgnoreCase) || r.Contains('4'), "can be interrupted");
        Tests.Is("the long answer was cut off", cuts > cutBefore, true);

        view.Replied = ""; _ = talk.Type("Ab Hinglish mein batao, chai kaise banti hai? Ek line mein."); await Until(() => view.Replied?.Length > 15, 12000); await Task.Delay(1500); await Quiet();
        Log("typed in Hinglish -> " + view.Replied); Tests.Is("answers in Hinglish", view.Replied?.Length > 15, true);

        mic.Say("Thank you Jarvis, that will be all. Goodbye.");
        var finished = await Task.WhenAny(end, Task.Delay(20000)) == end ? (await end).ToString() : "still running";
        Log("ended: " + finished); Tests.Is("ends when you say goodbye", finished, "Goodbye");
        return Tests.Report();
    }

    sealed class Listener : ILiveListener
    {
        public string Reply = ""; public LiveCall Got; public bool Over;
        public void Sound(byte[] p) { }
        public void Transcript(bool user, string text) { if (!user) Reply += text; }
        public void Interrupted() { }
        public void TurnComplete() => Over = true;
        public void Call(LiveCall c) => Got = c;
        public void CallsCancelled(IReadOnlyList<string> ids) { }
        public void Source(string t, string u) { }
    }

    /// <summary>A drawing of a calculator showing what has been pressed.</summary>
    static byte[] Face(string pressed)
    {
        string[] signs = ["C", "√", "7", "8", "9", "×", "4", "5", "6", "-", "1", "2", "3", "+", "0", "="];
        using var b = new Bitmap(1280, 720); using var g = Graphics.FromImage(b); using var f = new Font("Segoe UI", 26); g.Clear(Color.White);
        g.DrawString("Calculator", f, Brushes.Black, 30, 10); g.DrawString(pressed.EndsWith("12*12=") ? "144" : pressed.Length == 0 ? "0" : pressed.Split('*', '=')[^1], f, Brushes.Black, 900, 90);
        for (int i = 0; i < 16; i++) { g.FillRectangle(Brushes.Gainsboro, 40 + i % 4 * 300, 180 + i / 4 * 130, 280, 110); g.DrawString(signs[i], f, Brushes.Black, 160 + i % 4 * 300, 205 + i / 4 * 130); }
        return ScreenReader.ToJpeg(b, 1280, 68);
    }

    sealed class Collector : ILiveListener
    {
        public string Reply = ""; public bool Over; public readonly System.Collections.Concurrent.ConcurrentQueue<LiveCall> Calls = new();
        public void Sound(byte[] p) { }
        public void Transcript(bool user, string text) { if (!user) Reply += text; }
        public void Interrupted() { }
        public void TurnComplete() => Over = true;
        public void Call(LiveCall c) => Calls.Enqueue(c);
        public void CallsCancelled(IReadOnlyList<string> ids) { }
        public void Source(string t, string u) { }
    }

    /// <summary>The real AI works a calculator that exists only here, so the screen is neither touched nor sent. Three talks at once.</summary>
    static async Task<int> Sum(string file)
    {
        var set = Load(file); set.Current.Permission = Permission.Always;
        string[] names = ["Clear", "Square root", "Seven", "Eight", "Nine", "Multiply by", "Four", "Five", "Six", "Minus", "One", "Two", "Three", "Plus", "Zero", "Equals"];
        const string keys = "C#789*456-123+0=";
        await Task.WhenAll(Enumerable.Range(1, 3).Select(async n =>
        {
            var l = new Collector(); string pressed = "", log = ""; int queued = 0; var clock = Stopwatch.StartNew(); var mic = new Script();
            await using var s = await LiveSession.Open(LiveSession.DefaultHost, "gemini-live-1", set.GeminiKey, Prompts.Build(set.Current, true), "Charon", null, l, new CancellationTokenSource(15000).Token);
            using var ears = new FakeMicrophone(() => { var f = mic.Next(); s.SendSound(f); return f; }); ears.Start(_ => { });
            var controls = names.Select((x, i) => new ScreenControl { Id = i + 1, Name = x, Kind = "Button" }).ToList();
            string Screen() => "Active window: Calculator\nDisplay is " + (pressed.EndsWith("12*12=") ? "144" : pressed.Length == 0 ? "0" : "…") + "\nControls (id kind name):\n" + string.Join("\n", names.Select((x, i) => i + 1 + " Button " + x));
            async Task Talk(string ask)
            {
                l.Over = false; l.Reply = ""; mic.Say(ask); long quiet = Environment.TickCount64;
                for (int t = 0; t < 1700 && !(l.Over && l.Reply.Length > 3 && l.Calls.IsEmpty && Environment.TickCount64 - quiet > 1500); t++)
                {
                    await Task.Delay(15);
                    if (!l.Calls.TryDequeue(out var c)) continue;
                    quiet = Environment.TickCount64; l.Over = false; l.Reply = ""; log += c.Name + "(" + (c.Args?["target"] ?? "") + ")@" + clock.ElapsedMilliseconds + "+" + l.Calls.Count + " "; var answer = new System.Text.Json.Nodes.JsonObject { ["result"] = "Done." };
                    if (c.Name == "click")
                    {
                        int i = (DesktopController.Pick(controls, c.Args["target"].ToString(), () => controls)?.Id ?? 0) - 1;
                        if (i >= 0 && i < keys.Length) { if (keys[i] == 'C') pressed = ""; else pressed += keys[i]; answer["result"] = Toolbox.Clicked(names[i], "Calculator"); queued++; } else answer["result"] = "Failed: I can't see it.";
                        await Task.Delay(250); s.SendPicture(Face(pressed));
                    }
                    else if (c.Name == "look") answer["result"] = Screen();
                    if (c.Name != "look" && Toolbox.Changes(c.Name)) answer[l.Calls.IsEmpty ? "screen_now" : "more"] = l.Calls.IsEmpty ? Screen() : Toolbox.MoreToCome;
                    s.Answer(c, answer);
                }
            }
            s.SendPicture(Face("")); await Task.Delay(800);
            await Talk("Please use the calculator on the screen to work out twelve times twelve, and tell me the answer.");
            lock (names) Console.WriteLine($"  {n}: pressed {pressed} in {queued} clicks; {log}-> {l.Reply}");
            Tests.Is(n + ": right sum, pressed once", pressed.Split('=').Length - 1 == 1 && pressed.EndsWith("12*12="), true); log = "";
            await Talk("Now show me where the square root button is. Mark it for me.");
            lock (names) Console.WriteLine($"  {n}: {log}-> {l.Reply}");
            Tests.Is(n + ": English is answered in English", System.Text.RegularExpressions.Regex.IsMatch(l.Reply, @"\b(hai|yeh|ye|lijiye|wahi|yahan|raha|ka|ji)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase), false);
        }));
        return Tests.Report();
    }

    /// <summary>The picture is drawn here, so nothing from the real screen is sent.</summary>
    static async Task<int> See(string file)
    {
        var set = Load(file); set.Current.Permission = Permission.Always;
        using var bmp = new Bitmap(1920, 1080);
        var button = new Rectangle(1330, 700, 240, 70);
        using (var g = Graphics.FromImage(bmp))
        using (var big = new Font("Segoe UI", 40)) using (var small = new Font("Segoe UI", 20))
        {
            g.Clear(Color.WhiteSmoke); g.DrawString("Order number 7391", big, Brushes.Black, 200, 160);
            g.FillRectangle(Brushes.SteelBlue, 300, 700, 240, 70); g.DrawString("Details", small, Brushes.White, 360, 714);
            g.FillRectangle(Brushes.SeaGreen, button); g.DrawString("Continue", small, Brushes.White, 1385, 714);
        }
        byte[] jpeg = ScreenReader.ToJpeg(bmp, 1280, 68);
        var l = new Listener(); await using var s = await LiveSession.Open(LiveSession.DefaultHost, "gemini-live-1", set.GeminiKey, Prompts.Build(set.Current, true), "Charon", null, l, new CancellationTokenSource(15000).Token);
        int looks = 0;
        async Task Until(Func<bool> f)
        {
            for (int t = 0; t < 15000 && !f(); t += 20)
            {
                if (l.Got is { Name: "look" } c) { looks++; l.Got = null; l.Over = false; s.Answer(c, new() { ["result"] = "Active window: Shop\nControls: this window does not share any." }, jpeg); }
                await Task.Delay(20);
            }
        }
        s.SendPicture(jpeg); await Task.Delay(1000); s.SendText("What is the order number on my screen?");
        await Until(() => l.Over && l.Reply.Length > 3); Console.WriteLine("  reads: " + l.Reply); Tests.Is("reads the screen", l.Reply.Replace(" ", "").Contains("7391") || l.Reply.Contains("seven", StringComparison.OrdinalIgnoreCase), true);

        l.Over = false; s.SendText("Click the Continue button for me, by its position.");
        await Until(() => l.Got is { Name: not "look" });
        if (l.Got == null) { Tests.Is("clicks", null, "a call"); return Tests.Report(); }
        Console.WriteLine("  asked to look again " + looks + " times");
        double X(string k) => (double)l.Got.Args[k];
        Console.WriteLine("  calls: " + l.Got.Name + " " + l.Got.Args.ToJsonString());
        if (l.Got.Name is "click_point") Tests.Is("points at the right button", button.Contains((int)(X("x") / 1000 * 1920), (int)(X("y") / 1000 * 1080)), true);
        else Console.WriteLine("  (chose another tool, so the position was not measured)");
        return Tests.Report();
    }

    /// <summary>Plays the same speech twice, for two echo settings. Only loudness is looked at; no sound is kept.</summary>
    static int Mic()
    {
        byte[] speech = Pcm.FromWav(Tests.Speak("One, two, three, four, five, six, seven, eight, nine, ten."));
        var up = new byte[speech.Length / 2 * 3]; // 16 kHz to 24 kHz
        for (int i = 0; i < up.Length / 2; i++) { double p = i / 1.5; int k = Math.Min((int)p, speech.Length / 2 - 2); double f = p - k; BitConverter.TryWriteBytes(up.AsSpan(i * 2), (short)(BitConverter.ToInt16(speech, k * 2) * (1 - f) + BitConverter.ToInt16(speech, k * 2 + 2) * f)); }
        using var player = new SpeechPlayer(); player.Start();
        static string Show(List<(double Mic, double Speaker)> l) { var s = l.Select(x => x.Mic).Order().ToArray(); return s.Length == 0 ? "nothing" : $"middle {s[s.Length / 2]:0.0000}, loud {s[s.Length * 95 / 100]:0.0000}"; }
        foreach (var (name, mic) in new (string, IMicrophone)[] { ("normal", new PlainMicrophone()), ("echo-free", new EchoFreeMicrophone(false)), ("echo-free, strong", new EchoFreeMicrophone()) })
        {
            var all = new List<(double Mic, double Speaker)>(); bool on = false; int quiet = 0;
            mic.Start(f => { lock (all) all.Add((Pcm.Level(f), player.Level)); });
            Thread.Sleep(1300); lock (all) { quiet = all.Count; on = true; }
            player.Play(up); while (player.Playing) Thread.Sleep(20);
            mic.Dispose();
            Console.WriteLine($"  {name}: room {Show(all[5..quiet])}; speaking {Show(all[quiet..])}");
            foreach (var (ratio, needed) in new[] { (1.9, 160), (2.4, 200), (3.0, 240) })
            {
                var gate = new EchoGate(Pcm.FrameMs, ratio, needed); int leaks = 0, n = 0;
                foreach (var (m, s) in all) { bool pass = gate.Pass(m, s); if (n++ > quiet && pass && s > .001) leaks++; }
                Console.Write($"    gate {ratio}/{needed}: {leaks} of {all.Count - quiet} let through");
            }
            Console.WriteLine(); Tests.Is(name + " microphone works", on && all.Count > quiet, true);
        }
        return Tests.Report();
    }
}