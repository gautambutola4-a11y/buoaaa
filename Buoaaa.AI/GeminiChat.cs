using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Buoaaa.Automation;
using Buoaaa.Core;

namespace Buoaaa.AI;

/// <summary>Request and answer, one at a time: used for typed requests and whenever a live talk is not possible.</summary>
public sealed partial class GeminiChat(DesktopController desktop, Toolbox tools, ISettingsService settings)
{
    const int MaxSteps = 30, RememberTurns = 6, Patience = 1300;
    const string Backup = "gemini-3.1-flash-lite";

    /// <summary>Changed only by tests, to a pretend server on this PC.</summary>
    public string Host { get; set; } = "https://generativelanguage.googleapis.com/v1beta/models/";
    /// <summary>Told about every request: model, status, milliseconds, bytes sent.</summary>
    public Action<string, int, long, int> Trace { get; set; }

    readonly HttpClient http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromSeconds(45) };
    readonly List<List<JsonObject>> turns = [];

    [GeneratedRegex(@"^\W*ignore\W*$", RegexOptions.IgnoreCase)] private static partial Regex IgnoreMark();
    /// <summary>True when the AI decided the sound was not meant for it.</summary>
    public static bool Ignored(string answer) => IgnoreMark().IsMatch(answer);

    public Task<string> Ask(string text, CancellationToken ct) => Run(new JsonObject { ["text"] = text }, ct);
    public Task<string> Ask(byte[] wav, CancellationToken ct) => Run(Inline("audio/wav", wav), ct);

    /// <summary>Opens the connection while the user is still talking, so the first answer comes sooner.</summary>
    public async void WarmUp()
    {
        if (!settings.HasKey) return;
        try { (await http.GetAsync(Host, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false)).Dispose(); }
        catch (Exception e) { Debug.WriteLine("Warm up: " + e.Message); }
    }

    static JsonObject Inline(string mime, byte[] data) => new() { ["inlineData"] = new JsonObject { ["mimeType"] = mime, ["data"] = Convert.ToBase64String(data) } };
    static JsonObject User(IEnumerable<JsonObject> parts) => new() { ["role"] = "user", ["parts"] = new JsonArray([.. parts]) };

    async Task<string> Run(JsonObject request, CancellationToken ct)
    {
        var turn = new List<JsonObject> { User([request]) };
        bool retried = false;
        for (int step = 0; step < MaxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            var reply = await Send(turn, ct).ConfigureAwait(false);

            var content = (reply["candidates"] as JsonArray)?.FirstOrDefault()?["content"] as JsonObject;
            var parts = (content?["parts"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (parts.Count == 0)
            {
                if (!retried) { retried = true; continue; }
                throw new AssistantException("The AI gave an empty answer. Try saying it another way.");
            }
            turn.Add((JsonObject)content.DeepClone()); // kept exactly as received: it carries Gemini's thought signatures

            var calls = parts.Select(p => p["functionCall"]).OfType<JsonObject>().ToList();
            if (calls.Count == 0)
            {
                string answer = string.Concat(parts.Where(p => p["thought"]?.GetValueKind() != JsonValueKind.True).Select(p => (string)p["text"])).Trim();
                if (Ignored(answer)) return answer; // not part of the conversation
                DropImages(turn);
                turns.Add(turn);
                if (turns.Count > RememberTurns) turns.RemoveAt(0);
                return answer;
            }

            var answers = new List<JsonObject>(); byte[] image = null; JsonObject last = null; bool failed = false;
            foreach (var call in calls)
            {
                ct.ThrowIfCancellationRequested();
                string name = (string)call["name"], result;
                if (failed) result = "Skipped because the step before it failed.";
                else
                {
                    try { result = tools.Run(name, call["args"] as JsonObject, ct, out byte[] img); image = img ?? image; }
                    catch (DeclinedException) { throw; }
                    catch (AssistantException e) { failed = true; result = "Failed: " + e.Message; }
                }
                last = new JsonObject { ["result"] = result };
                var response = new JsonObject { ["name"] = name, ["response"] = last };
                if (call["id"] != null) response["id"] = (string)call["id"];
                answers.Add(new JsonObject { ["functionResponse"] = response });
            }
            // Showing the result now saves a whole trip to the AI and back.
            if (!failed && image == null && calls.Any(c => Toolbox.Changes((string)c["name"])))
            {
                try { last["screen_now"] = desktop.Look(out image); }
                catch (AssistantException) { } // it can still ask to look
            }
            if (image != null) { DropImages(turn); answers.Add(Inline("image/jpeg", image)); }
            turn.Add(User(answers));
        }
        throw new AssistantException("That took too many steps, so I stopped. Try a smaller request.");
    }

    /// <summary>Only the newest picture is useful; older ones cost time and quota.</summary>
    static void DropImages(List<JsonObject> turn)
    {
        foreach (var parts in turn.Select(c => c["parts"]).OfType<JsonArray>())
            for (int i = parts.Count - 1; i >= 0; i--)
                if (((string)parts[i]?["inlineData"]?["mimeType"])?.StartsWith("image/") == true) parts.RemoveAt(i);
    }

    // ---------- network ----------
    async Task<JsonObject> Send(List<JsonObject> turn, CancellationToken ct)
    {
        string body = new JsonObject {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = Prompts.Build(settings.Current, false) }) },
            ["contents"] = new JsonArray([.. turns.SelectMany(t => t).Concat(turn).Select(c => c.DeepClone())]),
            ["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = Toolbox.Definitions(false) }),
            ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = 2048, ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "minimal" } } }.ToJsonString();

        // The free models are sometimes slow to start. When the first has not answered soon, or can't,
        // the second is asked as well, then the first once more, and the first good answer wins.
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AssistantException last = null; string key = settings.GeminiKey, model = settings.Current.Model;
        var spare = new Queue<string>([Backup, model]);
        var running = new List<Task<(int Status, string Body)>> { Post(model, body, key, race.Token) };
        while (running.Count > 0)
        {
            var waitFor = running.Cast<Task>().ToList();
            if (spare.Count > 0) waitFor.Add(Task.Delay(Patience, race.Token));
            var ended = await Task.WhenAny(waitFor).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (ended is not Task<(int Status, string Body)> reply) { running.Add(Post(spare.Dequeue(), body, key, race.Token)); continue; }

            running.Remove(reply);
            if (reply.IsFaulted) { last = reply.Exception.InnerException as AssistantException ?? new AssistantException(reply.Exception.InnerException.Message); continue; }
            var (status, text) = reply.Result;
            if (status == 200) { race.Cancel(); return JsonNode.Parse(text).AsObject(); }
            if (last == null || status != 400) last = Explain(status, text);
            // Busy, out of quota or retired: the other free model may still answer.
            if ((status is 429 or 404 or >= 500) && spare.Count == 2) { spare.Clear(); running.Add(Post(Backup, body, key, race.Token)); }
        }
        throw last;
    }

    async Task<(int, string)> Post(string model, string body, string key, CancellationToken ct)
    {
        using var m = new HttpRequestMessage(HttpMethod.Post, Host + Uri.EscapeDataString(model) + ":generateContent") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        m.Headers.TryAddWithoutValidation("x-goog-api-key", key);
        try
        {
            var took = Stopwatch.StartNew();
            using var r = await http.SendAsync(m, ct).ConfigureAwait(false);
            string answer = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Trace?.Invoke(model, (int)r.StatusCode, took.ElapsedMilliseconds, body.Length);
            return ((int)r.StatusCode, answer);
        }
        catch (HttpRequestException) { throw new AssistantException("I can't reach the AI. Check your internet connection."); }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new AssistantException("The AI took too long to answer. Try again.");
        }
    }

    static AssistantException Explain(int status, string body)
    {
        string msg = "";
        try { msg = (string)JsonNode.Parse(body)["error"]["message"] ?? ""; } catch (Exception e) when (e is JsonException or NullReferenceException or InvalidOperationException) { }
        if (status == 429) return new("You've reached Gemini's free limit for now. Wait a minute and try again.");
        if (status is 401 or 403 || msg.Contains("API key", StringComparison.OrdinalIgnoreCase)) return new("Gemini didn't accept the key. Check it in Settings.");
        if (status >= 500) return new("Gemini is busy right now. Try again in a moment.");
        return new("Gemini couldn't do that: " + (msg.Length > 200 ? msg[..200] : msg));
    }

    /// <summary>Checks a key with one tiny request. Returns null when it works.</summary>
    public async Task<string> TestKey(string key)
    {
        string body = new JsonObject { ["contents"] = new JsonArray(User([new JsonObject { ["text"] = "Say OK" }])) }.ToJsonString();
        try
        {
            var (status, text) = await Post(settings.Current.Model, body, key, CancellationToken.None).ConfigureAwait(false);
            return status == 200 ? null : Explain(status, text).Message;
        }
        catch (AssistantException e) { return e.Message; }
    }
}
