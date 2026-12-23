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
    public bool UseApi => IsOnline || Provider == "builtin";

    [JsonIgnore]
    public bool IsBuiltin => Provider == "builtin" && !RouterEnabled;

    // True only when questions leave this PC.
    [JsonIgnore]
    public bool IsOnline => Provider == "api" || RouterEnabled;

    [JsonIgnore]
    public string ApiKey { get => Secret.Unprotect(ApiKeyProtected); set => ApiKeyProtected = Secret.Protect(value); }

    [JsonIgnore]
    public string EngineLabel => RouterEnabled ? "Free router" : IsBuiltin ? "Built-in AI" : UseApi ? "API" : "Ollama";

    // Chrome extension link: Clicky listens only on this PC, and the extension proves it knows the secret before anything is allowed.
    public bool BrowserEnabled { get; set; } = true;
    public int BrowserPort { get; set; } = 47821;
    public string BrowserTokenProtected { get; set; } = "";
    [JsonIgnore]
    public string BrowserToken { get => Secret.Unprotect(BrowserTokenProtected); set => BrowserTokenProtected = Secret.Protect(value); }

    // ---------- features added from the Open Ultron gap list (see NOTICE) ----------

    public bool InstantCommands { get; set; } = true;
    public bool EscStop { get; set; } = true;                // press Esc twice to stop everything
    public bool HidePasswordWindows { get; set; } = true;    // black out password managers in screenshots
    public bool DryRun { get; set; }                         // say and show what would happen, change nothing
    public string PrivateApp { get; set; } = "";             // process name; when set, only that app is seen
    public bool McpEnabled { get; set; }                     // let other AI programs connect with --mcp
    public bool RedactSecrets { get; set; } = true;

    // Free model router: tries each provider in order, then this PC.
    public bool RouterEnabled { get; set; }
    public System.Collections.Generic.List<RouterProvider> Router { get; set; } = new();

    // Google. The client secret and refresh token are encrypted like the API key.
    public bool GmailEnabled { get; set; }
    public bool GmailSendEnabled { get; set; }
    public bool CalendarEnabled { get; set; }
    public bool CalendarWriteEnabled { get; set; }
    public bool OnlineMayReadMail { get; set; }
    public string GoogleClientId { get; set; } = "";
    public string GoogleClientSecretProtected { get; set; } = "";
    public string GoogleRefreshTokenProtected { get; set; } = "";

    // Telegram bot, locked to one chat.
    public bool TelegramEnabled { get; set; }
    public string TelegramTokenProtected { get; set; } = "";
    public long TelegramChatId { get; set; }
    public bool DiscordEnabled { get; set; }
    public string DiscordTokenProtected { get; set; } = "";
    public string DiscordUserId { get; set; } = "";
    public string DiscordChannelId { get; set; } = "";

    public bool VoiceApproval { get; set; }
    public bool VoiceStop { get; set; }
    public bool ActionLogEnabled { get; set; }
    public bool AppUsageEnabled { get; set; }
    public bool MorningBrief { get; set; }
    public string BriefTime { get; set; } = "08:00";
    public string BriefSentOn { get; set; } = "";
    public bool MaintenanceTools { get; set; }
    public bool HideNameOnline { get; set; }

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
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<Settings>(json) ?? new Settings();
                // Older versions stored the Chrome bridge token as plain text. Encrypt it and rewrite the file once.
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("BrowserToken", out var old) && old.GetString() is { Length: > 0 } token)
                {
                    if (loaded.BrowserTokenProtected.Length == 0) loaded.BrowserToken = token;
                    loaded.Save();
                }
                return loaded;
            }
        }
        catch { }
        return new Settings();
    }

    public void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}
