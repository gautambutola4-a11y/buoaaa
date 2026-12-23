using System.Diagnostics;
using System.Windows.Threading;
using Buoaaa.AI;
using Buoaaa.App.ViewModels;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Voice;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace Buoaaa.App.Services;

/// <summary>Reads answers aloud with the voice chosen in Settings.</summary>
public sealed class VoiceService(ISettingsService settings, WindowsVoice windows, ElevenVoice eleven) : IVoice
{
    IVoice Current => settings.Current.Voice == VoiceKind.ElevenLabs ? eleven : windows;
    public string Name => Current.Name;
    public Task<bool> Say(string text) => Current.Say(text);
    public void Hush() { eleven.Hush(); windows.Hush(); }
}

/// <summary>
/// The heart of the app: waits for the wake phrase, decides how a request is handled, answers, and listens again.
/// Everything here runs on the window's thread; slow work is handed to other threads.
/// </summary>
public sealed class Assistant : ILiveView
{
    readonly BarViewModel vm; readonly ISettingsService settings; readonly DesktopUi ui; readonly ApplicationLauncher apps;
    readonly WakeWordService ears; readonly DesktopController desktop; readonly GeminiChat chat; readonly LiveTalk live;
    readonly VoiceService voice; readonly SpeechPlayer player;
    readonly DispatcherTimer tidy = new();

    IBarView bar; CancellationTokenSource job; Recorder recorder; bool silent, again; volatile bool busy; int turn;
    DateTime liveBack = DateTime.MinValue;

    public string HotkeyText { get; set; }
    /// <summary>Opens the settings window.</summary>
    public event Action SettingsWanted;

    AppSettings S => settings.Current;

