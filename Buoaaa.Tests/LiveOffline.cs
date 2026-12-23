using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Buoaaa.App.Services;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Voice;

namespace Buoaaa.Tests;

/// <summary>Sends quiet frames, or a recording, at the pace of a real microphone.</summary>
sealed class FakeMicrophone(Func<byte[]> next = null) : IMicrophone
{
    volatile bool run;
    public void Start(Action<byte[]> onFrame)
    {
        run = true;
        new Thread(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 1; run; i++) { onFrame(next?.Invoke() ?? new byte[Pcm.FrameBytes]); int wait = (int)(i * Pcm.FrameMs - clock.ElapsedMilliseconds); if (wait > 0) Thread.Sleep(wait); }
        }) { IsBackground = true }.Start();
    }
    public void Stop() => run = false;
    public void Dispose() => Stop();
}

/// <summary>Speakers that make no sound but take as long as real ones.</summary>
sealed class FakeSpeakers : ISpeechOutput
{
    readonly Lock gate = new(); DateTime until; public long Bytes; public int Flushed; public MemoryStream Heard = new();
    public double Level => Playing ? .1 : 0;
    public bool Playing { get { lock (gate) return DateTime.UtcNow < until; } }
    public void Start() { }
    public void Play(byte[] pcm) { lock (gate) { Bytes += pcm.Length; Heard.Write(pcm); var now = DateTime.UtcNow; until = (until > now ? until : now).AddSeconds(pcm.Length / 48000.0); } }
    public void Flush() { lock (gate) { Flushed++; until = DateTime.MinValue; } }
    public void Stop() => Flush();
}

sealed class FakeView : ILiveView
{
    public string Said, Replied, Noticed, Link; public ConcurrentBag<Mood> Moods = [];
    public void State(Mood mood, double level) => Moods.Add(mood);
    public void UserSaid(string text) => Said = text;
    public void Reply(string text) => Replied = text;
    public void Notice(string text) => Noticed = text;
    public void Source(string title, string url) => Link = url;
}

/// <summary>A pretend server that speaks WebSocket. Each connection is handled by the next script in line.</summary>
sealed class FakeSocketServer : IDisposable
{
    public sealed class Link(WebSocket ws, HttpListenerRequest request)
    {
        public string Url => request.Url.PathAndQuery;
        public string Header(string n) => request.Headers[n];
        public ConcurrentQueue<JsonObject> Got = new();
        public Task Send(string json) => ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        public Task Close(int code, string why) => ws.CloseOutputAsync((WebSocketCloseStatus)code, why, CancellationToken.None);
        public async Task Read()
        {
            var b = new byte[1 << 20];
            try
            {
                while (true)
                {
                    var ms = new MemoryStream(); WebSocketReceiveResult r;
                    do { r = await ws.ReceiveAsync(b, CancellationToken.None); ms.Write(b, 0, r.Count); } while (!r.EndOfMessage);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    Got.Enqueue(JsonNode.Parse(ms.ToArray()).AsObject());
                }
            }
            catch (WebSocketException) { }
        }
        /// <summary>Waits for a message that passes the test.</summary>
        public async Task<JsonObject> Until(Func<JsonObject, bool> test, int ms = 5000)
        {
            for (int t = 0; t < ms; t += 15) { var m = Got.FirstOrDefault(test); if (m != null) return m; await Task.Delay(15); }
            return null;
        }
    }

    readonly HttpListener web = new(); public ConcurrentQueue<Func<Link, Task>> Scripts = new(); public List<Link> Links = [];

    public FakeSocketServer(int port)
    {
        web.Prefixes.Add("http://localhost:" + port + "/"); web.Start();
        Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var c = await web.GetContextAsync();
                    _ = Task.Run(async () =>
                    {
                        var ws = (await c.AcceptWebSocketAsync(null)).WebSocket; var link = new Link(ws, c.Request);
                        lock (Links) Links.Add(link);
                        var reading = link.Read();
                        if (Scripts.TryDequeue(out var script)) await script(link);
                        await reading;
                    });
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        });
    }
    public void Dispose() => web.Stop();
}

