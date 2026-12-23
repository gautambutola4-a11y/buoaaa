namespace Buoaaa.Core;

/// <summary>Whose voice reads the answers.</summary>
public enum VoiceKind { Gemini, ElevenLabs, Windows }

/// <summary>Your choices. API keys are not in here; they live in Windows Credential Manager.</summary>
public sealed class AppSettings
{
    public const string DefaultModel = "gemini-3.5-flash-lite", DefaultGeminiVoice = "Charon";

    public string Model { get; set; } = DefaultModel;
    public bool SpeakReplies { get; set; } = true;
    public Permission Permission { get; set; } = Permission.AskRisky;
    public bool AlwaysListen { get; set; } = true;
    public string CallMe { get; set; } = "sir";
    public double? X { get; set; }
    public double? Y { get; set; }

    /// <summary>Talk naturally, with interruptions, over a live connection.</summary>
    public bool Live { get; set; } = true;
    /// <summary>Let the AI see the screen while a live talk is on.</summary>
    public bool ShareScreen { get; set; } = true;
    /// <summary>Seconds of quiet after which a live talk ends.</summary>
    public int LiveQuietSeconds { get; set; } = 12;

    public VoiceKind Voice { get; set; } = VoiceKind.Gemini;
    public string GeminiVoice { get; set; } = DefaultGeminiVoice;
    public string ElevenVoiceId { get; set; } = "";
    public string ElevenVoiceName { get; set; } = "";
    public double Speed { get; set; } = 1;

    /// <summary>Repairs values that a damaged or hand-edited file may hold.</summary>
    public void Tidy()
    {
        if (string.IsNullOrWhiteSpace(Model)) Model = DefaultModel;
        if (string.IsNullOrWhiteSpace(GeminiVoice)) GeminiVoice = DefaultGeminiVoice;
        CallMe ??= ""; ElevenVoiceId ??= ""; ElevenVoiceName ??= "";
        LiveQuietSeconds = Math.Clamp(LiveQuietSeconds, 5, 60);
        Speed = Math.Clamp(Speed, .7, 1.2);
        if (!Enum.IsDefined(Permission)) Permission = Permission.AskRisky;
        if (!Enum.IsDefined(Voice)) Voice = VoiceKind.Gemini;
    }
}

/// <summary>Keeps API keys safe. An empty string means "no key".</summary>
public interface ISecretStore
{
    string Get(string name);
    void Set(string name, string value);
}

public static class SecretNames { public const string Gemini = "Gemini", ElevenLabs = "ElevenLabs"; }

public interface ISettingsService
{
    AppSettings Current { get; }
    ISecretStore Secrets { get; }
    string GeminiKey { get; }
    bool HasKey { get; }
    void Save();
}
