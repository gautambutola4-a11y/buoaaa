using System.Diagnostics;
using System.Globalization;
using System.Speech.Recognition;
using Buoaaa.Core;

namespace Buoaaa.Voice;

/// <summary>
/// Offline speech recognition with Windows' own engine. It waits for the wake phrase and
/// recognises simple commands. Nothing it hears is saved or leaves the PC.
/// </summary>
public sealed class WakeWordService
{
    SpeechRecognitionEngine engine; bool running, stopping; volatile bool want;
    readonly Lock gate = new(); readonly ManualResetEvent stopped = new(false);

    /// <summary>Raised on a worker thread when the wake phrase is heard.</summary>
    public event Action<Heard> Woken;

    /// <summary>A recording that stands in for the microphone in tests.</summary>
    public Stream TestMicrophone { get; set; }

    public void Prepare(IEnumerable<string> openable)
    {
        lock (gate)
        {
            bool american = CultureInfo.CurrentCulture.Name == "en-US" && RegionInfo.CurrentRegion.TwoLetterISORegionName == "US";
            var info = SpeechRecognitionEngine.InstalledRecognizers()
                .Where(r => r.Culture.TwoLetterISOLanguageName == "en")
                .OrderBy(r => r.Culture.Name == (american ? "en-US" : "en-GB") ? 0 : 1).FirstOrDefault();
            if (info == null) return;
            var e = new SpeechRecognitionEngine(info) { EndSilenceTimeout = TimeSpan.FromSeconds(.5), EndSilenceTimeoutAmbiguous = TimeSpan.FromSeconds(.9) };
            try { e.UpdateRecognizerSetting("CFGConfidenceRejectionThreshold", 0); } catch (Exception x) { Debug.WriteLine(x.Message); } // we judge confidence ourselves

            var names = openable.Select(PlainText.Of).Where(s => s.Length > 1).Distinct().ToArray();
            var open = new GrammarBuilder { Culture = info.Culture };
            open.Append(new Choices("open", "launch", "start")); open.Append(new Choices(names));
            var nums = new GrammarBuilder { Culture = info.Culture };
            nums.Append("click"); nums.Append(new Choices([.. Enumerable.Range(1, 99).Select(i => i.ToString())]));
            var phrases = new GrammarBuilder { Culture = info.Culture };
            phrases.Append(new Choices([.. LocalCommands.Phrases]));

            foreach (var tail in new[] { open, nums, phrases })
            {
                e.LoadGrammar(new Grammar(tail) { Name = "command" });
                var g = Wake(info.Culture); g.Append(tail);
                e.LoadGrammar(new Grammar(g) { Name = "command" });
            }
            e.LoadGrammar(new Grammar(Wake(info.Culture)) { Name = "wake" });
            var free = Wake(info.Culture); free.AppendDictation();
            e.LoadGrammar(new Grammar(free) { Name = "free" });
            e.LoadGrammar(new DictationGrammar { Name = "free" }); // everything else, so it is not mistaken for a wake phrase

            e.SpeechRecognized += (_, a) => OnHeard(a.Result);
            e.RecognizeCompleted += (_, _) =>
            {
                stopped.Set();
                if (!stopping) { running = false; Task.Delay(2000).ContinueWith(_ => Sync()); } // e.g. the microphone was unplugged
            };
            engine = e;
        }
    }

    static GrammarBuilder Wake(CultureInfo c) { var g = new GrammarBuilder { Culture = c }; g.Append(new Choices(WakeWords.Phrases)); return g; }

    void OnHeard(RecognitionResult r)
    {
        if (!want || r == null || !WakeWords.Sure(r.Text, r.Grammar.Name == "free", r.Confidence)) return;
        var h = Read([r]);
        if (r.Audio != null) { var ms = new MemoryStream(); r.Audio.WriteToWaveStream(ms); h.Wav = ms.ToArray(); }
        Woken?.Invoke(h);
    }

    static Heard Read(List<RecognitionResult> parts)
    {
        bool woken = WakeWords.Strip(string.Join(" ", parts.Select(p => p.Text)), out string rest);
        return new Heard { Text = rest, Woken = woken, IsCommand = parts.Count == 1 && parts[0].Grammar.Name == "command", Confidence = parts.Min(p => (double)p.Confidence) };
    }

    /// <summary>Turns waiting for the wake phrase on or off. Safe to call at any time.</summary>
    public Task Wait(bool on) { want = on; return Task.Run(Sync); }

    /// <summary>After the PC wakes from sleep the microphone has to be opened again.</summary>
    public void Reopen() => Task.Run(() => { lock (gate) { if (running) Halt(); } Sync(); });

    void Sync()
    {
        lock (gate)
        {
            if (engine == null || want == running) return;
            if (!want) { Halt(); return; }
            try
            {
                if (TestMicrophone != null) engine.SetInputToWaveStream(TestMicrophone); else engine.SetInputToDefaultAudioDevice();
                engine.RecognizeAsync(RecognizeMode.Multiple);
                running = true;
            }
            catch (Exception e) { Debug.WriteLine("Wake words: " + e.Message); Task.Delay(5000).ContinueWith(_ => Sync()); } // no microphone yet
        }
    }

    void Halt()
    {
        stopping = true; stopped.Reset();
        try { engine.RecognizeAsyncCancel(); stopped.WaitOne(2000); engine.SetInputToNull(); }
        catch (InvalidOperationException) { }
        finally { stopping = false; running = false; }
    }

    public Heard Recognize(byte[] wav)
    {
        lock (gate)
        {
            if (engine == null) return null;
            if (running) Halt();
            engine.SetInputToWaveStream(new MemoryStream(wav));
            try
            {
                var parts = new List<RecognitionResult>();
                try { while (engine.Recognize() is { } r) parts.Add(r); }
                catch (InvalidOperationException) { } // how the engine reports the end of the recording
                return parts.Count == 0 ? null : Read(parts);
            }
            finally { engine.SetInputToNull(); }
        }
    }
}
