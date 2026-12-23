using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Buoaaa.Core;

namespace Buoaaa.AI;

public enum LiveProblem { Offline, Quota, BadKey, Unavailable }

/// <summary>A live connection could not be made or was lost.</summary>
public sealed class LiveException(LiveProblem kind, string message) : AssistantException(message) { public LiveProblem Kind => kind; }

public sealed record LiveCall(string Id, string Name, JsonObject Args);

/// <summary>What arrives during a live talk. Called one at a time from the connection's own thread; must return quickly.</summary>
public interface ILiveListener
{
    void Sound(byte[] pcm24k);
    void Transcript(bool fromUser, string text);
    /// <summary>The user started talking over the assistant.</summary>
    void Interrupted();
    void TurnComplete();
    void Call(LiveCall call);
    void CallsCancelled(IReadOnlyList<string> ids);
    /// <summary>A web page the answer is based on.</summary>
    void Source(string title, string url);
}

/// <summary>One WebSocket conversation with a Gemini live model: sound and pictures in, speech and tool calls out.</summary>
public sealed class LiveSession : IAsyncDisposable
{
    public const string DefaultHost = "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";

    readonly ClientWebSocket ws = new(); readonly CancellationTokenSource life = new();
    readonly Channel<byte[]> outbox = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly ILiveListener listener; Task receiving, sending; int waiting;

    public string Model { get; }
    /// <summary>Lets a later connection continue this talk.</summary>
    public string ResumeHandle { get; private set; }
    /// <summary>The server will close soon; reconnect at a quiet moment.</summary>
    public bool Leaving { get; private set; }
    /// <summary>Finishes when the connection ends; holds the reason when it was not us.</summary>
    public Task Ended => receiving;
    public int TotalTokens { get; private set; }

    LiveSession(string model, ILiveListener l) { Model = model; listener = l; }

    /// <summary>Connects and waits until the model is ready to listen.</summary>
    public static async Task<LiveSession> Open(string host, string model, string key, string instructions, string voice, string resume, ILiveListener listener, CancellationToken ct)
    {
        var s = new LiveSession(model, listener);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(9000);
            s.ws.Options.SetRequestHeader("x-goog-api-key", key); // a header, so the key never shows up in an address
            s.ws.Options.CollectHttpResponseDetails = true;
            try { await s.ws.ConnectAsync(new Uri(host), limit.Token).ConfigureAwait(false); }
            catch (WebSocketException)
            {
                int code = (int)s.ws.HttpStatusCode;
                throw code is 401 or 403 ? Problem("API key", code) : code == 429 ? Problem("quota", code) : new LiveException(LiveProblem.Offline, "I can't reach the AI. Check your internet connection.");
            }
            s.sending = Task.Run(s.Send); s.receiving = Task.Run(s.Receive);
            s.Put(Setup(model, instructions, voice, resume));
            await Task.WhenAny(s.ready.Task, s.receiving).WaitAsync(limit.Token).ConfigureAwait(false);
            if (!s.ready.Task.IsCompleted) await s.receiving.ConfigureAwait(false); // throws the reason
            await s.ready.Task.ConfigureAwait(false);
            return s;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { await s.DisposeAsync(); throw new LiveException(LiveProblem.Unavailable, "The live AI took too long to answer."); }
        catch { await s.DisposeAsync(); throw; }
    }

