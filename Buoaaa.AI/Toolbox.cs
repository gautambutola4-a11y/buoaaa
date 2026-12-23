using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Buoaaa.Automation;
using Buoaaa.Core;

namespace Buoaaa.AI;

/// <summary>The tools the AI may use, and the code that carries them out.</summary>
public sealed class Toolbox(DesktopController desktop)
{
    static readonly HashSet<string> changing = ["open_app", "open_url", "switch_window", "click", "click_point", "drag", "type_text", "press_keys", "scroll", "window"];

    /// <summary>True for steps after which the screen looks different.</summary>
    public static bool Changes(string tool) => changing.Contains(tool);

    public const string EndTool = "end_conversation";
    /// <summary>Goes with the result of a step when more steps of the same plan are still being carried out.</summary>
    public const string MoreToCome = "Your next steps are already being carried out. Do not send them again; wait for the last result, which shows the screen.";
    public static string Clicked(string what, string window) => "Clicked " + what + ". Active window: " + window;

    /// <summary>Runs one step and returns what to tell the AI. "image" is a picture of the screen when there is one.</summary>
    public string Run(string name, JsonObject a, CancellationToken ct, out byte[] image)
    {
        image = null;
        if (!Changes(name)) return Step(name, a, ct, out image);
        return desktop.Guard(() => Step(name, a, ct, out _)); // these return no picture of their own
    }

    string Step(string name, JsonObject a, CancellationToken ct, out byte[] image)
    {
        image = null; a ??= [];
        bool right = Text(a, "button") == "right", risky = Flag(a, "risky"); int times = Flag(a, "double") ? 2 : 1;
        switch (name)
        {
            case "look": return desktop.Look(out image);
            case "open_app": return desktop.Open(Text(a, "name"), ct);
            case "open_url": return desktop.Browse(Text(a, "url"), ct);
            case "switch_window": return desktop.FocusWindow(Text(a, "title"));
            case "window": return Text(a, "action") == "close" ? desktop.Press("alt+f4", risky, ct) : desktop.Window(Text(a, "action"));
            case "click": return desktop.Click(Text(a, "target"), right, times, risky, ct);
            case "click_point": return desktop.ClickPoint(Number(a, "x", 0), Number(a, "y", 0), Text(a, "label"), right, times, risky, ct);
            case "drag": return desktop.Drag(Number(a, "x", 0), Number(a, "y", 0), Number(a, "to_x", 0), Number(a, "to_y", 0), Text(a, "label"), risky, ct);
            case "draw": return desktop.Draw(Text(a, "shape"), Number(a, "x", 0), Number(a, "y", 0), Number(a, "to_x", Number(a, "x", 0)), Number(a, "to_y", Number(a, "y", 0)), Text(a, "label"), Text(a, "target"));
            case "type_text": return desktop.Type(Text(a, "text"), Flag(a, "enter"), risky, ct);
            case "press_keys": return desktop.Press(Text(a, "keys"), risky, ct);
            case "scroll": return desktop.Scroll(Text(a, "direction") == "up" ? "up" : "down", (int)Number(a, "amount", 6), ct);
            case "media": return desktop.Media(Text(a, "action"));
            case "set_volume": return desktop.Volume((int)Number(a, "percent", 50));
            case "save_screenshot": return desktop.SaveScreenshot();
            case "wait": if (ct.WaitHandle.WaitOne((int)(1000 * Math.Clamp(Number(a, "seconds", 1), .2, 8)))) ct.ThrowIfCancellationRequested(); return "Waited.";
        }
        throw new AssistantException("There is no tool called " + name + ".");
    }