static class LiveOffline
{
    static void Is(string a, object b, object c) => Tests.Is(a, b, c);
    static string Audio(double seconds, byte fill = 9) => Convert.ToBase64String(Enumerable.Repeat(fill, (int)(48000 * seconds) / 2 * 2).ToArray());
    static string Sound(double seconds, byte fill = 9) => "{\"serverContent\":{\"modelTurn\":{\"parts\":[{\"inlineData\":{\"mimeType\":\"audio/pcm;rate=24000\",\"data\":\"" + Audio(seconds, fill) + "\"}}]}}}";
    static string Words(string who, string text) => "{\"serverContent\":{\"" + who + "Transcription\":{\"text\":\"" + text + "\"}}}";
    const string Ready = "{\"setupComplete\":{}}", Over = "{\"serverContent\":{\"turnComplete\":true}}", Handle = "{\"sessionResumptionUpdate\":{\"resumable\":true,\"newHandle\":\"H1\"}}";

    static string Model(FakeSocketServer.Link l) => (string)l.Got.First()["setup"]["model"];

    sealed class Rig
    {
        public FakeUi Ui = new() { Permission = Permission.Always }; public Buoaaa.Data.SettingsService Set = Tests.NewSettings(); public FakeSpeakers Out = new(); public FakeView View = new();
        public LiveTalk Talk; public ElevenLabsClient Eleven; public List<string> Log = [];
        public Rig(int port, int elevenPort = 0)
        {
            Set.Current.LiveQuietSeconds = 1; Set.Current.ShareScreen = false;
            var (desktop, tools, screen) = Tests.NewDesktop(Ui, new ApplicationLauncher());
            Eleven = new ElevenLabsClient(Set) { Host = "http://localhost:" + elevenPort };
            Talk = new LiveTalk(Set, tools, desktop, screen, Ui, Out, Eleven, [() => new FakeMicrophone()]) { Host = "ws://localhost:" + port + "/live", View = View, Trace = s => { lock (Log) Log.Add(s); } };
        }
        public Task<LiveEnd> Run(byte[] first = null) => Talk.Run(first, new CancellationTokenSource(20000).Token);
    }

    public static async Task Run() => await Task.WhenAll(Conversation(), Quota(), Goodbye(), Dropped(), Screen(), Eleven(), ElevenFails(), Batch());

    static async Task Conversation()
    {
        using var web = new FakeSocketServer(48921); var rig = new Rig(48921);
        web.Scripts.Enqueue(async l =>
        {
            await l.Until(m => m["setup"] != null); await Task.Delay(250); await l.Send(Ready); // a slow start must not lose sound
            await l.Until(m => m["realtimeInput"]?["audio"] != null);
            await l.Send(Words("input", "wait a ")); await l.Send(Words("input", "moment"));
            await l.Send("{\"toolCall\":{\"functionCalls\":[{\"id\":\"c7\",\"name\":\"wait\",\"args\":{\"seconds\":0.2}}]}}"); await l.Send(Over);
            await l.Until(m => m["toolResponse"] != null);
            await l.Send(Words("output", "All ")); await l.Send(Sound(.4)); await l.Send(Words("output", "done.")); await l.Send(Over);
            await Task.Delay(900);
            await l.Send(Sound(5)); await Task.Delay(200); await l.Send("{\"serverContent\":{\"interrupted\":true}}");
        });
        var first = Enumerable.Repeat((byte)7, 40000).ToArray();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Is("live talk ends when it is quiet", await rig.Run(first), LiveEnd.Quiet);
        Is("interrupted speech is cut short", rig.Out.Flushed >= 1 && clock.ElapsedMilliseconds < 6000, true);
        var link = web.Links[0]; var all = link.Got.ToArray(); var setup = all[0]["setup"];
        Is("newest live model comes first", (string)setup["model"], "models/gemini-live-1");
        Is("key is not in the address", link.Url.Contains("test-value"), false); Is("key is in a header", link.Header("x-goog-api-key"), "test-value");
        Is("web search is offered", setup["tools"].ToJsonString().Contains("googleSearch"), true);
        var audio = all.Where(m => m["realtimeInput"]?["audio"] != null).Select(m => Convert.FromBase64String((string)m["realtimeInput"]["audio"]["data"])).ToList();
        Is("words after the wake phrase go first", audio[0].All(b => b == 7) && audio.TakeWhile(a => a[0] == 7).Sum(a => a.Length) == 40000, true);
        Is("sound from before the connection is kept", audio.Skip(2).Take(6).All(a => a.Length == Pcm.FrameBytes), true);
        var answer = all.First(m => m["toolResponse"] != null)["toolResponse"]["functionResponses"][0];
        Is("tool result goes back with its id", (string)answer["id"] + (string)answer["response"]["result"], "c7Waited.");
        Is("shows what you said", rig.View.Said, "wait a moment"); Is("shows the reply", rig.View.Replied, "All done."); Is("plays the speech", rig.Out.Bytes >= 48000 * .4, true);
        Is("moods are shown", new[] { Mood.Listening, Mood.Thinking, Mood.Speaking }.All(rig.View.Moods.Contains), true);
        Is("no picture when sharing is off", all.Any(m => m["realtimeInput"]?["video"] != null), false);
    }