    static JsonObject Setup(string model, string instructions, string voice, string resume)
    {
        var tools = new JsonArray(new JsonObject { ["functionDeclarations"] = Toolbox.Definitions(true) });
        if (model == "gemini-live-1") tools.Add(new JsonObject { ["googleSearch"] = new JsonObject() }); // the only free live model that may search
        var resumption = new JsonObject(); if (resume != null) resumption["handle"] = resume;
        return new JsonObject { ["setup"] = new JsonObject {
            ["model"] = "models/" + model,
            ["generationConfig"] = new JsonObject {
                ["responseModalities"] = new JsonArray("AUDIO"),
                ["speechConfig"] = new JsonObject { ["languageCode"] = "en-GB", ["voiceConfig"] = new JsonObject { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = voice } } } },
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = instructions }) },
            ["tools"] = tools,
            ["realtimeInputConfig"] = new JsonObject { ["automaticActivityDetection"] = new JsonObject { ["prefixPaddingMs"] = 200, ["silenceDurationMs"] = 550 } },
            ["sessionResumption"] = resumption,
            ["contextWindowCompression"] = new JsonObject { ["triggerTokens"] = "32000", ["slidingWindow"] = new JsonObject { ["targetTokens"] = "12000" } },
            ["inputAudioTranscription"] = new JsonObject(), ["outputAudioTranscription"] = new JsonObject() } };
    }

    // ---------- sending ----------
    void Put(JsonObject o) { if (outbox.Writer.TryWrite(Encoding.UTF8.GetBytes(o.ToJsonString()))) Interlocked.Increment(ref waiting); }
    static JsonObject Blob(string mime, byte[] data) => new() { ["mimeType"] = mime, ["data"] = Convert.ToBase64String(data) };

    public void SendSound(byte[] pcm16k) => Put(new JsonObject { ["realtimeInput"] = new JsonObject { ["audio"] = Blob("audio/pcm;rate=16000", pcm16k) } });
    public void SendText(string text) => Put(new JsonObject { ["realtimeInput"] = new JsonObject { ["text"] = text } });

    /// <summary>Sends a picture unless earlier ones are still stuck in a slow connection.</summary>
    public bool SendPicture(byte[] jpeg)
    {
        if (Volatile.Read(ref waiting) > 12) return false;
        Put(new JsonObject { ["realtimeInput"] = new JsonObject { ["video"] = Blob("image/jpeg", jpeg) } });
        return true;
    }

    /// <summary>Sends the result of a tool. A picture of the screen travels inside the answer, so the AI knows what it belongs to.</summary>
    public void Answer(LiveCall call, JsonObject response, byte[] jpeg = null)
    {
        var f = new JsonObject { ["id"] = call.Id, ["name"] = call.Name, ["response"] = response };
        if (jpeg != null) f["parts"] = new JsonArray(new JsonObject { ["inlineData"] = Blob("image/jpeg", jpeg) });
        Put(new JsonObject { ["toolResponse"] = new JsonObject { ["functionResponses"] = new JsonArray(f) } });
    }

    async Task Send()
    {
        try
        {
            await foreach (var m in outbox.Reader.ReadAllAsync(life.Token).ConfigureAwait(false))
            {
                await ws.SendAsync(m, WebSocketMessageType.Text, true, life.Token).ConfigureAwait(false);
                Interlocked.Decrement(ref waiting);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException) { } // the receiving side reports why
    }

    // ---------- receiving ----------
    async Task Receive()
    {
        var buffer = new byte[1 << 16];
        try
        {
            while (true)
            {
                var ms = new MemoryStream(); WebSocketReceiveResult r;
                do { r = await ws.ReceiveAsync(buffer, life.Token).ConfigureAwait(false); ms.Write(buffer, 0, r.Count); } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    if (life.IsCancellationRequested) return;
                    throw Problem(r.CloseStatusDescription ?? "", (int)(r.CloseStatus ?? 0));
                }
                Handle(JsonNode.Parse(ms.ToArray()).AsObject());
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { if (!life.IsCancellationRequested) throw new LiveException(LiveProblem.Offline, "The live connection was lost."); }
    }

    void Handle(JsonObject m)
    {
        if (m["setupComplete"] != null) ready.TrySetResult();
        if (m["usageMetadata"]?["totalTokenCount"] is { } tokens) TotalTokens = (int)tokens;
        if (m["goAway"] != null) Leaving = true;
        if (m["sessionResumptionUpdate"] is JsonObject u && u["resumable"]?.GetValueKind() == JsonValueKind.True && (string)u["newHandle"] is { Length: > 0 } h) ResumeHandle = h;
        if (m["serverContent"] is JsonObject c)
        {
            if (True(c, "interrupted")) listener.Interrupted();
            if ((string)(c["inputTranscription"]?["text"]) is { Length: > 0 } said) listener.Transcript(true, said);
            if ((string)(c["outputTranscription"]?["text"]) is { Length: > 0 } reply) listener.Transcript(false, reply);
            foreach (var p in c["modelTurn"]?["parts"] as JsonArray ?? [])
                if (p["inlineData"] is JsonObject d && ((string)d["mimeType"])?.StartsWith("audio/") == true) listener.Sound(Convert.FromBase64String((string)d["data"]));
            foreach (var g in c["groundingMetadata"]?["groundingChunks"] as JsonArray ?? [])
                if (g["web"] is JsonObject w && (string)w["uri"] is { } url) listener.Source((string)w["title"] ?? url, url);
            if (True(c, "turnComplete")) listener.TurnComplete();
        }
        if (m["toolCall"]?["functionCalls"] is JsonArray calls)
            foreach (var f in calls) listener.Call(new LiveCall((string)f["id"], (string)f["name"], f["args"]?.DeepClone() as JsonObject ?? []));
        if (m["toolCallCancellation"]?["ids"] is JsonArray ids) listener.CallsCancelled([.. ids.Select(i => (string)i)]);
    }

    static bool True(JsonObject o, string k) => o[k]?.GetValueKind() == JsonValueKind.True;

    static LiveException Problem(string reason, int code)
    {
        Debug.WriteLine("Live closed: " + code + " " + reason);
        if (reason.Contains("quota", StringComparison.OrdinalIgnoreCase) || reason.Contains("rate limit", StringComparison.OrdinalIgnoreCase)) return new(LiveProblem.Quota, "The free live limit is used up for now.");
        if (reason.Contains("API key", StringComparison.OrdinalIgnoreCase) || code is 401 or 403) return new(LiveProblem.BadKey, "Gemini didn't accept the key. Check it in Settings.");
        return new(LiveProblem.Unavailable, "The live AI stopped (" + code + (reason.Length > 0 ? ": " + (reason.Length > 120 ? reason[..120] : reason) : "") + ").");
    }

    public async ValueTask DisposeAsync()
    {
        outbox.Writer.TryComplete();
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var limit = new CancellationTokenSource(800);
                if (sending != null) await Task.WhenAny(sending, Task.Delay(400)).ConfigureAwait(false);
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) { Debug.WriteLine("Live close: " + e.Message); }
        life.Cancel();
        try { if (receiving != null) await receiving.ConfigureAwait(false); } catch (AssistantException) { }
        ws.Dispose();
    }
}
