using System.Text.RegularExpressions;

namespace Buoaaa.Core;

public static class PlainText
{
    /// <summary>Lower case letters, digits and single spaces only.</summary>
    public static string Of(string s) =>
        Regex.Replace(Regex.Replace((s ?? "").ToLowerInvariant(), @"[^\p{L}\p{Mn}\p{Mc}\p{Nd}]+", " "), " +", " ").Trim();
}

/// <summary>Names of keys and shortcuts, and their Windows key codes.</summary>
public static class KeyNames
{
    public static readonly IReadOnlyDictionary<string, ushort> Codes = Build();

    static Dictionary<string, ushort> Build()
    {
        var k = new Dictionary<string, ushort> {
            {"ctrl",0x11},{"control",0x11},{"shift",0x10},{"alt",0x12},{"win",0x5B},{"windows",0x5B},
            {"enter",0x0D},{"return",0x0D},{"esc",0x1B},{"escape",0x1B},{"tab",0x09},{"space",0x20},
            {"backspace",0x08},{"delete",0x2E},{"del",0x2E},{"insert",0x2D},{"home",0x24},{"end",0x23},
            {"pageup",0x21},{"pagedown",0x22},{"up",0x26},{"down",0x28},{"left",0x25},{"right",0x27},
            {"printscreen",0x2C},{"plus",0xBB},{"=",0xBB},{"minus",0xBD},{"-",0xBD},{",",0xBC},{".",0xBE},
            {"/",0xBF},{";",0xBA},{"'",0xDE},{"[",0xDB},{"]",0xDD},{"\\",0xDC},{"`",0xC0} };
        for (char c = 'a'; c <= 'z'; c++) k[c.ToString()] = (ushort)char.ToUpperInvariant(c);
        for (char c = '0'; c <= '9'; c++) k[c.ToString()] = c;
        for (int i = 1; i <= 12; i++) k["f" + i] = (ushort)(0x6F + i);
        return k;
    }

    /// <summary>Turns "Ctrl + Shift+T" into "ctrl+shift+t"; null when a key is unknown.</summary>
    public static string Normalize(string combo)
    {
        var parts = (combo ?? "").ToLowerInvariant().Replace("page up", "pageup").Replace("page down", "pagedown")
            .Split(['+', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!Codes.ContainsKey(parts[i])) return null;
            parts[i] = parts[i] switch { "control" => "ctrl", "windows" => "win", "return" => "enter", "escape" => "esc", "del" => "delete", var p => p };
        }
        return string.Join("+", parts);
    }
}

/// <summary>Requests simple enough to run at once, with no AI and no internet.</summary>
public static class LocalCommands
{
    static readonly Dictionary<string, (string Kind, string Arg)> exact = new() {
        {"scroll down",("scroll","down")},{"scroll up",("scroll","up")},
        {"volume up",("media","volume_up")},{"volume down",("media","volume_down")},{"mute",("media","mute")},{"unmute",("media","mute")},
        {"play",("media","play_pause")},{"pause",("media","play_pause")},{"play music",("media","play_pause")},{"pause music",("media","play_pause")},
        {"next song",("media","next")},{"previous song",("media","previous")},
        {"show numbers",("numbers","show")},{"hide numbers",("numbers","hide")},
        {"take a screenshot",("screenshot","")},{"screenshot",("screenshot","")},
        {"close window",("press","alt+f4")},{"minimize window",("window","minimize")},{"maximize window",("window","maximize")},
        {"show desktop",("press","win+d")},{"copy",("press","ctrl+c")},{"paste",("press","ctrl+v")},
        {"undo",("press","ctrl+z")},{"redo",("press","ctrl+y")},{"select all",("press","ctrl+a")},{"save",("press","ctrl+s")},
        {"new tab",("press","ctrl+t")},{"close tab",("press","ctrl+w")},{"next tab",("press","ctrl+tab")},{"previous tab",("press","ctrl+shift+tab")},
        {"go back",("press","alt+left")},{"refresh",("press","f5")},{"zoom in",("press","ctrl+plus")},{"zoom out",("press","ctrl+minus")},
        {"what time is it",("time","")},{"stop",("rest","")},{"that will be all",("rest","")},{"go to sleep",("rest","")},{"thank you",("rest","")} };

