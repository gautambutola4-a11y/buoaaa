using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Buoaaa.Core;
using Microsoft.Win32;
using NAudio.Wave;

namespace Buoaaa.Voice;

/// <summary>Plays 24 kHz speech as it arrives. Silence plays in between, which echo removal needs.</summary>
public sealed class SpeechPlayer : ISpeechOutput, IWaveProvider, IDisposable
{
    readonly Lock gate = new(); readonly Queue<byte[]> queue = new(); int at; long queued;
    WaveOutEvent output; double level; long lastSound;

    public WaveFormat WaveFormat { get; } = new(24000, 16, 1);
    /// <summary>Loudness of what is playing now, 0 to 1.</summary>
    public double Level => Volatile.Read(ref level);
    /// <summary>True until the last sound has really left the speakers.</summary>
    public bool Playing { get { lock (gate) return queued > 0 || Environment.TickCount64 - lastSound < 160; } }

    public void Start()
    {
        lock (gate) if (output != null) return;
        var o = new WaveOutEvent { DesiredLatency = 120, NumberOfBuffers = 3 };
        try { o.Init(this); o.Play(); }
        catch (NAudio.MmException) { o.Dispose(); throw new AssistantException("I can't find any speakers."); }
        lock (gate) output = o;
    }

    public void Play(byte[] pcm) { if (pcm.Length == 0) return; lock (gate) { queue.Enqueue(pcm); queued += pcm.Length; } }

    /// <summary>Drops everything not yet heard.</summary>
    public void Flush() { lock (gate) { queue.Clear(); at = 0; queued = 0; } }

    public int Read(byte[] buffer, int offset, int count)
    {
        int done = 0;
        lock (gate)
        {
            while (done < count && queue.TryPeek(out var b))
            {
                int n = Math.Min(count - done, b.Length - at);
                Buffer.BlockCopy(b, at, buffer, offset + done, n);
                done += n; at += n; queued -= n;
                if (at == b.Length) { queue.Dequeue(); at = 0; }
            }
            if (done > 0) lastSound = Environment.TickCount64;
        }
        Array.Clear(buffer, offset + done, count - done);
        Volatile.Write(ref level, done == 0 ? 0 : Pcm.Level(buffer.AsSpan(offset, count)));
        return count;
    }

    public void Stop() { Flush(); WaveOutEvent o; lock (gate) { o = output; output = null; } o?.Dispose(); Volatile.Write(ref level, 0); }
    public void Dispose() => Stop();
}

/// <summary>
/// Speaks through Windows, with no internet. Uses the newer Windows voices, which System.Speech cannot reach,
/// and prefers a British male one.
/// </summary>
public sealed class WindowsVoice : IVoice
{
    const string Tokens = @"SOFTWARE\Microsoft\Speech_OneCore\Voices\Tokens";
    readonly Lock gate = new(); dynamic voice; int turn;

    public string Name { get; private set; } = "Windows";
    /// <summary>Where the sound goes in tests, in place of the speakers.</summary>
    public object Output { get; set; }

    static bool Readable(string s) => !Regex.IsMatch(s, @"[^\u0000-\u024F\u2000-\u22FF\u20B9]");

    void Create()
    {
        voice = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice"));
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(Tokens);
            var ids = k?.GetSubKeyNames() ?? [];
            string id = new[] { "enGB_George", "enGB_Ryan", "enUS_Mark", "enUS_David" }.Select(w => ids.FirstOrDefault(i => i.Contains(w))).FirstOrDefault(i => i != null);
            if (id != null)
            {
                dynamic t = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpObjectToken"));
                t.SetId(@"HKEY_LOCAL_MACHINE\" + Tokens + @"\" + id, "", false);
                voice.Voice = t; Name = id;
            }
        }
        catch (Exception e) { Debug.WriteLine("Voice: " + e.Message); } // keep the default voice
        voice.Rate = 1;
        if (Output != null) voice.AudioOutputStream = (dynamic)Output;
    }

    public void Prepare() => Task.Run(() => { lock (gate) if (voice == null) try { Create(); } catch (Exception e) { Debug.WriteLine(e.Message); voice = null; } });