    // ---------- reading what the AI sent ----------
    static string Text(JsonObject a, string k) => a[k] is JsonValue v ? v.GetValueKind() == JsonValueKind.String ? (string)v : v.ToJsonString() : "";
    static double Number(JsonObject a, string k, double otherwise) => double.TryParse(Text(a, k), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : otherwise;
    static bool Flag(JsonObject a, string k) => a[k]?.GetValueKind() == JsonValueKind.True;

    // ---------- telling the AI what it has ----------
    static JsonObject P(string type, string about) => new() { ["type"] = type, ["description"] = about };
    static JsonObject Pick(params string[] values) => new() { ["type"] = "STRING", ["enum"] = new JsonArray([.. values.Select(v => (JsonNode)v)]) };
    static JsonObject Risky => P("BOOLEAN", "True when this step sends, posts, buys, deletes, installs or cannot be undone.");
    static JsonObject X(string what = "") => P("NUMBER", what + "0 left to 1000 right");
    static JsonObject Y(string what = "") => P("NUMBER", what + "0 top to 1000 bottom");

    static JsonObject Tool(string name, string about, JsonObject props = null, params string[] required)
    {
        var t = new JsonObject { ["name"] = name, ["description"] = about };
        if (props != null) t["parameters"] = new JsonObject { ["type"] = "OBJECT", ["properties"] = props, ["required"] = new JsonArray([.. required.Select(v => (JsonNode)v)]) };
        return t;
    }

    public static JsonArray Definitions(bool live)
    {
        var all = new JsonArray(
            Tool("look", "See the user's screen: a picture, the numbered controls of the active window, and the other open windows."),
            Tool("open_app", "Open an installed app, a user folder such as downloads, or Windows settings.", new() { ["name"] = P("STRING", "App name") }, "name"),
            Tool("open_url", "Open a web address in the default browser. Use search URLs for searches.", new() { ["url"] = P("STRING", "http or https address") }, "url"),
            Tool("switch_window", "Bring an open window to the front.", new() { ["title"] = P("STRING", "Part of its title") }, "title"),
            Tool("window", "Change the active window.", new() { ["action"] = Pick("minimize", "maximize", "close"), ["risky"] = Risky }, "action"),
            Tool("click", "Click a control in the active window.", new() { ["target"] = P("STRING", "Control id from the latest look, or its exact name"), ["button"] = Pick("left", "right"), ["double"] = P("BOOLEAN", "Double click"), ["risky"] = Risky }, "target", "risky"),
            Tool("click_point", "Click a position on the latest picture.", new() { ["x"] = X(), ["y"] = Y(), ["label"] = P("STRING", "What is there"), ["button"] = Pick("left", "right"), ["double"] = P("BOOLEAN", "Double click"), ["risky"] = Risky }, "x", "y", "label", "risky"),
            Tool("drag", "Press the mouse at one position, move to another and let go. Good for sliders, selections and moving things.", new() { ["x"] = X("From: "), ["y"] = Y("From: "), ["to_x"] = X("To: "), ["to_y"] = Y("To: "), ["label"] = P("STRING", "What is dragged"), ["risky"] = Risky }, "x", "y", "to_x", "to_y", "label", "risky"),
            Tool("draw", "Mark something on the user's screen for them to see, without clicking. circle: around x,y. box: from x,y to to_x,to_y. arrow: from x,y pointing at to_x,to_y. note: a short text at x,y. Several drawings can be on the screen together.", new() { ["shape"] = Pick("circle", "box", "arrow", "note"), ["target"] = P("STRING", "Control id from the latest look, or its exact name. Exact, so always use it for a listed control, and leave out the positions."), ["x"] = X(), ["y"] = Y(), ["to_x"] = X("For box and arrow: "), ["to_y"] = Y("For box and arrow: "), ["label"] = P("STRING", "Short text shown beside it") }, "shape", "label"),
            Tool("type_text", "Type into the focused field. Click the field first if needed.", new() { ["text"] = P("STRING", "Text"), ["enter"] = P("BOOLEAN", "Press Enter afterwards"), ["risky"] = Risky }, "text", "risky"),
            Tool("press_keys", "Press one key or shortcut, such as ctrl+l or alt+tab.", new() { ["keys"] = P("STRING", "Keys joined with +"), ["risky"] = Risky }, "keys", "risky"),
            Tool("scroll", "Scroll the active window.", new() { ["direction"] = Pick("up", "down"), ["amount"] = P("INTEGER", "Wheel steps, 1 to 30") }, "direction"),
            Tool("media", "Control music, video and sound.", new() { ["action"] = Pick("play_pause", "next", "previous", "mute", "volume_up", "volume_down") }, "action"),
            Tool("set_volume", "Set the PC volume.", new() { ["percent"] = P("INTEGER", "0 to 100") }, "percent"),
            Tool("save_screenshot", "Save a picture of the screen in the user's Pictures folder."),
            Tool("wait", "Wait for a page or app to load.", new() { ["seconds"] = P("NUMBER", "Up to 8") }, "seconds"));
        if (live) all.Add(Tool(EndTool, "End this conversation because the user is finished. Say goodbye first."));
        return all;
    }
}
