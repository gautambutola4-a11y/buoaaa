using System.Text.RegularExpressions;

namespace Buoaaa.Core;

/// <summary>"Hey Jarvis", "Wake up Buoaaa" and so on.</summary>
public static class WakeWords
{
    static readonly string[] hello = ["wake up", "hello", "hey", "hi", "ok"];
    // Everything after "jarvis" is how Windows may spell Buoaaa or the app's older name.
    static readonly string[] names = ["jarvis", "buoaaa", "buwa", "booah", "boowa", "bua", "buto", "booto", "bhuto"];
    static readonly Regex start = new(@"^(?:(wake up|hello|hey|hi|ok) )?(" + string.Join("|", names) + @")\b ?");

    public static string[] Phrases => [.. hello.SelectMany(h => names.Select(n => h + " " + n)), .. names];

    /// <summary>Removes the wake phrase. Returns false when there is none.</summary>
    public static bool Strip(string text, out string rest)
    {
        string p = PlainText.Of(text);
        var m = start.Match(p);
        rest = m.Success ? p[m.Length..] : p;
        return m.Success;
    }

    /// <summary>
    /// How sure Windows must be. "Jarvis" is a word it knows; the other names are not, so they need more certainty.
    /// Values come from trying British, American and two Indian English voices.
    /// </summary>
    public static bool Sure(string text, bool free, double confidence)
    {
        var m = start.Match(PlainText.Of(text));
        if (!m.Success) return false;
        bool jarvis = m.Groups[2].Value == "jarvis", greeted = m.Groups[1].Success;
        if (!jarvis && !greeted) return m.Groups[2].Value.Length > 3 && confidence >= .60; // short made-up names alone are too easy to mishear
        double need = jarvis ? (greeted ? .30 : .45) : free ? .50 : .30;
        return confidence >= need;
    }
}

/// <summary>Decides when a request is over: speech followed by 0.7 s of quiet.</summary>
public sealed class SpeechGate(int frameMs, int waitMs = 7000)
{
    double noise = 0.004; int elapsed, loud, quiet;
    public bool Heard { get; private set; }

    public bool Feed(double level)
    {
        elapsed += frameMs;
        if (level > Math.Max(0.008, noise * 3)) { loud += frameMs; quiet = 0; if (loud >= 200) Heard = true; }
        else
        {
            quiet += frameMs;
            if (quiet > 300 && !Heard) loud = 0;
            noise = noise * 0.9 + level * 0.1;
        }
        if (Heard && quiet >= 700) return true;
        if (!Heard && elapsed >= waitMs) return true;
        return elapsed >= 20000;
    }
}

/// <summary>
/// Stops the assistant from hearing itself. While it speaks, the microphone also picks up the speakers;
/// this learns how loud that echo is and lets sound through only when someone is clearly talking over it.
/// </summary>
public sealed class EchoGate(int frameMs, double ratio = 1.9, int needed = 160)
{
    double gain = .5, played, noise = .005; int over, open, tail;

    /// <summary>True when this frame should be sent; false means it is only the assistant's own voice.</summary>
    /// <param name="mic">Loudness of the microphone, 0 to 1.</param>
    /// <param name="speaker">Loudness of what is playing now, 0 when nothing is.</param>
    public bool Pass(double mic, double speaker)
    {
        played = Math.Max(speaker, played * .82); // rooms echo for a moment
        if (speaker > .001) tail = 300; else tail = Math.Max(0, tail - frameMs);
        if (tail == 0)
        {
            over = 0; open = 0;
            noise += (mic - noise) * (mic < noise ? .2 : .004); // the room itself: follows quiet at once, speech hardly at all
            return true;
        }

        double expected = gain * played + Math.Max(.008, noise * 1.6);
        if (mic > expected * ratio) over += frameMs; else over = Math.Max(0, over - frameMs);
        if (over >= needed) open = 900;
        else if (played > .01 && over == 0)
        {
            double now = mic / played;
            gain += (now - gain) * (now > gain ? .25 : .03); // quick to learn a loud echo, slow to forget it
            gain = Math.Clamp(gain, .01, 3);
        }
        if (open > 0) { open -= frameMs; return true; }
        return false;
    }
}

/// <summary>What the assistant says by itself: a calm, courteous butler. The AI's own manner is set in Prompts.</summary>
public static class Lines
{
    static readonly Random dice = new(); static string last;
    public static string CallMe = "sir";

    static string Sir => string.IsNullOrWhiteSpace(CallMe) ? "" : ", " + CallMe.Trim();

    /// <summary>Picks one, never the same line twice running. "{sir}" becomes ", sir".</summary>
    static string Pick(params string[] all)
    {
        lock (dice)
        {
            var fresh = all.Where(x => x != last).ToArray();
            last = fresh.Length == 0 ? all[0] : fresh[dice.Next(fresh.Length)];
            return last.Replace("{sir}", Sir);
        }
    }

    public static string Greeting()
    {
        int h = DateTime.Now.Hour;
        return "Good " + (h is >= 5 and < 12 ? "morning" : h is >= 12 and < 17 ? "afternoon" : "evening") + Sir + ". " + AppInfo.Name + ", at your service.";
    }

    public static string Yes() => Pick("Yes{sir}?", "At your service{sir}.", "I'm listening{sir}.", "How may I help{sir}?");
    public static string Done() => Pick("Done{sir}.", "As you wish{sir}.", "Consider it done{sir}.", "Very good{sir}.");
    public static string Opened(string what) => Pick(what + " is ready{sir}.", "I've opened " + what + " for you{sir}.", what + ", as requested{sir}.");
    public static string Searching(string what) => Pick("Looking up " + what + "{sir}.", "Here is what I found for " + what + "{sir}.");
    public static string Time() => "It is " + DateTime.Now.ToString("h:mm tt") + Sir + ".";
    public static string Rest() => Pick("I'll be right here{sir}.", "Standing by{sir}.", "Call me when you need me{sir}.");
    public static string Stopped() => Pick("Stopped{sir}.", "I've stopped{sir}.");
    public static string Declined() => Pick("Very well{sir}. I've left it alone.", "Understood{sir}. I won't.");
    public static string NotHeard() => "I'm afraid I didn't catch that" + Sir + ".";
    public static string MayI() => Pick("With your permission{sir}?", "Shall I proceed{sir}?");
    public static string Sorry(string why) => "My apologies" + Sir + ". " + why;
    public static string Listening => "I'm listening" + Sir + "…";
    public static string Thinking => "One moment" + Sir + "…";
}