    public Task<bool> Say(string text)
    {
        int mine = Interlocked.Increment(ref turn);
        if (!Readable(text)) return Task.FromResult(true); // no voice for this script; the text is on screen
        return Task.Run(() =>
        {
            lock (gate)
            {
                try
                {
                    if (mine != Volatile.Read(ref turn)) return false;
                    if (voice == null) Create();
                    voice.Speak(text, 1 | 2 | 16); // in the background, dropping anything unfinished, as plain text
                    while (!(bool)voice.WaitUntilDone(40))
                        if (mine != Volatile.Read(ref turn)) { voice.Speak("", 1 | 2); return false; }
                }
                catch (Exception e) { Debug.WriteLine("Speak: " + e.Message); }
                return true;
            }
        });
    }

    public void Hush() => Interlocked.Increment(ref turn);
}

/// <summary>One voice in the user's ElevenLabs account.</summary>
public sealed record ElevenVoiceInfo(string Id, string Name, string About);

/// <summary>ElevenLabs: lifelike speech that starts playing while the rest is still being made.</summary>
public sealed class ElevenLabsClient(ISettingsService settings)
{
    /// <summary>Changed only by tests, to a pretend server on this PC.</summary>
    public string Host { get; set; } = "https://api.elevenlabs.io";
    const string Model = "eleven_flash_v2_5"; // about a tenth of a second, 32 languages including Hindi, half price in credits
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public string Key => settings.Secrets.Get(SecretNames.ElevenLabs);
    public bool Ready => Key.Length > 0 && settings.Current.ElevenVoiceId.Length > 0;

    async Task<JsonNode> Get(string path, string key)
    {
        using var m = new HttpRequestMessage(HttpMethod.Get, Host + path);
        m.Headers.TryAddWithoutValidation("xi-api-key", key);
        HttpResponseMessage r;
        try { r = await http.SendAsync(m).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw new AssistantException("I can't reach ElevenLabs. Check your internet connection."); }
        using (r)
        {
            string body = await r.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (r.IsSuccessStatusCode) return JsonNode.Parse(body);
            throw new AssistantException(Explain(body, (int)r.StatusCode));
        }
    }

    internal static string Explain(string body, int status)
    {
        if (body.Contains("quota", StringComparison.OrdinalIgnoreCase)) return "Your ElevenLabs credits for this month are used up.";
        if (body.Contains("missing_permissions")) return "This ElevenLabs key may not list voices or speak. Make a key with Text to Speech and Voices allowed.";
        if (status is 401 or 403 || body.Contains("invalid_api_key")) return "ElevenLabs didn't accept the key.";
        if (body.Contains("paid", StringComparison.OrdinalIgnoreCase) || status == 402) return "That ElevenLabs voice needs a paid plan. Choose another voice.";
        return "ElevenLabs couldn't do that (" + status + ").";
    }

    /// <summary>The voices this key can use, ready-made ones first.</summary>
    public async Task<List<ElevenVoiceInfo>> Voices(string key)
    {
        var j = await Get("/v2/voices?page_size=100", key).ConfigureAwait(false);
        return [.. j["voices"].AsArray()
            .OrderBy(v => (string)v["category"] == "premade" ? 0 : 1)
            .Select(v => new ElevenVoiceInfo((string)v["voice_id"], (string)v["name"],
                string.Join(", ", new[] { "gender", "accent", "descriptive", "description" }.Select(k => (string)v["labels"]?[k]).Where(x => !string.IsNullOrEmpty(x)).Distinct().Take(3))))];
    }

    /// <summary>Starts one spoken reply. Feed it words as they come.</summary>
    public ElevenStream Speak(Action<byte[]> onSound, CancellationToken ct)
    {
        var s = settings.Current;
        var u = new Uri(Host.Replace("http", "ws") + "/v1/text-to-speech/" + Uri.EscapeDataString(s.ElevenVoiceId) +
            "/stream-input?model_id=" + Model + "&output_format=pcm_24000&auto_mode=true&inactivity_timeout=60");
        return new ElevenStream(u, Key, s.Speed, onSound, ct);
    }
}

/// <summary>One reply being spoken by ElevenLabs over a WebSocket.</summary>
public sealed partial class ElevenStream
{
    readonly Channel<string> words = Channel.CreateUnbounded<string>();
    readonly StringBuilder waiting = new();
    /// <summary>Finishes when all sound has arrived; fails with a readable message when ElevenLabs refuses.</summary>
    public Task Done { get; }
    public bool HasSound { get; private set; }

    internal ElevenStream(Uri uri, string key, double speed, Action<byte[]> onSound, CancellationToken ct) => Done = Task.Run(() => Work(uri, key, speed, onSound, ct));

