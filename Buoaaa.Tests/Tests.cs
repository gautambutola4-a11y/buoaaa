using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using Buoaaa.AI;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Data;
using Buoaaa.Voice;

namespace Buoaaa.Tests;

sealed class FakeUi : IDesktopUi
{
    public bool Answer; public List<string> Asked = []; public List<ScreenMark> Drawn = [];
    public IntPtr Target => Native.GetForegroundWindow();
    public Permission Permission { get; set; }
    public void Status(string t) { }
    public bool Confirm(string q, CancellationToken ct) { Asked.Add(q); return Answer; }
    public void ShowMarks(List<ScreenControl> c) { }
    public void Draw(ScreenMark m) => Drawn.Add(m);
    public void MoveCursor(int x, int y, string l) { }
    public void ClickThrough(bool on) { }
    public void HideFromCapture(bool on) { }
    public void EscapeIsOurs(bool on) { }
}

/// <summary>
/// Offline checks. The AI and ElevenLabs are pretend servers on this PC. Nothing is clicked, typed or played aloud.
/// Run without arguments for all of them, or name groups: core data speech wake chat live.
/// </summary>
static partial class Tests
{
    static int failed, passed;

    public static void Is(string what, object got, object want)
    {
        lock (typeof(Tests))
        {
            if (Equals(got, want)) { passed++; return; }
            failed++; Console.WriteLine("FAIL " + what + ": got <" + got + ">, wanted <" + want + ">");
        }
    }

    public static SettingsService NewSettings(string key = "test-value")
    {
        var s = new SettingsService(Path.Combine(Path.GetTempPath(), "buoaaa-test-" + Environment.ProcessId), new MemorySecrets());
        s.Secrets.Set(SecretNames.Gemini, key);
        return s;
    }

    public static (DesktopController, Toolbox, ScreenReader) NewDesktop(IDesktopUi ui, ApplicationLauncher apps)
    {
        var screen = new ScreenReader(); var d = new DesktopController(ui, apps, screen);
        return (d, new Toolbox(d), screen);
    }