    static async Task Quota()
    {
        using var web = new FakeSocketServer(48922); var rig = new Rig(48922);
        Func<FakeSocketServer.Link, Task> full = async l => { await l.Until(m => m["setup"] != null); await l.Close(1011, "You exceeded your current quota, please check"); };
        web.Scripts.Enqueue(full); web.Scripts.Enqueue(async l => { await l.Until(m => m["setup"] != null); await l.Send(Ready); });
        Is("next free model takes over", await rig.Run(), LiveEnd.Quiet);
        Is("in the right order", string.Join(" ", web.Links.Select(Model)), "models/gemini-live-1 models/gemini-4-live");
        Is("other models get no search tool", web.Links[1].Got.First().ToJsonString().Contains("googleSearch"), false);
        web.Links.Clear(); for (int i = 0; i < 3; i++) web.Scripts.Enqueue(full);
        Is("says so when all are used up", await rig.Run(), LiveEnd.Unavailable);
        Is("a full model is left alone for a while", web.Links.Count == 3 && web.Links.All(l => Model(l) != "models/gemini-live-1"), true);
    }

    static async Task Goodbye()
    {
        using var web = new FakeSocketServer(48923); var rig = new Rig(48923); rig.Set.Current.LiveQuietSeconds = 30;
        web.Scripts.Enqueue(async l =>
        {
            await l.Until(m => m["setup"] != null); await l.Send(Ready); await l.Send(Words("output", "Goodbye, sir.")); await l.Send(Sound(.3));
            await l.Send("{\"toolCall\":{\"functionCalls\":[{\"id\":\"e\",\"name\":\"end_conversation\",\"args\":{}}]}}");
        });
        Is("goodbye ends the talk", await rig.Run(), LiveEnd.Goodbye);

        web.Scripts.Enqueue(async l => { await l.Until(m => m["setup"] != null); await l.Close(1008, "API key not valid. Please pass a valid API key."); });
        string said = ""; try { await rig.Run(); } catch (AssistantException e) { said = e.Message; }
        Is("a wrong key is explained", said, "Gemini didn't accept the key. Check it in Settings.");
    }

    static async Task Dropped()
    {
        using var web = new FakeSocketServer(48924); var rig = new Rig(48924); rig.Set.Current.LiveQuietSeconds = 2;
        web.Scripts.Enqueue(async l => { await l.Until(m => m["setup"] != null); await l.Send(Ready); await l.Send(Handle); await Task.Delay(300); await l.Close(1011, "internal error"); });
        web.Scripts.Enqueue(async l => { await l.Until(m => m["setup"] != null); await l.Send(Ready); await l.Send(Words("output", "Still here.")); await l.Send(Over); });
        Is("a lost connection is repaired", await rig.Run(), LiveEnd.Quiet);
        Is("and the talk goes on where it was", (string)web.Links[1].Got.First()["setup"]["sessionResumption"]["handle"], "H1"); Is("so the reply still comes", rig.View.Replied, "Still here.");
    }

    static async Task Batch()
    {
        using var web = new FakeSocketServer(48930); var rig = new Rig(48930); rig.Set.Current.LiveQuietSeconds = 3;
        web.Scripts.Enqueue(async l =>
        {
            await l.Until(m => m["setup"] != null); await l.Send(Ready);
            await l.Send("{\"toolCall\":{\"functionCalls\":[{\"id\":\"a\",\"name\":\"open_app\",\"args\":{\"name\":\"zzqq\"}},{\"id\":\"b\",\"name\":\"open_app\",\"args\":{\"name\":\"zzqx\"}}]}}");
            await l.Until(m => m.ToJsonString().Contains("\"id\":\"b\"")); // only then a new plan
            await l.Send("{\"toolCall\":{\"functionCalls\":[{\"id\":\"c\",\"name\":\"open_app\",\"args\":{\"name\":\"zzqy\"}}]}}");
        });
        await rig.Run();
        string Result(string id) => web.Links[0].Got.Where(m => m["toolResponse"] != null).Select(m => m["toolResponse"]["functionResponses"][0]).Where(f => (string)f["id"] == id).Select(f => (string)f["response"]["result"]).FirstOrDefault() ?? "";
        Is("a failed step is reported", Result("a").StartsWith("Failed: "), true);
        Is("the steps planned after it are dropped", Result("b"), "Skipped because the step before it failed.");
        Is("a new plan runs again", Result("c").StartsWith("Failed: "), true);
    }