    public static IEnumerable<string> Phrases => exact.Keys;

    public static LocalCommand Parse(string text, IAppFinder apps, bool hasAi)
    {
        text = (text ?? "").Trim();
        string p = PlainText.Of(text);
        if (exact.TryGetValue(p, out var hit)) return New(hit.Kind, hit.Arg);

        // With an AI available, let it handle requests that have several steps.
        if (hasAi && Regex.IsMatch(p, @"\b(and|then|after)\b")) return null;

        const RegexOptions any = RegexOptions.IgnoreCase;
        Match m;
        if ((m = Regex.Match(text, @"^(?:open|launch|start)\s+(.+?)[.!?]*$", any)).Success)
        {
            string what = m.Groups[1].Value;
            if (apps.Find(what) != null) return New("open", what);
            return Regex.IsMatch(what, @"^(https?://)?[\w-]+(\.[\w-]+)+(/\S*)?$") ? New("url", what) : null;
        }
        if ((m = Regex.Match(text, @"^(?:search youtube for|youtube)\s+(.+)$", any)).Success) return New("youtube", m.Groups[1].Value);
        if ((m = Regex.Match(text, @"^(?:search for|search|google)\s+(.+)$", any)).Success) return New("search", m.Groups[1].Value);
        if ((m = Regex.Match(text, @"^type\s+(.+)$", any | RegexOptions.Singleline)).Success) return New("type", m.Groups[1].Value);
        if ((m = Regex.Match(text, @"^press\s+(.+)$", any)).Success)
        {
            string combo = KeyNames.Normalize(m.Groups[1].Value);
            return combo == null ? null : New("press", combo);
        }
        if ((m = Regex.Match(text, @"^volume\s+(?:to\s+)?(\d{1,3})\s*%?$", any)).Success) return New("volume", m.Groups[1].Value);
        if ((m = Regex.Match(text, @"^click\s+(?:on\s+)?(?:the\s+)?(.+?)(?:\s+button)?[.!]*$", any)).Success) return New("click", m.Groups[1].Value);
        return null;
    }

    static LocalCommand New(string k, string a) => new() { Kind = k, Arg = a };
}

/// <summary>What needs your OK first. These checks are in code, so the AI cannot talk its way past them.</summary>
public static class Risk
{
    static readonly Regex words = new(@"\b(send|submit|post|publish|share|tweet|reply|buy|purchase|pay|order|check ?out|subscribe|transfer|donate|book|delete|remove|erase|discard|clear|empty|format|reset|uninstall|install|sign out|log ?out|confirm|accept|agree|allow|authorize|grant|call|yes|ok|don t save)\b", RegexOptions.IgnoreCase);
    static readonly HashSet<string> terminals = ["cmd", "powershell", "pwsh", "windowsterminal", "openconsole", "conhost", "wezterm-gui", "alacritty"];
    static readonly HashSet<string> editors = ["notepad", "winword", "excel", "powerpnt", "onenote", "code"];

    public static bool Click(string name) => words.IsMatch(PlainText.Of(name));
    public static bool Terminal(string process) => terminals.Contains(process);

    /// <summary>Enter can send a message or run a command, so it is only free in search boxes and editors.</summary>
    public static bool Enter(string process, string focusedName) =>
        Terminal(process) || (!editors.Contains(process) && !Regex.IsMatch(PlainText.Of(focusedName), @"\b(search|address|url|find)\b"));

    public static bool Keys(string combo, string process, string focusedName)
    {
        var k = combo.Split('+');
        if (k.Contains("enter")) return Enter(process, focusedName);
        return k.Contains("delete") || combo is "alt+f4" or "win+r" or "win+x";
    }
}