    /// <summary>A computer voice saying the text, as a 16 kHz WAV file.</summary>
    public static byte[] Speak(string text)
    {
        var ms = new MemoryStream();
        using (var s = new SpeechSynthesizer()) { s.SetOutputToAudioStream(ms, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono)); s.Speak(text); }
        return Pcm.ToWav(ms.ToArray());
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].StartsWith("--")) return LiveTests.Start(args);
        var groups = new Dictionary<string, Action> { ["core"] = Core, ["data"] = Data, ["speech"] = Speech, ["wake"] = Wake, ["chat"] = Chat, ["live"] = () => LiveOffline.Run().GetAwaiter().GetResult() };
        foreach (string g in args.Length == 0 ? [.. groups.Keys] : args)
        {
            var took = Stopwatch.StartNew(); int before = passed;
            try { groups[g](); } catch (Exception e) { Is(g + " finished", e.ToString(), "without an error"); }
            Console.WriteLine("  " + g + ": " + (passed - before) + " passed in " + took.ElapsedMilliseconds + " ms");
        }
        return Report();
    }

    public static int Report() { Console.WriteLine(passed + " passed, " + failed + " failed"); return failed == 0 ? 0 : 1; }

    static string Cmd(string t, IAppFinder a, bool ai) { var c = LocalCommands.Parse(t, a, ai); return c == null ? null : c.Kind + ":" + c.Arg; }

    /// <summary>The AI must never act in a window the user has just switched to. The window numbers are made up, so nothing can be pressed.</summary>
    static void Guarding()
    {
        var ui = new FakeUi { Permission = Permission.AskAll, Answer = true }; var (desktop, tools, _) = NewDesktop(ui, new ApplicationLauncher());
        string Try(string tool, string args) { try { return tools.Run(tool, System.Text.Json.Nodes.JsonNode.Parse(args).AsObject(), CancellationToken.None, out byte[] _); } catch (AssistantException e) { return e.Message; } }
        desktop.Begin(111); desktop.Front = () => 222;
        foreach (var (tool, args) in new[] { ("press_keys", "{\"keys\":\"shift\"}"), ("type_text", "{\"text\":\"x\"}"), ("click", "{\"target\":\"1\"}"), ("click_point", "{\"x\":1,\"y\":1}"), ("scroll", "{\"direction\":\"down\"}"), ("window", "{\"action\":\"minimize\"}"), ("window", "{\"action\":\"close\"}") })
            Is("no " + tool + " in another window", Try(tool, args).StartsWith("The window in front has changed"), true);
        Is("and it does not even ask", ui.Asked.Count, 0);
        int looks = 0; desktop.Front = () => ++looks == 1 ? 111 : 222; // the user switches while the question is open
        Is("checks again after asking", Try("press_keys", "{\"keys\":\"shift\"}").StartsWith("The window in front has changed") && ui.Asked.Count == 1, true);
    }

    // ---------- commands, risk, addresses, sound maths ----------
    static void Core()
    {
        Guarding();
        var list = new[] { "One", "Two", "7", "Save as", "Save" }.Select((n, i) => new ScreenControl { Id = i + 11, Name = n, Kind = "Button" }).ToList();
        foreach (var (said, want) in new[] { ("12", "Two"), ("12 Button Two", "Two"), ("id 12", "Two"), ("[12]", "Two"), ("two", "Two"), ("Save", "Save"), ("save as", "Save as"), ("7", null), ("7 seas", null), ("12 angry men", null), ("", null), ("Send", null) })
            Is("control meant by <" + said + ">", DesktopController.Pick(list, said, () => list)?.Name, want);
        var apps = new ApplicationLauncher(); apps.Load();
        Is("finds Calculator", apps.Find("calculator")?.Name, "Calculator");
        Is("finds a folder", apps.Find("downloads").Target, "shell:Downloads");
        Is("unknown app", apps.Find("zzqqxx"), null);

        Is("open", Cmd("Open Calculator.", apps, true), "open:Calculator");
        Is("open site", Cmd("open example.com", apps, true), "url:example.com");
        Is("several steps go to the AI", Cmd("open calculator and add 2 and 2", apps, true), null);
        Is("question goes to the AI", Cmd("who invented tea", apps, true), null);
        Is("volume", Cmd("volume 40%", apps, true), "volume:40");
        Is("search", Cmd("search for red shoes", apps, true), "search:red shoes");
        Is("press", Cmd("press Ctrl + Shift + T", apps, true), "press:ctrl+shift+t");
        Is("press nonsense", Cmd("press banana", apps, true), null);
        Is("click", Cmd("click the Save button", apps, true), "click:Save");
        Is("type keeps case", Cmd("type Hello World", apps, true), "type:Hello World");
        Is("phrase", Cmd("Scroll down!", apps, false), "scroll:down");

        foreach (var w in new[] { "Send", "Pay now", "Place order", "Delete", "Yes", "Don't save", "Install", "Sign out" }) Is("asks before " + w, Risk.Click(w), true);
        foreach (var w in new[] { "Search", "File", "Sender list", "Open", "Formatting", "" }) Is("no question for " + w, Risk.Click(w), false);
        Is("Enter in a chat", Risk.Enter("whatsapp", "Type a message"), true);
        Is("Enter in address bar", Risk.Enter("chrome", "Address and search bar"), false);
        Is("Enter in terminal", Risk.Enter("cmd", "search"), true);
        Is("Enter in Notepad", Risk.Enter("notepad", "Text editor"), false);
        Is("shift+delete", Risk.Keys("shift+delete", "explorer", ""), true);
        Is("ctrl+c", Risk.Keys("ctrl+c", "explorer", ""), false);

        Is("https added", ApplicationLauncher.WebAddress("example.com/a"), "https://example.com/a");
        foreach (var bad in new[] { "file:///c:/windows", "javascript:alert(1)", "ms-settings:", @"C:\x.exe" })
        { string r = "opened"; try { ApplicationLauncher.WebAddress(bad); } catch (AssistantException) { r = "refused"; } Is("address " + bad, r, "refused"); }

        var g = new SpeechGate(50); int frames = 0; bool end = false;
        for (int i = 0; i < 20; i++) end |= g.Feed(.002);
        for (int i = 0; i < 20; i++) end |= g.Feed(.08);
        Is("does not stop mid-speech", end, false);
        while (!g.Feed(.002)) frames++;
        Is("stops after 0.7 s of quiet", frames, 13); Is("heard speech", g.Heard, true);
        var silent = new SpeechGate(50); frames = 0; while (!silent.Feed(.002)) frames++;
        Is("silence is not speech", silent.Heard, false);

        Is("wake phrase", WakeWords.Strip("Wake up, Jarvis!", out string rest) && rest == "", true);
        Is("wake phrase with a request", WakeWords.Strip("Hello Jarvis, open Chrome", out rest) ? rest : null, "open chrome");
        Is("no wake phrase", WakeWords.Strip("open Chrome for Jarvis", out rest), false);
        Is("new name wakes it", WakeWords.Strip("Hey Buoaaa, open Chrome", out rest) ? rest : null, "open chrome");

        // The echo gate: the assistant's own voice stays out, the user's voice gets in.
        var echo = new EchoGate(40); bool leaked = false;
        for (int i = 0; i < 25; i++) Is("quiet speakers let everything through", echo.Pass(.01, 0), true);
        for (int i = 0; i < 100; i++) { double s = .12 + .06 * Math.Sin(i); bool p = echo.Pass(s * .3 + .003, s); if (i > 12) leaked |= p; }
        Is("own voice is kept out", leaked, false);
        int wait = 0; while (!echo.Pass(.16, .12) && wait < 50) wait++;
        Is("talking over it is noticed within a quarter second", wait <= 6, true);
        for (int i = 0; i < 60; i++) echo.Pass(.036, .12);
        Is("and it closes again", echo.Pass(.036, .12), false);

        // Turning recordings into what the AI expects.
        var tone = new byte[44100 * 4]; // one second, two channels
        for (int i = 0; i < 44100; i++) { short v = (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 44100)); BitConverter.TryWriteBytes(tone.AsSpan(i * 4), v); BitConverter.TryWriteBytes(tone.AsSpan(i * 4 + 2), v); }
        var wav = Pcm.ToWav(tone, 44100); wav[22] = 2; // mark it as two channels
        var pcm = Pcm.FromWav(wav);
        Is("converts to 16 kHz", pcm.Length, 32000); Is("keeps the loudness", Math.Abs(Pcm.Level(pcm) - 8000 / 32768.0 / Math.Sqrt(2)) < .01, true);
        Is("leaves 16 kHz alone", Pcm.FromWav(Pcm.ToWav(pcm)).SequenceEqual(pcm), true); Is("nonsense gives no sound", Pcm.FromWav([1, 2, 3]).Length, 0);

        var player = new SpeechPlayer(); player.Play(new byte[1000]); var got = new byte[1600];
        Is("player always fills its buffer", player.Read(got, 0, 1600), 1600); Is("player is still playing just after", player.Playing, true);
        player.Play(Enumerable.Repeat((byte)60, 5000).ToArray()); player.Flush(); player.Read(got, 0, 1600); Is("flush drops the rest", got.All(b => b == 0), true);
        Thread.Sleep(200); Is("then it is quiet", player.Playing, false);
    }

    // ---------- settings and keys ----------
    static void Data()
    {
        string dir = Path.Combine(Path.GetTempPath(), "buoaaa-data-test-" + Environment.ProcessId); Directory.CreateDirectory(dir);
        try
        {
            var store = new CredentialStore("BuoaaaTest" + Environment.ProcessId);
            store.Set("K", "test-value"); Is("key survives in Credential Manager", new CredentialStore("BuoaaaTest" + Environment.ProcessId).Get("K"), "test-value");
            store.Set("K", ""); Is("key can be removed", new CredentialStore("BuoaaaTest" + Environment.ProcessId).Get("K"), "");

            // Moving over from Buto.ai.
            string old = Path.Combine(dir, "buto-settings.json");
            string locked = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes("old-test-key"), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
            string oldText = "{\"KeyEncrypted\":\"" + locked + "\",\"Model\":\"x\",\"SpeakReplies\":false,\"Permission\":2,\"AlwaysListen\":false,\"CallMe\":\"boss\",\"X\":100.5,\"Y\":null}";
            File.WriteAllText(old, oldText);
            var s = new SettingsService(dir, new MemorySecrets());
            Is("first start is noticed", s.Load(old), true);
            Is("old key comes along", s.GeminiKey, "old-test-key"); Is("old choices come along", (s.Current.Permission, s.Current.SpeakReplies, s.Current.AlwaysListen, s.Current.CallMe, s.Current.X), (Permission.Always, false, false, "boss", (double?)100.5));
            Is("old file is untouched", File.ReadAllText(old), oldText);
            string saved = File.ReadAllText(Path.Combine(dir, "settings.json"));
            Is("no key in the settings file", saved.Contains("old-test-key") || saved.Contains(locked), false);

            s.Current.Voice = VoiceKind.ElevenLabs; s.Current.Speed = 1.1; s.Save();
            var again = new SettingsService(dir, new MemorySecrets()); Is("second start", again.Load(old), false);
            Is("settings are kept", (again.Current.Voice, again.Current.Speed, again.Current.CallMe), (VoiceKind.ElevenLabs, 1.1, "boss"));
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{ broken"); var hurt = new SettingsService(dir, new MemorySecrets()); hurt.Load();
            Is("damaged file gives defaults", hurt.Current.Model, AppSettings.DefaultModel);
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"Speed\":9,\"LiveQuietSeconds\":0,\"CallMe\":null}"); hurt.Load();
            Is("wild values are repaired", (hurt.Current.Speed, hurt.Current.LiveQuietSeconds, hurt.Current.CallMe), (1.2, 5, ""));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------- offline speech ----------
    static WakeWordService NewEars() { var apps = new ApplicationLauncher(); apps.Load(); var e = new WakeWordService(); e.Prepare(apps.SpokenNames()); return e; }

    static void Speech()
    {
        var ears = NewEars();
        foreach (var say in new[] { "open calculator", "scroll down", "volume up", "open downloads", "take a screenshot" })
        {
            byte[] wav = Speak(say); var took = Stopwatch.StartNew(); var h = ears.Recognize(wav); took.Stop();
            Console.WriteLine("  spoken \"" + say + "\" -> " + (h == null ? "nothing" : "\"" + h.Text + "\" " + h.Confidence.ToString("0.00") + (h.IsCommand ? " command" : " dictation") + ", " + took.ElapsedMilliseconds + " ms"));
            Is("hears " + say, h?.Text.ToLowerInvariant(), say);
        }
        var other = ears.Recognize(Speak("tell me a story about a green elephant who lived by the sea"));
        Is("free speech is not a command", other is { IsCommand: true, Confidence: >= .85 }, false);

        dynamic sound = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpMemoryStream"));
        var voice = new WindowsVoice { Output = sound }; Is("speaks to the end", voice.Say("Good evening, sir. Buoaaa, at your service.").Result, true);
        Console.WriteLine("  voice: " + voice.Name); Is("made sound", ((byte[])sound.GetData()).Length > 20000, true);
    }

    /// <summary>The real waiting mode, fed with a recording in place of the microphone.</summary>
    static void Wake()
    {
        var ears = NewEars();
        foreach (var (say, want) in new[] { ("Hey Jarvis, open calculator", "open calculator"), ("Hello Jarvis", ""), ("Wake up Jarvis", ""), ("Hey Buto, what time is it", "what time is it"), ("I told you to open the door right now", null) })
        {
            Heard got = null; using var done = new ManualResetEvent(false);
            void On(Heard h) { got = h; done.Set(); }
            ears.Woken += On; ears.TestMicrophone = new MemoryStream(Speak(say)); ears.Wait(true).Wait();
            done.WaitOne(want == null ? 1500 : 4000); ears.Wait(false).Wait(); ears.Woken -= On; ears.TestMicrophone = null;
            Is("waiting, then \"" + say + "\"", got?.Text, want);
            if (got != null) Is("  its sound is kept for the AI", got.Wav is { Length: > 1000 }, true);
        }
    }

    // ---------- request and answer ----------
    static void Chat()
    {
        var apps = new ApplicationLauncher(); apps.Load();
        var seen = new List<string>(); var send = new Queue<(int, string)>();
        using var web = new HttpListener(); const string root = "http://localhost:48917/"; web.Prefixes.Add(root); web.Start();
        Task.Run(() =>
        {
            try
            {
                while (true)
                {
                    var c = web.GetContext();
                    using (var r = new StreamReader(c.Request.InputStream, Encoding.UTF8)) seen.Add(c.Request.Url.AbsolutePath + "\n" + r.ReadToEnd());
                    var (status, body) = send.Dequeue(); var b = Encoding.UTF8.GetBytes(body);
                    c.Response.StatusCode = status; c.Response.OutputStream.Write(b, 0, b.Length); c.Response.Close();
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        });
        static string Say(string t) => "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"" + t + "\"}]}}]}";
        static string Call(string n, string a) => "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"id\":\"c1\",\"name\":\"" + n + "\",\"args\":" + a + "},\"thoughtSignature\":\"SIG123\"}]}}]}";
        void Next(int status, string body) => send.Enqueue((status, body));
        var ui = new FakeUi(); var set = NewSettings(); var (desktop, tools, _) = NewDesktop(ui, apps);
        var chat = new GeminiChat(desktop, tools, set) { Host = root };
        string Ask(string q) { try { return chat.Ask(q, CancellationToken.None).GetAwaiter().GetResult(); } catch (AssistantException e) { return e.Message; } }

        Next(200, Call("wait", "{\"seconds\":0.2}")); Next(200, Say("All done"));
        Is("tool then answer", Ask("wait a bit"), "All done");
        Is("signature sent back", seen[1].Contains("SIG123"), true);
        Is("result sent back with its id", seen[1].Contains("\"functionResponse\"") && seen[1].Contains("\"id\":\"c1\""), true);

        Next(200, Say("Tea")); Ask("again");
        Is("remembers the last turn", seen[2].Contains("wait a bit") && seen[2].Contains("All done"), true);

        Next(429, "{}"); Next(200, Say("From backup"));
        Is("uses the other free model when full", Ask("hi"), "From backup");
        Is("other model was called", seen.Last().StartsWith("/gemini-3.1-flash-lite:generateContent"), true);

        Next(400, "{\"error\":{\"message\":\"API key not valid\"}}");
        Is("bad key", Ask("x"), "Gemini didn't accept the key. Check it in Settings.");

        // A step the model marks risky must reach the user, and "no" must end the task.
        Next(200, Call("press_keys", "{\"keys\":\"f13\",\"risky\":true}")); Next(200, Say("ok"));
        Ask("odd key"); Is("unknown key is reported to the model", seen.Last().Contains("Failed: I don"), true);
        Next(200, Call("press_keys", "{\"keys\":\"shift+delete\",\"risky\":false}")); ui.Answer = false; ui.Asked.Clear();
        Is("no means no", Ask("delete it"), "Okay, I didn't do it.");
        Is("asked even though the model said it was safe", ui.Asked.Count, 1);

        ui.Permission = set.Current.Permission = Permission.Always; ui.Asked.Clear();
        Next(200, Call("press_keys", "{\"keys\":\"f13+enter\",\"risky\":true}")); Next(200, Say("ok")); Ask("just do it");
        Is("allow everything never asks", ui.Asked.Count, 0);
        Is("and tells the AI not to ask", seen.Last().Contains("already allowed every step"), true);
        ui.Permission = set.Current.Permission = Permission.AskRisky;
        Next(200, Say("[ignore]")); Is("TV sound is ignored", GeminiChat.Ignored(Ask("tv")), true);
        Next(200, Say("ok")); Ask("next"); Is("and forgotten", seen.Last().Contains("[ignore]\"}"), false);

        Next(200, Call("look", "{}")); Next(200, Say("I see it"));
        string looked = Ask("what is on screen");
        Is("look", looked, "I see it");
        if (looked == "I see it")
        {
            Is("screenshot is sent", seen.Last().Contains("image/jpeg"), true);
            Next(200, Call("draw", "{\"shape\":\"arrow\",\"x\":100,\"y\":100,\"to_x\":500,\"to_y\":500,\"label\":\"Here\"}")); Next(200, Say("yes")); Ask("where is it");
            Is("draws on the screen", ui.Drawn.Count == 1 && ui.Drawn[0].Kind == "arrow" && ui.Drawn[0].X2 > ui.Drawn[0].X, true);
            Is("old screenshots are dropped", seen.Last().Contains("image/jpeg"), false);
        }
        web.Stop();
    }
}