    [GeneratedRegex(@"[.!?…,;:।—]\s*$")] private static partial Regex Pause();

    /// <summary>Collects words into phrases, because whole phrases sound far more natural than single words.</summary>
    public void Add(string text)
    {
        waiting.Append(text);
        if (waiting.Length > 90 || (waiting.Length > 12 && Pause().IsMatch(waiting.ToString()))) Send();
    }

    void Send() { string s = waiting.ToString().Trim(); waiting.Clear(); if (s.Length > 0) words.Writer.TryWrite(s + " "); }
    public void End() { Send(); words.Writer.TryComplete(); }

    async Task Work(Uri uri, string key, double speed, Action<byte[]> onSound, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("xi-api-key", key);
        ws.Options.CollectHttpResponseDetails = true;
        try { await ws.ConnectAsync(uri, stop.Token).ConfigureAwait(false); }
        catch (WebSocketException) { throw new AssistantException(ws.HttpStatusCode == 0 ? "I can't reach ElevenLabs." : ElevenLabsClient.Explain("", (int)ws.HttpStatusCode)); }

        Task Say(JsonObject o) => ws.SendAsync(Encoding.UTF8.GetBytes(o.ToJsonString()), WebSocketMessageType.Text, true, stop.Token);
        await Say(new JsonObject { ["text"] = " ", ["voice_settings"] = new JsonObject { ["stability"] = .5, ["similarity_boost"] = .8, ["speed"] = speed } }).ConfigureAwait(false);
        var sending = Task.Run(async () =>
        {
            await foreach (string s in words.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false)) await Say(new JsonObject { ["text"] = s }).ConfigureAwait(false);
            await Say(new JsonObject { ["text"] = "" }).ConfigureAwait(false);
        }, stop.Token);
        try
        {
            var buffer = new byte[1 << 16];
            while (true)
            {
                var ms = new MemoryStream(); WebSocketReceiveResult r;
                do { r = await ws.ReceiveAsync(buffer, stop.Token).ConfigureAwait(false); ms.Write(buffer, 0, r.Count); } while (!r.EndOfMessage);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    if (r.CloseStatus != WebSocketCloseStatus.NormalClosure) throw new AssistantException(ElevenLabsClient.Explain(r.CloseStatusDescription ?? "", (int)(r.CloseStatus ?? 0)));
                    return;
                }
                var j = JsonNode.Parse(ms.ToArray());
                if (j["error"] != null) throw new AssistantException(ElevenLabsClient.Explain(j.ToJsonString(), (int?)j["code"] ?? 0));
                if (j["audio"]?.GetValueKind() == JsonValueKind.String && (string)j["audio"] is { Length: > 0 } sound) { HasSound = true; onSound(Convert.FromBase64String(sound)); }
                if (j["isFinal"]?.GetValueKind() == JsonValueKind.True) return;
            }
        }
        catch (WebSocketException) { ct.ThrowIfCancellationRequested(); throw new AssistantException("The connection to ElevenLabs was lost."); }
        finally { stop.Cancel(); try { await sending.ConfigureAwait(false); } catch (Exception e) { Debug.WriteLine("ElevenLabs: " + e.Message); } }
    }
}

/// <summary>Reads whole answers with ElevenLabs, and with the Windows voice when that is not possible.</summary>
public sealed class ElevenVoice(ElevenLabsClient client, SpeechPlayer player, IVoice backup) : IVoice
{
    CancellationTokenSource now;
    public string Name => "ElevenLabs";
    /// <summary>Why the backup voice had to step in.</summary>
    public event Action<string> Problem;

    public async Task<bool> Say(string text)
    {
        var mine = new CancellationTokenSource(); Interlocked.Exchange(ref now, mine)?.Cancel();
        backup.Hush();
        if (!client.Ready) return await backup.Say(text);
        ElevenStream s = null;
        try
        {
            await Task.Run(player.Start);
            s = client.Speak(player.Play, mine.Token);
            s.Add(text); s.End();
            await s.Done.WaitAsync(mine.Token);
            while (player.Playing) await Task.Delay(40, mine.Token);
            return true;
        }
        catch (OperationCanceledException) { player.Flush(); return false; }
        catch (AssistantException e)
        {
            Problem?.Invoke(e.Message);
            return s is { HasSound: true } || await backup.Say(text);
        }
    }

    public void Hush() { Interlocked.Exchange(ref now, null)?.Cancel(); player.Flush(); backup.Hush(); }
}
