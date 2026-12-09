using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClickyLocal;

public sealed class Settings
{
    // General
    public string UserName { get; set; } = "";
    public string Hotkey { get; set; } = "Ctrl+Alt";

    // PC control
    public bool PcControl { get; set; } = true;
    public bool AskBeforeRisky { get; set; } = true;

    // AI model
    public string Model { get; set; } = "qwen3.5:4b";
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public double Temperature { get; set; } = 0.7;
    public int MaxTokens { get; set; } = 220;
    public bool Thinking { get; set; }
    public string ExtraInstructions { get; set; } = "";

    // AI engine: "local" runs on this PC through Ollama, "api" calls any OpenAI-compatible service (NVIDIA by default).
    public string Provider { get; set; } = "builtin";
    public string ApiBaseUrl { get; set; } = "https://integrate.api.nvidia.com/v1";
    public string ApiModel { get; set; } = "deepseek-ai/deepseek-v4.1-flash";
    // Send screenshots to the API model. Leave off for text-only models.
    public bool ApiVision { get; set; }
    // The key is stored encrypted for this Windows user only, never as plain text.
    public string ApiKeyProtected { get; set; } = "";

    [JsonIgnore]
    public bool UseApi => Provider == "api" || Provider == "builtin";

    [JsonIgnore]
    public bool IsBuiltin => Provider == "builtin";

    // True only when questions leave this PC.
    [JsonIgnore]
    public bool IsOnline => Provider == "api";

    [JsonIgnore]
    public string ApiKey
    {
        get
        {
            if (ApiKeyProtected.Length == 0) return "";
            try { return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(ApiKeyProtected), null, System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
            catch { return ""; }
        }
        set
        {
            ApiKeyProtected = string.IsNullOrWhiteSpace(value) ? "" :
                Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(value.Trim()), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
    }

    [JsonIgnore]
    public string EngineLabel => IsBuiltin ? "Built-in AI" : UseApi ? "API" : "Ollama";

    // Chrome extension link: Clicky listens only on this PC, and the extension proves it knows the secret before anything is allowed.
    public bool BrowserEnabled { get; set; } = true;
    public int BrowserPort { get; set; } = 47821;
    public string BrowserToken { get; set; } = "";

    // Memory, skills and plugins (attachable like in Claude)
    public bool MemoryEnabled { get; set; } = true;
    public bool SkillsEnabled { get; set; } = true;
    public bool PluginsEnabled { get; set; } = true;
    // The universal AI memory: saved copies of conversations from Claude and other AI apps on this PC.
    public bool UniversalMemoryEnabled { get; set; } = true;
    public string UniversalMemoryPath { get; set; } = @"D:\AI Memory";
    public System.Collections.Generic.List<string> MemoryFolders { get; set; } = new();
    public System.Collections.Generic.List<string> SkillFolders { get; set; } = new();
    public System.Collections.Generic.List<string> PluginFolders { get; set; } = new();
    // Ids of individual skills, plugins or MCP servers the user switched off, for example "skill:pdf" or "plugin:vercel".
    public System.Collections.Generic.List<string> DisabledExtras { get; set; } = new();

    // Voice and speech
    public bool Speak { get; set; } = true;
    public string Voice { get; set; } = "en_US-lessac-medium";
    public double SpeechSpeed { get; set; } = 1.0;
    public double Volume { get; set; } = 1.0;
    public int MicDevice { get; set; }
    public string Language { get; set; } = "en";

    // Appearance
    public bool BuddyVisible { get; set; } = true;
    public double BuddySize { get; set; } = 1.0;
    public string BuddyColor { get; set; } = "#FF3B3B";
    public double PointerSeconds { get; set; } = 3.5;
    public double PanelWidth { get; set; }
    public double PanelHeight { get; set; }

    // Pauses Clicky's AI and speech engines while a game or other full-screen app is running.
    public bool AutoGameMode { get; set; } = true;

    // Say "Hey Clicky" to talk without a shortcut. The microphone is read on this PC only; nothing is kept or sent.
    public bool WakeWord { get; set; } = true;

    // Remember questions and answers on this PC so the model can be fine-tuned on the good ones (see TraceLog.cs). Nothing leaves the PC.
    public bool LearnFromChats { get; set; } = true;

    // Privacy
    public bool AllScreens { get; set; } = true;
    public bool DebugLog { get; set; } = true;

    [JsonIgnore]
    public string HotkeyLabel => Hotkey.Replace("+", " + ");

    public static string Folder
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings(); }
        catch { }
        return new Settings();
    }

    public void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}