    static async Task Screen()
    {
        using var web = new FakeSocketServer(48925); var rig = new Rig(48925); rig.Set.Current.ShareScreen = true; rig.Set.Current.LiveQuietSeconds = 2;
        web.Scripts.Enqueue(async l => { await l.Until(m => m["setup"] != null); await l.Send(Ready); });
        Is("talk with the screen shared", await rig.Run(), LiveEnd.Quiet);
        var pictures = web.Links[0].Got.Where(m => m["realtimeInput"]?["video"] != null).Select(m => Convert.FromBase64String((string)m["realtimeInput"]["video"]["data"])).ToList();
        Is("the screen is shown to the AI", pictures.Count is >= 1 and <= 3 && pictures[0][0] == 0xFF && pictures[0][1] == 0xD8, true);
        Console.WriteLine("  live picture: " + (pictures.Count > 0 ? pictures[0].Length / 1024 : 0) + " KB, " + pictures.Count + " sent in 2 s");
    }

    static void UseEleven(Rig rig) { rig.Set.Secrets.Set(SecretNames.ElevenLabs, "eleven-test"); rig.Set.Current.Voice = VoiceKind.ElevenLabs; rig.Set.Current.ElevenVoiceId = "V1"; rig.Set.Current.Speed = 1.1; }
    static Func<FakeSocketServer.Link, Task> Greeting => async l =>
    {
        await l.Until(m => m["setup"] != null); await l.Send(Ready);
        await l.Send(Words("output", "Good evening, ")); await l.Send(Sound(.3, 9)); await l.Send(Words("output", "sir. ")); await l.Send(Words("output", "All is well.")); await l.Send(Over);
    };

    static async Task Eleven()
    {
        using var web = new FakeSocketServer(48926); using var labs = new FakeSocketServer(48927); var rig = new Rig(48926, 48927); UseEleven(rig); rig.Set.Current.LiveQuietSeconds = 2;
        web.Scripts.Enqueue(Greeting);
        labs.Scripts.Enqueue(async l => { await l.Until(m => ((string)m["text"])?.Length > 2); await l.Send("{\"audio\":\"" + Audio(.2, 5) + "\",\"isFinal\":null}"); await l.Until(m => (string)m["text"] == ""); await l.Send("{\"audio\":null,\"isFinal\":true}"); });
        Is("talk with an ElevenLabs voice", await rig.Run(), LiveEnd.Quiet);
        Is("ElevenLabs is heard", rig.Out.Heard.ToArray() is { Length: > 0 } h && h.All(b => b == 5), true);
        var link = labs.Links[0]; string sent = string.Concat(link.Got.Select(m => (string)m["text"])).Trim();
        Is("it gets every word", sent.Replace("  ", " "), "Good evening, sir. All is well.");
        Is("fast Hindi-capable model", link.Url.Contains("/v1/text-to-speech/V1/stream-input?model_id=eleven_flash_v2_5&output_format=pcm_24000"), true);
        Is("its key is only in a header", link.Header("xi-api-key") == "eleven-test" && !link.Url.Contains("eleven-test"), true);
        Is("speed is passed on", (double)link.Got.First()["voice_settings"]["speed"], 1.1);
    }

    static async Task ElevenFails()
    {
        using var web = new FakeSocketServer(48928); using var labs = new FakeSocketServer(48929); var rig = new Rig(48928, 48929); UseEleven(rig); rig.Set.Current.LiveQuietSeconds = 2;
        web.Scripts.Enqueue(Greeting);
        labs.Scripts.Enqueue(async l => { await l.Until(m => m["text"] != null); await l.Send("{\"message\":\"This request exceeds your quota.\",\"error\":\"quota_exceeded\",\"code\":1008}"); });
        Is("talk without ElevenLabs credits", await rig.Run(), LiveEnd.Quiet);
        Is("Gemini's voice steps in", rig.Out.Heard.ToArray() is { Length: > 0 } h && h.All(b => b == 9), true);
        Is("and you are told why", rig.View.Noticed, "Your ElevenLabs credits for this month are used up. Using Gemini's voice instead.");
    }
}