    public Assistant(BarViewModel vm, ISettingsService settings, DesktopUi ui, ApplicationLauncher apps, WakeWordService ears, DesktopController desktop,
        GeminiChat chat, LiveTalk live, VoiceService voice, ElevenVoice eleven, WindowsVoice windows, SpeechPlayer player)
    {
        (this.vm, this.settings, this.ui, this.apps, this.ears, this.desktop, this.chat, this.live, this.voice, this.player) = (vm, settings, ui, apps, ears, desktop, chat, live, voice, player);
        live.View = this;
        ui.Say = text => { if (S.SpeakReplies && !vm.InLive) _ = voice.Say(text); };
        ui.Hush = voice.Hush;
        eleven.Problem += why => ui.Post(() => { if (vm.CardVisible) vm.Card += "\n\n" + why; });

        vm.ShareScreen = S.ShareScreen;
        vm.Talk = new RelayCommand(Summon);
        vm.Submit = new RelayCommand(Submit);
        vm.OpenSettings = new RelayCommand(() => SettingsWanted?.Invoke());
        vm.Close = new RelayCommand(() => { Stop(); Collapse(); });
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Input) && vm.Input.Length > 0) { tidy.Stop(); if (recorder != null) Stop(); }
            if (e.PropertyName == nameof(vm.ShareScreen) && S.ShareScreen != vm.ShareScreen) { S.ShareScreen = vm.ShareScreen; Save(); }
        };
        tidy.Tick += (_, _) => { if (busy || ui.Asking || bar.PointerOver || vm.Input.Length > 0) return; Collapse(); };
        ears.Woken += h => ui.Post(() => OnWoken(h));
        SystemEvents.PowerModeChanged += (_, e) => { if (e.Mode == PowerModes.Resume) ears.Reopen(); };
        Lines.CallMe = S.CallMe; windows.Prepare();
    }

    /// <summary>Called once the bar's window exists.</summary>
    public void Attach(IBarView view)
    {
        bar = view; ui.Attach(view);
        Task.Run(() =>
        {
            apps.Load();
            try { ears.Prepare(apps.SpokenNames()); } catch (Exception e) { Debug.WriteLine(e); }
            ui.Post(Rest);
        });
    }

    internal bool Recording => recorder != null;
    internal bool Busy => busy;
    bool CanTalkLive => S.Live && settings.HasKey && DateTime.UtcNow >= liveBack;

    // ---------- starting and stopping ----------
    /// <summary>The hotkey, or a click on the icon.</summary>
    public void Summon()
    {
        if (vm.InLive)
        {
            if (vm.Mood is Mood.Speaking or Mood.Thinking) live.Interrupt(); else bar.Expand(true);
            return;
        }
        if (recorder != null) { if (recorder.HasSpeech) recorder.Finish(); else bar.Expand(true); return; }
        if (busy) { Stop(); return; }
        bar.Expand(true);
        Listen(false);
    }

    /// <summary>Esc or the close button.</summary>
    public void Dismiss()
    {
        if (ui.Asking) { ui.Refuse(); return; }
        bool working = busy && recorder == null && !vm.InLive;
        Stop();
        if (!working) Collapse();
    }

    public void Stop()
    {
        ui.Refuse();
        silent = recorder != null || vm.InLive; // stopping while it only listens needs no comment
        job?.Cancel();
        voice.Hush();
    }

    void Collapse()
    {
        tidy.Stop(); voice.Hush();
        vm.CardVisible = false; vm.Input = ""; ui.ClearMarks();
        if (bar.IsOpen) bar.Shrink();
    }

    // ---------- a request, start to finish ----------
    CancellationToken Begin(bool keepCard)
    {
        turn++; voice.Hush(); tidy.Stop(); _ = ears.Wait(false);
        if (!keepCard) vm.CardVisible = false;
        busy = ui.Busy = true; silent = false; job = new CancellationTokenSource();
        ui.TakeEscape(true);
        return job.Token;
    }

    /// <summary>Runs one request, answers, and then listens again. "work" returns what to say, or null to say nothing.</summary>
    async Task Handle(Func<CancellationToken, Task<string>> work, bool keepCard)
    {
        var ct = Begin(keepCard);
        string text = null; again = true;
        using var hand = new UserActivity(); desktop.User = hand; // waits when the user takes the mouse
        desktop.Begin(ui.Target);
        try { text = await work(ct); }
        catch (OperationCanceledException) { again = false; if (bar.IsOpen && !silent) text = Lines.Stopped(); }
        catch (DeclinedException) { text = Lines.Declined(); }
        catch (Exception e)
        {
            again = false; Debug.WriteLine(e);
            text = Lines.Sorry(e is AssistantException ? e.Message : "Something went wrong: " + e.Message);
        }
        desktop.User = null;
        busy = ui.Busy = false; recorder = null; vm.InLive = false; vm.InputLocked = false; vm.Mood = Mood.Idle; vm.Hint = IdleHint;
        if (text == null) { again = false; Settle(vm.CardVisible ? vm.Card.Length : 0); Rest(); }
        else Reply(text, again);
    }

    /// <summary>Shows and speaks an answer. With "more", it then listens at once, no wake phrase needed.</summary>
    async void Reply(string text, bool more)
    {
        int mine = turn;
        vm.ShowCard(text);
        if (S.SpeakReplies)
        {
            vm.Mood = Mood.Speaking;
            if (!await voice.Say(text)) more = false;
            if (mine != turn) return; // something newer has started
            vm.Mood = Mood.Idle;
        }
        if (more && S.AlwaysListen && bar.IsOpen && vm.Input.Length == 0) Listen(true);
        else { Settle(text.Length); Rest(); }
    }

    /// <summary>Goes back to waiting for the wake phrase.</summary>
    void Rest()
    {
        if (busy) return;
        ui.TakeEscape(false);
        _ = ears.Wait(S.AlwaysListen);
        vm.Waiting = S.AlwaysListen; vm.Hint = IdleHint;
        vm.OrbTip = S.AlwaysListen ? "Say “Hey Jarvis”, or click to talk" : "Click to talk";
    }

    void Settle(int length) { tidy.Interval = TimeSpan.FromSeconds(Math.Min(20, 5 + length / 20.0)); tidy.Start(); }
    string IdleHint => S.AlwaysListen ? "Say “Hey Jarvis”, or type here" : "Ask or say anything";
    void Think() { vm.Mood = Mood.Thinking; vm.Hint = Lines.Thinking; }

    // ---------- listening ----------
    /// <summary>A follow-up is first recorded on this PC, so simple commands never need a live talk.</summary>
    async void Listen(bool followUp) => await Handle(ct => !followUp && CanTalkLive ? Talk(null, ct) : Hear(followUp, ct), followUp);

    async Task<string> Hear(bool followUp, CancellationToken ct)
    {
        var rec = recorder = new Recorder();
        vm.Mood = Mood.Listening; vm.Hint = Lines.Listening; chat.WarmUp();
        byte[] wav = await Task.Run(() => rec.Record(v => ui.Post(() => vm.Level = v), ct, followUp ? 8000 : 7000), ct);
        recorder = null;
        if (wav == null) { if (followUp) return null; again = false; return Lines.NotHeard(); }
        Think();
        var heard = await Task.Run(() => ears.Recognize(wav), ct);
        return await Act(heard, wav, followUp, ct);
    }

    /// <summary>Does what was said: at once on this PC when it is a clear simple command, otherwise through the AI.</summary>
    async Task<string> Act(Heard heard, byte[] wav, bool followUp, CancellationToken ct)
    {
        bool ai = settings.HasKey;
        if (heard != null && ((heard.IsCommand && heard.Confidence >= (ai ? .8 : .5)) || !ai))
        {
            var c = LocalCommands.Parse(heard.Text, apps, ai);
            if (c != null) { vm.Hint = heard.Text; again = c.Kind != "rest"; return await Task.Run(() => desktop.Run(c, ct), ct); }
        }
        if (ai && CanTalkLive) return await Talk(wav, ct);
        if (ai)
        {
            string answer = await Task.Run(() => chat.Ask(wav, ct), ct);
            return GeminiChat.Ignored(answer) ? null : answer.Length == 0 ? Lines.Done() : answer;
        }
        if (!followUp) NeedKey(heard == null ? Lines.NotHeard() : "I heard “" + heard.Text + "”.");
        return null;
    }

    /// <summary>A live talk. When none is possible, the request is handled the slower way instead.</summary>
    async Task<string> Talk(byte[] firstWav, CancellationToken ct)
    {
        vm.Mood = firstWav == null ? Mood.Listening : Mood.Thinking; vm.Hint = firstWav == null ? Lines.Listening : Lines.Thinking;
        vm.InLive = true; vm.CardVisible = false;
        LiveEnd end;
        try { end = await Task.Run(() => live.Run(firstWav == null ? null : Pcm.FromWav(firstWav), ct), ct); }
        finally { vm.InLive = false; }
        if (end != LiveEnd.Unavailable) return null;

        liveBack = DateTime.UtcNow.AddMinutes(3);
        vm.ShowCard("Live talk is at its free limit for now, so I'll take one request at a time.");
        return firstWav == null ? await Hear(false, ct) : await Act(null, firstWav, false, ct);
    }

    /// <summary>The wake phrase was heard, perhaps with a request right after it.</summary>
    async void OnWoken(Heard h)
    {
        if (busy || ui.Asking || !S.AlwaysListen) return;
        bar.Expand(false); // leaves the keyboard with the app you are in
        if (h.Text.Length > 0) await Handle(ct => { Think(); return Act(h, h.Wav, false, ct); }, false);
        else if (CanTalkLive) { Chime(); Listen(false); }
        else { turn++; _ = ears.Wait(false); Reply(Lines.Yes(), true); }
    }

    /// <summary>Two soft notes: "I'm listening".</summary>
    void Chime()
    {
        const int rate = 24000; var pcm = new byte[rate * 2 * 26 / 100];
        for (int i = 0; i < pcm.Length / 2; i++)
        {
            double t = i / (double)rate, second = t - .09;
            double v = Math.Sin(2 * Math.PI * 660 * t) * Math.Exp(-t * 22) + (second > 0 ? Math.Sin(2 * Math.PI * 990 * second) * Math.Exp(-second * 18) : 0);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), (short)(v * 3200 * Math.Min(1, t * 200)));
        }
        try { player.Start(); player.Play(pcm); } catch (AssistantException e) { Debug.WriteLine(e.Message); }
    }

    // ---------- typing ----------
    void Submit()
    {
        string text = vm.Input.Trim();
        if (text.Length == 0) return;
        if (vm.InLive) { vm.Input = ""; vm.Hint = text; _ = live.Type(text); return; }
        if (busy) return;
        vm.Input = "";
        _ = Ask(text);
    }

    /// <summary>Handles one typed request from start to finish.</summary>
    internal Task Ask(string text) => Handle(async ct =>
    {
        vm.InputLocked = true; Think();
        bool ai = settings.HasKey;
        var c = LocalCommands.Parse(text, apps, ai);
        if (c != null)
        {
            try { again = c.Kind != "rest"; return await Task.Run(() => desktop.Run(c, ct), ct); }
            catch (NotFoundException) { if (!ai) throw; } // the AI can look at the screen instead
        }
        if (ai) { string answer = await Task.Run(() => chat.Ask(text, ct), ct); return answer.Length == 0 ? Lines.Done() : answer; }
        NeedKey("That one needs the AI.");
        return null;
    }, false);

    // ---------- cards ----------
    CardAction AddKey() => new("Add free key", true, new RelayCommand(() => SettingsWanted?.Invoke()));

    void NeedKey(string first) =>
        vm.ShowCard(first + " Without a key I can do quick commands such as “open Chrome”, “search for cats” or “volume 40”. Add a free Gemini key and you can ask for anything.", AddKey());

    public async void Welcome()
    {
        bar.Expand(false);
        string how = (HotkeyText == null ? "" : "Press " + HotkeyText + ", or ") + (S.AlwaysListen ? "say “Hey Jarvis”, “Wake up Jarvis” or “Hello Buoaaa”." : "click the blue icon to talk.");
        string hello = Lines.Greeting(); int mine = turn;
        if (settings.HasKey) vm.ShowCard(hello + "\n\n" + how); else vm.ShowCard(hello + "\n\n" + how + " Try “open Calculator”.\n\nFor questions and bigger tasks, add a free Gemini key.", AddKey());
        if (S.SpeakReplies) { vm.Mood = Mood.Speaking; await voice.Say(hello); if (mine != turn) return; vm.Mood = Mood.Idle; }
        Settle(settings.HasKey ? 60 : 400); Rest();
    }

    /// <summary>Called when something was changed in Settings or in the tray menu.</summary>
    public void SettingsChanged()
    {
        Lines.CallMe = S.CallMe; vm.ShareScreen = S.ShareScreen; liveBack = DateTime.MinValue;
        if (!S.AlwaysListen && recorder != null) Stop();
        Rest();
    }

    /// <summary>Puts the bar away so that Settings can be used in peace.</summary>
    public void MakeRoom() { if (!busy || recorder != null || vm.InLive) { Stop(); Collapse(); } }

    public void Save()
    {
        try { settings.Save(); }
        catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { vm.ShowCard("I couldn't save settings: " + e.Message); }
    }

    // ---------- ILiveView: called from worker threads ----------
    void ILiveView.State(Mood mood, double level) => ui.Post(() =>
    {
        if (!vm.InLive || ui.Asking) return;
        if (vm.Mood != mood) { vm.Mood = mood; if (mood == Mood.Listening) vm.Hint = Lines.Listening; }
        vm.Level = level;
    });
    void ILiveView.UserSaid(string text) => ui.Post(() => { if (vm.InLive) vm.Hint = text; });
    void ILiveView.Reply(string text) => ui.Post(() => { if (vm.InLive && !ui.Asking) { if (vm.CardVisible) vm.Card = text; else vm.ShowCard(text); } });
    void ILiveView.Notice(string text) => ui.Post(() => { if (vm.InLive) vm.ShowCard(text); });
    void ILiveView.Source(string title, string url) => ui.Post(() =>
    {
        if (!vm.InLive || vm.Actions.Count >= 3 || vm.Actions.Any(a => a.Text == title)) return;
        vm.Actions.Add(new CardAction(title.Length > 24 ? title[..24] + "…" : title, false, new RelayCommand(() => ApplicationLauncher.OpenLink(ApplicationLauncher.WebAddress(url)))));
    });
}
