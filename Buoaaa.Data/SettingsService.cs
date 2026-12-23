using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Buoaaa.Core;
using Microsoft.Win32;

namespace Buoaaa.Data;

/// <summary>API keys in Windows Credential Manager, where Windows encrypts them for this account.</summary>
public sealed class CredentialStore : ISecretStore
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct CREDENTIAL
    {
        public uint Flags, Type; public string TargetName, Comment; public long LastWritten;
        public uint BlobSize; public IntPtr Blob; public uint Persist, AttributeCount; public IntPtr Attributes;
        public string TargetAlias, UserName;
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredWriteW(ref CREDENTIAL c, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredReadW(string target, uint type, uint flags, out IntPtr c);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr c);

    readonly string prefix;
    readonly Dictionary<string, string> cache = [];

    public CredentialStore(string prefix = AppInfo.Name) => this.prefix = prefix + "/";

    public string Get(string name)
    {
        lock (cache)
        {
            if (cache.TryGetValue(name, out string known)) return known;
            string value = "";
            if (CredReadW(prefix + name, 1, 0, out IntPtr p))
            {
                try { var c = Marshal.PtrToStructure<CREDENTIAL>(p); if (c.BlobSize > 0) value = Marshal.PtrToStringUni(c.Blob, (int)c.BlobSize / 2); }
                finally { CredFree(p); }
            }
            return cache[name] = value;
        }
    }

    public void Set(string name, string value)
    {
        value = (value ?? "").Trim();
        lock (cache)
        {
            if (value.Length == 0) CredDeleteW(prefix + name, 1, 0);
            else
            {
                IntPtr blob = Marshal.StringToCoTaskMemUni(value);
                try
                {
                    var c = new CREDENTIAL { Type = 1, TargetName = prefix + name, UserName = AppInfo.Name, Persist = 2, Blob = blob, BlobSize = (uint)value.Length * 2 };
                    if (!CredWriteW(ref c, 0)) throw new AssistantException("Windows couldn't store the key (error " + Marshal.GetLastWin32Error() + ").");
                }
                finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
            }
            cache[name] = value;
        }
    }
}

/// <summary>Keeps keys only in memory. Used by the tests.</summary>
public sealed class MemorySecrets : ISecretStore
{
    readonly Dictionary<string, string> all = [];
    public string Get(string name) => all.GetValueOrDefault(name, "");
    public void Set(string name, string value) => all[name] = (value ?? "").Trim();
}

/// <summary>Loads and saves settings.json in the app's own data folder.</summary>
public sealed class SettingsService : ISettingsService
{
    static readonly JsonSerializerOptions json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public AppSettings Current { get; private set; } = new();
    public ISecretStore Secrets { get; }
    public string Folder { get; }
    public string GeminiKey => Secrets.Get(SecretNames.Gemini);
    public bool HasKey => GeminiKey.Length > 0;
    string FilePath => Path.Combine(Folder, "settings.json");

    /// <summary>True when BUOAAA_HOME moves the data somewhere else, for testing.</summary>
    public static bool Moved => Environment.GetEnvironmentVariable("BUOAAA_HOME") is { Length: > 0 };

    /// <summary>Where Windows apps keep per-user data.</summary>
    public static string DefaultFolder =>
        Environment.GetEnvironmentVariable("BUOAAA_HOME") is { Length: > 0 } h ? h
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.Name);

    /// <summary>Where the app's older version, Buto.ai, kept its settings.</summary>
    public static string OldFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Buto.ai", "buto-settings.json");

    public SettingsService(string folder, ISecretStore secrets) { Folder = folder; Secrets = secrets; }

    /// <summary>Returns true on the very first start.</summary>
    public bool Load(string importFrom = null)
    {
        if (File.Exists(FilePath))
        {
            try { Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), json) ?? new(); }
            catch (JsonException) { Current = new(); } // damaged file: start with defaults
            Current.Tidy();
            return false;
        }
        if (importFrom != null && File.Exists(importFrom)) Import(importFrom);
        Current.Tidy();
        Save();
        return true;
    }

    /// <summary>Brings over choices and the Gemini key from Buto.ai. The old file is only read.</summary>
    void Import(string file)
    {
        try
        {
            var o = JsonNode.Parse(File.ReadAllText(file)).AsObject();
            Current.SpeakReplies = (bool?)o["SpeakReplies"] ?? true;
            Current.AlwaysListen = (bool?)o["AlwaysListen"] ?? true;
            Current.Permission = (Permission)((int?)o["Permission"] ?? 0);
            Current.CallMe = (string)o["CallMe"] ?? "sir";
            Current.X = (double?)o["X"]; Current.Y = (double?)o["Y"];
            string old = (string)o["KeyEncrypted"];
            if (!string.IsNullOrEmpty(old) && !HasKey)
                Secrets.Set(SecretNames.Gemini, Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(old), null, DataProtectionScope.CurrentUser)));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or CryptographicException or IOException or NullReferenceException)
        {
            Debug.WriteLine("Import: " + e.Message); // whatever could be read is kept
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        string temp = FilePath + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(Current, json));
        File.Move(temp, FilePath, true); // so a crash never leaves half a file
    }

    /// <summary>Removes the settings and the saved keys.</summary>
    public void Forget()
    {
        foreach (string name in new[] { SecretNames.Gemini, SecretNames.ElevenLabs }) Secrets.Set(name, "");
        if (File.Exists(FilePath)) File.Delete(FilePath);
        if (Directory.Exists(Folder) && !Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder);
    }

    // ---------- start with Windows ----------
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string RunValue => "\"" + Environment.ProcessPath + "\" --quiet";

    public static bool StartWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(AppInfo.Name) is string s && s.Equals(RunValue, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(AppInfo.Name, RunValue); else k.DeleteValue(AppInfo.Name, false);
        }
    }
}
