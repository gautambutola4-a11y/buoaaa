using System.Collections.ObjectModel;
using Buoaaa.AI;
using Buoaaa.App.Services;
using Buoaaa.Automation;
using Buoaaa.Core;
using Buoaaa.Data;
using Buoaaa.Voice;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Buoaaa.App.ViewModels;

public sealed record Option(string Id, string Name);

/// <summary>Reads and changes settings. Every change is saved at once.</summary>
public sealed partial class SettingsViewModel(ISettingsService settings, Assistant assistant, GeminiChat chat, ElevenLabsClient eleven, VoiceService voice) : ObservableObject
{
    AppSettings S => settings.Current;
    void Store() { assistant.Save(); assistant.SettingsChanged(); }
    void Set<T>(T now, T value, Action<T> put, string name) { if (Equals(now, value)) return; put(value); Store(); OnPropertyChanged(name); }

    // ---------- Gemini ----------
    [ObservableProperty] public partial string GeminiMessage { get; set; } = "";
    [ObservableProperty] public partial bool Checking { get; set; }
    public bool HasGeminiKey => settings.HasKey;

    /// <summary>Checks the key with Google and stores it only when it works.</summary>
    public async Task SaveGemini(string key)
    {
        key = key.Trim();
        if (key.Length == 0) { settings.Secrets.Set(SecretNames.Gemini, ""); GeminiMessage = "Key removed. Quick commands still work."; assistant.SettingsChanged(); return; }
        Checking = true; GeminiMessage = "Checking the key…";
        string problem = await chat.TestKey(key);
        if (problem == null) { settings.Secrets.Set(SecretNames.Gemini, key); GeminiMessage = "The key works. You can ask for anything now."; assistant.SettingsChanged(); }
        else GeminiMessage = problem + " The key was not saved.";
        Checking = false;
    }

    // ---------- voice ----------
    public bool VoiceGemini { get => S.Voice == VoiceKind.Gemini; set { if (value) SetVoice(VoiceKind.Gemini); } }
    public bool VoiceEleven { get => S.Voice == VoiceKind.ElevenLabs; set { if (value) SetVoice(VoiceKind.ElevenLabs); } }
    public bool VoiceWindows { get => S.Voice == VoiceKind.Windows; set { if (value) SetVoice(VoiceKind.Windows); } }

    void SetVoice(VoiceKind k)
    {
        S.Voice = k; Store();
        OnPropertyChanged(nameof(VoiceGemini)); OnPropertyChanged(nameof(VoiceEleven)); OnPropertyChanged(nameof(VoiceWindows));
        if (k == VoiceKind.ElevenLabs && ElevenVoices.Count == 0) _ = LoadEleven();
    }

    public IReadOnlyList<Option> GeminiVoices { get; } = [
        new("Charon", "Charon, calm and informed"), new("Orus", "Orus, firm"), new("Iapetus", "Iapetus, clear"), new("Algieba", "Algieba, smooth"),
        new("Rasalgethi", "Rasalgethi, informative"), new("Gacrux", "Gacrux, mature"), new("Algenib", "Algenib, gravelly"), new("Achird", "Achird, friendly"),
        new("Puck", "Puck, upbeat"), new("Kore", "Kore, firm"), new("Aoede", "Aoede, breezy"), new("Leda", "Leda, youthful"), new("Sulafat", "Sulafat, warm"), new("Zephyr", "Zephyr, bright") ];
    public string GeminiVoice { get => S.GeminiVoice; set => Set(S.GeminiVoice, value, v => S.GeminiVoice = v, nameof(GeminiVoice)); }

    public ObservableCollection<Option> ElevenVoices { get; } = [];
    [ObservableProperty] public partial string ElevenMessage { get; set; } = "";
    public bool HasElevenKey => eleven.Key.Length > 0;
    public string ElevenVoice
    {
        get => S.ElevenVoiceId;
        set { if (value == null || value == S.ElevenVoiceId) return; S.ElevenVoiceId = value; S.ElevenVoiceName = ElevenVoices.FirstOrDefault(v => v.Id == value)?.Name ?? ""; Store(); OnPropertyChanged(); }
    }
    public double Speed { get => S.Speed; set { value = Math.Round(value, 2); Set(S.Speed, value, v => S.Speed = v, nameof(Speed)); OnPropertyChanged(nameof(SpeedText)); } }
    public string SpeedText => S.Speed.ToString("0.00") + "×";

