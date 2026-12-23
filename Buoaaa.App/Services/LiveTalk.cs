using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Buoaaa.AI;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Voice;

namespace Buoaaa.App.Services;

/// <summary>How a live talk came to an end.</summary>
public enum LiveEnd { Quiet, Goodbye, Unavailable }

/// <summary>What a live talk shows while it runs. Called from worker threads.</summary>
public interface ILiveView
{
    void State(Mood mood, double level);
    void UserSaid(string text);
    void Reply(string text);
    void Notice(string text);
    void Source(string title, string url);
}

/// <summary>
/// A natural conversation: it hears you while it speaks, sees the screen, and uses the PC meanwhile.
/// Free live models each have their own daily limit, so when one is used up the next one takes over.
/// </summary>
public sealed class LiveTalk(ISettingsService settings, Toolbox tools, DesktopController desktop, ScreenReader screen, IDesktopUi ui, ISpeechOutput player, ElevenLabsClient eleven, Func<IMicrophone>[] microphones) : ILiveListener
{
    public static readonly string[] Models = ["gemini-live-1", "gemini-4-live", "gemini-3.8-live", "gemini-3.1-flash-live-preview"];

    /// <summary>Changed only by tests, to a pretend server on this PC.</summary>
    public string Host { get; set; } = LiveSession.DefaultHost;
    public ILiveView View { get; set; }
    /// <summary>What happened, for tests and troubleshooting. Holds no speech.</summary>
    public Action<string> Trace { get; set; }

    readonly Dictionary<string, DateTime> blocked = [];
    string lastHandle, lastModel; DateTime lastEnd;

    // One talk at a time; these belong to the current one.
    volatile LiveSession session; IMicrophone mic; EchoGate echo; readonly Lock sound = new();
    readonly ConcurrentQueue<byte[]> early = new(); readonly Queue<byte[]> held = new();
    Channel<(LiveCall Call, long At)> calls; long failedAt; readonly ConcurrentDictionary<string, bool> cancelled = new();
    CancellationTokenSource step = new(); volatile int working; volatile bool goodbye, answering; long activity, spoke; double micLevel;
    readonly StringBuilder reply = new(), heard = new(); bool replyDone, heardDone;
    bool useEleven; ElevenStream stream; CancellationTokenSource streamStop; List<byte[]> spare = [];

    public bool Running { get; private set; }
    void Alive() => Volatile.Write(ref activity, Environment.TickCount64);
    static readonly byte[] silence = new byte[Pcm.FrameBytes];

    public async Task<LiveEnd> Run(byte[] firstWords, CancellationToken ct)
    {
        var s = settings.Current;
        Running = true; goodbye = answering = false; working = 0; replyDone = heardDone = true; micLevel = 0;
        early.Clear(); held.Clear(); cancelled.Clear(); reply.Clear(); heard.Clear();
        calls = Channel.CreateUnbounded<(LiveCall, long)>(); failedAt = 0; echo = new EchoGate(Pcm.FrameMs); useEleven = s.Voice == VoiceKind.ElevenLabs && eleven.Ready;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task worker = null, eyes = null;
        try
        {
            Alive();
            // The microphone opens while the connection is being made, so no word is lost.
            var ears = Task.Run(OpenMicrophone, ct);
            var opening = Connect(ct);
            await Task.WhenAll(ears, opening).ConfigureAwait(false);
            if (opening.Result == null) return LiveEnd.Unavailable;

            Start(opening.Result, firstWords);
            worker = Task.Run(() => Work(stop.Token), CancellationToken.None); eyes = Task.Run(() => Watch(stop.Token), CancellationToken.None);
            return await Follow(ct).ConfigureAwait(false);
        }
        finally
        {
            Running = false;
            stop.Cancel(); mic?.Dispose(); mic = null; StopSpeaking();
            var old = session; session = null;
            if (old != null) { lastHandle = old.ResumeHandle; lastModel = old.Model; lastEnd = DateTime.UtcNow; await old.DisposeAsync().ConfigureAwait(false); }
            foreach (var t in new[] { worker, eyes }) if (t != null) try { await t.ConfigureAwait(false); } catch (OperationCanceledException) { }
            player.Stop();
        }
    }

