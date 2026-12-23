using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ClickyLocal;

// The settings for the newer features: switches, the model router, Google and Telegram.
public sealed partial class SettingsPages
{
    UIElement Switch(string label, string desc, bool on, Action<bool> set) =>
        Row(label, desc, Toggle(on, v => { set(v); Save(); }));

    PasswordBox SecretBox(string value, Action<string> changed, double width = 230)
    {
        var box = new PasswordBox { Width = width, MinHeight = 32, Padding = new Thickness(8, 6, 8, 6), VerticalContentAlignment = VerticalAlignment.Center, Password = value };
        box.PasswordChanged += (_, _) => { changed(box.Password); Save(); };
        return box;
    }

    UIElement Note(string text)
    {
        var note = T(text, 11.5, tertiary);
        note.Margin = new Thickness(4, 8, 4, 0);
        return note;
    }

    UIElement FeaturesPage()
    {
        var page = NewPage("Switch features on or off.");
        page.Children.Add(Section("Speed and safety"));
        page.Children.Add(Card(
            Switch("Instant commands", "Time, date, volume, media keys, brightness, scroll, click, keys, typing, lock and \"open <app>\" run without the AI.", s.InstantCommands, v => s.InstantCommands = v),
            Switch("Hide secrets", "Masks passwords, codes, cards, Aadhaar, PAN and keys before any AI sees them, also in screenshots.", s.RedactSecrets, v => s.RedactSecrets = v),
            Switch("Keep my name off online AI", "Replaces your name with \"the user\" in requests to online models.", s.HideNameOnline, v => s.HideNameOnline = v)));

        page.Children.Add(Section("Control and privacy"));
        page.Children.Add(Card(
            Switch("Stop with Esc twice", "Press Esc twice within a second to stop everything Clicky is doing.", s.EscStop, v => s.EscStop = v),
            Switch("Black out password managers", "Their windows are painted black in every screenshot.", s.HidePasswordWindows, v => s.HidePasswordWindows = v),
            Switch("Dry run", "Clicky says and circles what it would do, and changes nothing.", s.DryRun, v => s.DryRun = v),
            Row("See one app only", "Process name, for example notepad. Everything else is black, and clicks and typing stay in it. Empty means the whole screen.",
                Box(s.PrivateApp, v => { s.PrivateApp = v.Trim(); Save(); }, 160)),
            Switch("Let other AI programs connect", "Through \"ClickyLocal.exe --mcp\". It asks you before the first use and before anything risky.", s.McpEnabled, v => s.McpEnabled = v)));

        page.Children.Add(Section("Voice control"));
        page.Children.Add(Card(
            Switch("Approve by voice", "Say yes or no while the Allow / Deny panel is open. Anyone near the microphone can answer.", s.VoiceApproval, v => s.VoiceApproval = v),
            Switch("Stop by voice", "Say \"Clicky, stop\" while Clicky is talking.", s.VoiceStop, v => s.VoiceStop = v)));

        page.Children.Add(Section("Extras"));
        page.Children.Add(Card(
            Switch("Action log", "Keeps a list of every action Clicky took, on this PC.", s.ActionLogEnabled, v => s.ActionLogEnabled = v),
            Row("Open the log", null, Btn("Open", () => OpenFolder(Settings.Folder))),
            Switch("App usage", "Records which app is in front, so you can ask \"what apps did I use today?\"", s.AppUsageEnabled,
                v => { s.AppUsageEnabled = v; if (v) AppUsage.Start(); else AppUsage.Stop(); }),
            Switch("Temp cleanup and startup apps", "Lets Clicky delete old temporary files and switch startup apps. It asks every time.", s.MaintenanceTools, v => s.MaintenanceTools = v),
            Switch("Morning brief", "Speaks your briefing once each morning.", s.MorningBrief, v => s.MorningBrief = v),
            Row("Brief time", "24-hour, for example 08:00.", Box(s.BriefTime, v => { s.BriefTime = v.Trim(); Save(); }, 80))));
        return page;
    }

