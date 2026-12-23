using System.Diagnostics;
using System.Text.RegularExpressions;
using Buoaaa.Core;

namespace Buoaaa.Automation;

/// <summary>Everything "open ..." can reach: installed apps, usual folders, a few sites.</summary>
public sealed class ApplicationLauncher : IAppFinder
{
    volatile List<LaunchItem> items = [];
    static readonly Regex clutter = new(@"\b(uninstall|user guide|manual|read ?me|help|documentation|release notes|deactivate|license|check for)\b", RegexOptions.IgnoreCase);

    static readonly Dictionary<string, string> places = new() {
        {"downloads","shell:Downloads"},{"documents","shell:Personal"},{"pictures","shell:My Pictures"},
        {"desktop","shell:Desktop"},{"videos","shell:My Video"},{"music folder","shell:My Music"},
        {"recycle bin","shell:RecycleBinFolder"},{"settings","ms-settings:"},{"wifi settings","ms-settings:network-wifi"},
        {"bluetooth settings","ms-settings:bluetooth"},{"display settings","ms-settings:display"},{"sound settings","ms-settings:sound"},
        {"explorer","explorer.exe"},{"file explorer","explorer.exe"},{"files","explorer.exe"},
        {"browser","https://www.google.com/"},{"google","https://www.google.com/"},{"youtube","https://www.youtube.com/"},
        {"gmail","https://mail.google.com/"},{"google maps","https://maps.google.com/"},{"whatsapp web","https://web.whatsapp.com/"},
        {"instagram","https://www.instagram.com/"},{"facebook","https://www.facebook.com/"},{"github","https://github.com/"} };

    static readonly Dictionary<string, string> aliases = new() {
        {"chrome","google chrome"},{"edge","microsoft edge"},{"vs code","visual studio code"},{"vscode","visual studio code"},
        {"calc","calculator"},{"premiere","adobe premiere pro"},{"after effects","adobe after effects"},{"photoshop","adobe photoshop"},
        {"lightroom","adobe lightroom"},{"resolve","davinci resolve"},{"terminal","terminal"},{"store","microsoft store"} };

    public void Load()
    {
        var list = new List<LaunchItem>();
        var t = new Thread(() =>
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                foreach (dynamic i in shell.NameSpace("shell:AppsFolder").Items())
                {
                    string name = i.Name, path = i.Path;
                    if (string.IsNullOrEmpty(name) || clutter.IsMatch(name) || PlainText.Of(name) == "lnk") continue;
                    if (Regex.IsMatch(path, @"\.(pdf|txt|html?|url|chm)$", RegexOptions.IgnoreCase) || path.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new LaunchItem { Name = name, Plain = PlainText.Of(name), Target = @"shell:AppsFolder\" + path });
                }
            }
            catch (Exception e) { Debug.WriteLine("App list: " + e.Message); }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
        items = list;
    }

    public IEnumerable<string> SpokenNames() =>
        places.Keys.Concat(aliases.Keys.Where(a => Find(a) != null)).Concat(items.Select(i => i.Plain));

    public LaunchItem Find(string query)
    {
        string q = Regex.Replace(PlainText.Of(query), @"^(the|my) | (app|application|folder|website)$", "").Trim();
        if (q.Length == 0) return null;
        var all = items;
        string full = aliases.GetValueOrDefault(q, q);

        var exact = all.FirstOrDefault(i => i.Plain == q || i.Plain == full);
        if (exact != null) return exact;
        if (places.TryGetValue(q, out string place)) return new LaunchItem { Name = char.ToUpper(q[0]) + q[1..], Plain = q, Target = place };

        // Whole words in order of closeness: "photoshop" finds "Adobe Photoshop 2026".
        var words = full.Split(' ');
        return all.Where(i => { var w = i.Plain.Split(' '); return words.All(w.Contains); })
            .OrderBy(i => i.Plain.StartsWith(full) ? 0 : 1).ThenBy(i => i.Plain.Length).FirstOrDefault();
    }

    public static void Open(LaunchItem item)
    {
        if (item.Target.StartsWith("shell:")) Process.Start("explorer.exe", "\"" + item.Target + "\"");
        else OpenLink(item.Target);
    }

    /// <summary>Hands an address or file to whatever Windows opens it with.</summary>
    public static void OpenLink(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

    public static string WebAddress(string url)
    {
        url = (url ?? "").Trim();
        if (!Regex.IsMatch(url, @"^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase)) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https"))
            throw new AssistantException("I can only open web addresses.");
        return u.AbsoluteUri;
    }
}