    public async Task SaveEleven(string key)
    {
        key = key.Trim();
        if (key.Length == 0) { settings.Secrets.Set(SecretNames.ElevenLabs, ""); ElevenVoices.Clear(); ElevenMessage = "Key removed."; OnPropertyChanged(nameof(HasElevenKey)); return; }
        Checking = true; ElevenMessage = "Checking the key…";
        try
        {
            var all = await eleven.Voices(key);
            settings.Secrets.Set(SecretNames.ElevenLabs, key); OnPropertyChanged(nameof(HasElevenKey));
            Fill(all);
            SetVoice(VoiceKind.ElevenLabs);
            ElevenMessage = all.Count == 0 ? "The key works, but this account has no voices yet." : "The key works. ElevenLabs now speaks for me.";
        }
        catch (AssistantException e) { ElevenMessage = e.Message + " The key was not saved."; }
        Checking = false;
    }

    /// <summary>Fills the voice list when a key is already stored.</summary>
    public async Task LoadEleven()
    {
        if (!HasElevenKey) return;
        try { Fill(await eleven.Voices(eleven.Key)); } catch (AssistantException e) { ElevenMessage = e.Message; }
    }

    void Fill(List<ElevenVoiceInfo> all)
    {
        string chosen = S.ElevenVoiceId;
        ElevenVoices.Clear();
        foreach (var v in all) ElevenVoices.Add(new Option(v.Id, v.About.Length > 0 && !v.Name.Contains(" - ") ? v.Name + ", " + v.About : v.Name));
        // A calm British man suits the manner best; otherwise the first voice.
        if (all.All(v => v.Id != chosen))
            chosen = (all.FirstOrDefault(v => v.About.Contains("british", StringComparison.OrdinalIgnoreCase) && v.About.StartsWith("male", StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault())?.Id ?? "";
        S.ElevenVoiceId = ""; ElevenVoice = chosen; OnPropertyChanged(nameof(ElevenVoice));
    }

    /// <summary>Says one sentence with the ElevenLabs or Windows voice.</summary>
    [RelayCommand] void TryVoice() => _ = voice.Say("Good day. All systems are ready, and so am I.");

    // ---------- live ----------
    public bool Live { get => S.Live; set => Set(S.Live, value, v => S.Live = v, nameof(Live)); }
    public bool ShareScreen { get => S.ShareScreen; set => Set(S.ShareScreen, value, v => S.ShareScreen = v, nameof(ShareScreen)); }

    // ---------- permission ----------
    public bool AllowAll { get => S.Permission == Permission.Always; set { if (value) { S.Permission = Permission.Always; Store(); } } }
    public bool AskRisky { get => S.Permission == Permission.AskRisky; set { if (value) { S.Permission = Permission.AskRisky; Store(); } } }
    public bool AskAll { get => S.Permission == Permission.AskAll; set { if (value) { S.Permission = Permission.AskAll; Store(); } } }

    // ---------- behaviour ----------
    public bool AlwaysListen { get => S.AlwaysListen; set => Set(S.AlwaysListen, value, v => S.AlwaysListen = v, nameof(AlwaysListen)); }
    public bool SpeakReplies { get => S.SpeakReplies; set => Set(S.SpeakReplies, value, v => S.SpeakReplies = v, nameof(SpeakReplies)); }
    public string CallMe { get => S.CallMe; set => Set(S.CallMe, (value ?? "").Trim(), v => S.CallMe = v, nameof(CallMe)); }
    public bool StartWithWindows { get => SettingsService.StartWithWindows; set { SettingsService.StartWithWindows = value; OnPropertyChanged(); } }
    public string Keys => (assistant.HotkeyText == null ? "Another app is using Ctrl + Space, so click the icon to talk." : assistant.HotkeyText + " to talk or type") + "\nEsc to stop";

    [RelayCommand] void GetGeminiKey() => ApplicationLauncher.OpenLink("https://aistudio.google.com/apikey");
    [RelayCommand] void GetElevenKey() => ApplicationLauncher.OpenLink("https://elevenlabs.io/app/settings/api-keys");
}