    UIElement ConnectionsPage()
    {
        var page = NewPage("Online services. All are off until you switch them on.");

        // ---------- router ----------
        if (s.Router.Count == 0) { s.Router = ModelGateway.Defaults(); }
        page.Children.Add(Section("Free model router"));
        var rows = new System.Collections.Generic.List<UIElement>
        {
            Switch("Use the router", "Tries each service in order, then Ollama or the built-in AI on this PC. Your questions go online.", s.RouterEnabled, v =>
            {
                s.RouterEnabled = v;
                _ = OllamaServer.SetProviderAsync(s, s.Provider, _ => { });
            }),
            Row("Last answer came from", null, T(ModelGateway.LastProvider.Length > 0 ? ModelGateway.LastProvider : "nothing yet", 12.5, secondary))
        };
        foreach (var provider in s.Router.ToList())
        {
            var p = provider;
            var fields = new StackPanel();
            fields.Children.Add(Box(p.BaseUrl, v => { p.BaseUrl = v.Trim(); Save(); }, 300));
            fields.Children.Add(Box(p.Model, v => { p.Model = v.Trim(); Save(); }, 300));
            fields.Children.Add(SecretBox(p.Key, v => p.Key = v, 300));
            rows.Add(Stacked(p.Name, "Address, model and key. The key is stored encrypted.", fields));
        }
        page.Children.Add(Card(rows.ToArray()));

        // ---------- Google ----------
        page.Children.Add(Section("Google (Gmail and Calendar)"));
        var googleState = T(Google.Connected(s) ? "Connected" : "Not connected", 12.5, secondary);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(Btn("Connect Gmail / Calendar", async () =>
        {
            googleState.Text = "Waiting for your browser...";
            try { googleState.Text = await Google.ConnectAsync(s); }
            catch (Exception ex) { googleState.Text = ex.Message; }
        }));
        var disconnect = Btn("Disconnect", () => { Google.Disconnect(s); googleState.Text = "Not connected"; });
        disconnect.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(disconnect);
        page.Children.Add(Card(
            Switch("Gmail", "Read your mail and save drafts.", s.GmailEnabled, v => s.GmailEnabled = v),
            Switch("Sending mail", "Allows sending a saved draft. The Allow / Deny panel always appears first.", s.GmailSendEnabled, v => s.GmailSendEnabled = v),
            Switch("Calendar", "Read today's and coming events.", s.CalendarEnabled, v => s.CalendarEnabled = v),
            Switch("Adding events", "Allows adding events, with the Allow / Deny panel.", s.CalendarWriteEnabled, v => s.CalendarWriteEnabled = v),
            Switch("Online AI may read mail and calendar", "Off: only an AI on this PC ever sees them.", s.OnlineMayReadMail, v => s.OnlineMayReadMail = v),
            Row("Client ID", "From your Google Cloud desktop OAuth client.", Box(s.GoogleClientId, v => { s.GoogleClientId = v.Trim(); Save(); }, 230)),
            Row("Client secret", "Stored encrypted.", SecretBox(Secret.Unprotect(s.GoogleClientSecretProtected), v => s.GoogleClientSecretProtected = Secret.Protect(v))),
            Row("Sign-in", null, buttons),
            Row("Status", null, googleState)));
        page.Children.Add(Note("Press Connect again after you switch on a new Google option, so Google can grant it."));

        // ---------- Telegram ----------
        page.Children.Add(Section("Telegram"));
        var botState = T(TelegramBot.State, 12.5, secondary);
        page.Children.Add(Card(
            Switch("Telegram bot", "Talk to Clicky from your phone. Text and voice notes pass through Telegram's servers.", s.TelegramEnabled, v =>
            {
                s.TelegramEnabled = v; Save();
                TelegramBot.Restart();
            }),
            Row("Bot token", "From @BotFather. Stored encrypted.", SecretBox(Secret.Unprotect(s.TelegramTokenProtected), v => s.TelegramTokenProtected = Secret.Protect(v))),
            Row("Pairing", s.TelegramChatId == 0 ? "Send this to your bot once." : "Paired with your chat.",
                T(s.TelegramChatId == 0 ? "/start " + TelegramBot.PairingCode : "Done", 13, primary)),
            Row("Status", null, botState),
            Row("Apply", "Reconnect after changing the token, or forget the paired chat.", new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    Btn("Reconnect", () => { TelegramBot.Restart(); botState.Text = TelegramBot.State; }),
                    new Border { Width = 6 },
                    Btn("Unpair", () => { s.TelegramChatId = 0; Save(); TelegramBot.Restart(); botState.Text = "Unpaired"; })
                }
            })));

        // ---------- Discord ----------
        page.Children.Add(Section("Discord"));
        var discordState = T(DiscordBot.State, 12.5, secondary);
        page.Children.Add(Card(
            Switch("Discord bot", "Message Clicky directly in Discord. Text and voice messages pass through Discord's servers.", s.DiscordEnabled, v =>
            {
                s.DiscordEnabled = v; Save();
                DiscordBot.Restart();
            }),
            Row("Bot token", "From the Discord Developer Portal. Stored encrypted.", SecretBox(Secret.Unprotect(s.DiscordTokenProtected), v => s.DiscordTokenProtected = Secret.Protect(v))),
            Row("Pairing", s.DiscordUserId.Length == 0 ? "Send this to your bot in a direct message." : "Paired with your account.",
                T(s.DiscordUserId.Length == 0 ? "pair " + DiscordBot.PairingCode : "Done", 13, primary)),
            Row("Status", null, discordState),
            Row("Apply", "Reconnect after changing the token, or forget the paired account.", new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    Btn("Reconnect", () => { DiscordBot.Restart(); discordState.Text = DiscordBot.State; }),
                    new Border { Width = 6 },
                    Btn("Unpair", () => { s.DiscordUserId = s.DiscordChannelId = ""; Save(); DiscordBot.Restart(); discordState.Text = "Unpaired"; })
                }
            })));
        return page;
    }
}