    /// <summary>Keeps going until it has been quiet for a while, or the user says goodbye.</summary>
    async Task<LiveEnd> Follow(CancellationToken ct)
    {
        long goodbyeAt = 0; DateTime lastRepair = DateTime.MinValue;
        while (true)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            bool speaking = player.Playing;
            if (speaking || working > 0) Alive();
            View?.State(speaking ? Mood.Speaking : working > 0 || answering ? Mood.Thinking : Mood.Listening, Math.Min(1, (speaking ? player.Level * 4 : micLevel * 9)));

            long quiet = Environment.TickCount64 - Volatile.Read(ref activity);
            if (goodbye)
            {
                if (goodbyeAt == 0) goodbyeAt = Environment.TickCount64;
                if ((!speaking && !answering && quiet > 700) || Environment.TickCount64 - goodbyeAt > 9000) return LiveEnd.Goodbye;
            }
            // Someone may be in the middle of a long sentence that has not been written down yet.
            bool talking = Environment.TickCount64 - Volatile.Read(ref spoke) < 900;
            if (quiet > settings.Current.LiveQuietSeconds * 1000L + (talking ? 8000 : 0)) return LiveEnd.Quiet;

            var now = session;
            if (now.Ended.IsCompleted || (now.Leaving && !speaking && working == 0 && quiet > 1500))
            {
                if (now.Ended.IsFaulted && now.Ended.Exception.InnerException is LiveException { Kind: LiveProblem.BadKey } bad) throw bad;
                if (DateTime.UtcNow - lastRepair < TimeSpan.FromSeconds(8)) throw now.Ended.Exception?.InnerException ?? new AssistantException("The live connection was lost.");
                lastRepair = DateTime.UtcNow; Trace?.Invoke("reconnecting");
                if (now.Ended.IsFaulted && now.Ended.Exception.InnerException is LiveException { Kind: LiveProblem.Quota }) Block(now.Model, 10);
                lastHandle = now.ResumeHandle; lastModel = now.Model; lastEnd = DateTime.UtcNow; session = null;
                await now.DisposeAsync().ConfigureAwait(false);
                Start(await Connect(ct).ConfigureAwait(false) ?? throw new AssistantException("The free live limit is used up for now."), null);
            }
        }
    }

    // ---------- connecting ----------
    void Block(string model, double minutes) { blocked[model] = DateTime.UtcNow.AddMinutes(minutes); Trace?.Invoke(model + " rests for " + minutes + " min"); }

    /// <summary>The first free live model that is ready, or null when all are used up.</summary>
    async Task<LiveSession> Connect(CancellationToken ct)
    {
        foreach (string model in Models)
        {
            if (blocked.TryGetValue(model, out var until) && until > DateTime.UtcNow) continue;
            // A talk that ended a moment ago is continued, so it still knows what "that one" means.
            string handle = model == lastModel && DateTime.UtcNow - lastEnd < TimeSpan.FromMinutes(10) ? lastHandle : null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var took = Stopwatch.StartNew();
                try
                {
                    var s = await LiveSession.Open(Host, model, settings.GeminiKey, Prompts.Build(settings.Current, true), settings.Current.GeminiVoice, handle, this, ct).ConfigureAwait(false);
                    Trace?.Invoke(model + " ready in " + took.ElapsedMilliseconds + " ms" + (handle != null ? ", continued" : ""));
                    return s;
                }
                catch (LiveException e) when (e.Kind is LiveProblem.Quota or LiveProblem.Unavailable)
                {
                    Trace?.Invoke(model + ": " + e.Message);
                    if (handle != null && e.Kind == LiveProblem.Unavailable) { handle = null; continue; } // the old talk can't be continued; start afresh
                    Block(model, e.Kind == LiveProblem.Quota ? 10 : 3);
                    break;
                }
            }
        }
        return null;
    }

    void Start(LiveSession s, byte[] firstWords)
    {
        lock (sound)
        {
            const int second = Pcm.Rate * 2;
            for (int at = 0; firstWords != null && at < firstWords.Length; at += second) s.SendSound(firstWords[at..Math.Min(firstWords.Length, at + second)]);
            if (firstWords is { Length: > 0 }) answering = true;
            while (early.TryDequeue(out var f)) s.SendSound(f);
            session = s;
        }
        Alive();
    }

    // ---------- hearing ----------
    void OpenMicrophone()
    {
        player.Start(); // echo removal listens to what the PC plays, so this comes first
        for (int i = 0; ; i++)
        {
            var m = microphones[i]();
            try { m.Start(OnFrame); mic = m; Trace?.Invoke("microphone: " + m.GetType().Name); return; }
            catch (AssistantException e) when (i + 1 < microphones.Length) { Trace?.Invoke(e.Message); m.Dispose(); }
        }
    }

    void OnFrame(byte[] f)
    {
        double level = Pcm.Level(f), speaker = player.Level;
        lock (sound)
        {
            var s = session;
            if (s == null) { early.Enqueue(f); while (early.Count > 250) early.TryDequeue(out _); micLevel = level; if (level > .02) Volatile.Write(ref spoke, Environment.TickCount64); return; }
            if (echo.Pass(level, speaker))
            {
                while (held.TryDequeue(out var h)) s.SendSound(h); // the start of the word that made it through
                s.SendSound(f);
                micLevel = level; if (level > .02) Volatile.Write(ref spoke, Environment.TickCount64);
            }
            else
            {
                micLevel = 0; held.Enqueue(f);
                if (held.Count > 7) { held.Dequeue(); s.SendSound(silence); }
            }
        }
    }

    /// <summary>Something typed while a live talk is on.</summary>
    public async Task Type(string text)
    {
        Alive(); answering = true; StopSpeaking();
        // A picture sent in the same instant would not count as part of the question, so it gets a small head start.
        if (settings.Current.ShareScreen && session is { } s)
            try { if (await Task.Run(() => screen.LiveFrame(ui.Target, false)) is { } picture && s.SendPicture(picture)) await Task.Delay(700); } catch (AssistantException) { }
        session?.SendText(text);
    }

    /// <summary>Stops speaking and working, but keeps the talk open.</summary>
    public void Interrupt() { StopSpeaking(); Interlocked.Exchange(ref step, new CancellationTokenSource()).Cancel(); answering = false; }

    // ---------- seeing ----------
    async Task Watch(CancellationToken ct)
    {
        bool first = true;
        while (!ct.IsCancellationRequested)
        {
            if (settings.Current.ShareScreen && session is { } s)
            {
                try
                {
                    byte[] picture = screen.LiveFrame(ui.Target, first);
                    if (picture != null && s.SendPicture(picture)) { if (first) Trace?.Invoke("first picture, " + picture.Length / 1024 + " KB"); first = false; }
                }
                catch (AssistantException) { } // for example the lock screen; try again next second
            }
            else first = true;
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
    }

    // ---------- doing ----------
    async Task Work(CancellationToken ct)
    {
        await foreach (var (call, at) in calls.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (cancelled.TryRemove(call.Id ?? "", out _)) { Interlocked.Decrement(ref working); continue; }
            var response = new JsonObject(); var took = Stopwatch.StartNew(); byte[] picture = null;
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, step.Token);
            try
            {
                // Steps sent together were planned together: when one fails, the ones after it no longer make sense.
                if (at < failedAt && Toolbox.Changes(call.Name)) response["result"] = "Skipped because the step before it failed.";
                else if (call.Name == Toolbox.EndTool) { goodbye = true; response["result"] = "The conversation is closing."; }
                else
                {
                    response["result"] = tools.Run(call.Name, call.Args, both.Token, out picture);
                    if (Toolbox.Changes(call.Name) && calls.Reader.Count > 0) response["more"] = Toolbox.MoreToCome;
                    else if (picture == null && Toolbox.Changes(call.Name)) // one look after the last step of several
                    {
                        await Task.Delay(120, both.Token).ConfigureAwait(false);
                        response["screen_now"] = desktop.Look(out picture);
                    }
                }
            }
            catch (DeclinedException) { response["result"] = "The user said no to this step. Leave it, and do not try another way."; }
            catch (AssistantException e)
            {
                response["result"] = "Failed: " + e.Message; failedAt = Stopwatch.GetTimestamp();
                try { if (Toolbox.Changes(call.Name)) response["screen_now"] = desktop.Look(out picture); } catch (AssistantException) { } // so it knows where it stands
            }
            catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); response["result"] = "The user stopped this step."; }
            catch (Exception e) { Debug.WriteLine(e); response["result"] = "Failed: " + e.Message; }
            session?.Answer(call, response, picture);
            Trace?.Invoke("did " + call.Name + " in " + took.ElapsedMilliseconds + " ms");
            Alive(); answering = !goodbye; Interlocked.Decrement(ref working);
        }
    }

    // ---------- what arrives ----------
    void ILiveListener.Call(LiveCall call) { Alive(); Interlocked.Increment(ref working); calls.Writer.TryWrite((call, Stopwatch.GetTimestamp())); }
    void ILiveListener.CallsCancelled(IReadOnlyList<string> ids) { foreach (string id in ids) cancelled[id] = true; }
    void ILiveListener.Source(string title, string url) => View?.Source(title, url);

    void ILiveListener.Sound(byte[] pcm)
    {
        Alive(); answering = false;
        if (useEleven) lock (spare) spare.Add(pcm); else player.Play(pcm);
    }

    void ILiveListener.Transcript(bool fromUser, string text)
    {
        Alive();
        if (fromUser)
        {
            if (heardDone) { heard.Clear(); heardDone = false; }
            heard.Append(text); answering = true;
            View?.UserSaid(heard.ToString().Trim());
            return;
        }
        heardDone = true; answering = false;
        if (replyDone) { reply.Clear(); replyDone = false; }
        reply.Append(text);
        View?.Reply(reply.ToString().Trim());
        if (!useEleven) return;
        if (stream == null)
        {
            streamStop = new CancellationTokenSource(); lock (spare) spare = [];
            stream = eleven.Speak(player.Play, streamStop.Token);
            Rescue(stream);
        }
        stream.Add(text);
    }

    void ILiveListener.TurnComplete() { replyDone = true; if (working == 0) answering = false; stream?.End(); stream = null; }

    void ILiveListener.Interrupted() { Trace?.Invoke("interrupted"); replyDone = true; StopSpeaking(); }

    /// <summary>If ElevenLabs refuses, for example because the free credits are gone, Gemini's own voice takes over at once.</summary>
    async void Rescue(ElevenStream s)
    {
        var stop = streamStop;
        try { await s.Done.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (stop.IsCancellationRequested) return;
            useEleven = false;
            if (!s.HasSound) lock (spare) { foreach (var p in spare) player.Play(p); spare.Clear(); }
            View?.Notice((e is AssistantException ? e.Message : "ElevenLabs stopped.") + " Using Gemini's voice instead.");
        }
    }

    void StopSpeaking() { streamStop?.Cancel(); stream = null; player.Flush(); }
}
