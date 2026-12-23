using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ClickyLocal;

// The agent tools for the features that are switched on in Settings, and the extra safety checks around them.
public sealed partial class PcAgent
{
    // Results of these tools are text written by other people, so it may try to give the model orders.
    static readonly HashSet<string> Untrusted = new()
    { "gmail_unread", "gmail_search", "gmail_read", "calendar_events", "web_lookup", "read_webpage", "browser_read" };

    // After outside text has been read, these need a yes even if risky-action prompts are off.
    static readonly HashSet<string> ActsOnPc = new()
    { "open_url", "open_path", "run_command", "write_file", "move_path", "copy_path", "delete_path", "close_app", "type_text", "press_keys", "click_ui", "scroll", "drag_ui", "set_clipboard", "browser_click", "browser_type", "browser_open" };

    // A request from the phone can't see the screen, so these always need approval: they act on the PC or send its content out.
    static readonly HashSet<string> RemoteNeedsOk = new(ActsOnPc)
    { "read_file", "get_clipboard", "open_app", "find_and_show", "show_in_explorer", "find_files", "list_files", "lock_pc", "browser_read", "browser_tabs" };

    // Dry run allows only tools that look and never change anything.
    static readonly HashSet<string> ReadOnlyTools = new()
    { "list_files", "find_files", "read_file", "pc_info", "app_usage", "startup_apps", "gmail_unread", "gmail_search", "gmail_read", "calendar_events",
      "web_lookup", "read_webpage", "browser_read", "browser_tabs", "get_clipboard", "draw_on_screen", "recall", "search_past_chats", "read_past_chat", "use_skill" };

    bool tainted;

    async Task<string?> Guard(string name, JsonObject args)
    {
        if (args.ToJsonString().Contains("[REDACTED_", StringComparison.Ordinal))
            return "That value is hidden for safety, so I can't use it. Ask the user to do this step themselves.";
        bool remote = RemoteContext.Current != null;
        if ((remote && (RemoteNeedsOk.Contains(name) || name.StartsWith("mcp__"))) ||(tainted && ActsOnPc.Contains(name)))
        {
            var what = $"{(remote ? RemoteContext.Current!.Channel + " request" : "After reading outside content")}: allow {name}?\n{Short(args.ToJsonString())}";
            if (!await confirm(what)) return "The user denied it.";
        }
        return null;
    }

    static string Short(string s) => s.Length > 300 ? s[..300] + "..." : s;

    IEnumerable<JsonNode> FeatureTools()
    {
        if (settings.InstantCommands)
        {
            yield return Tool("set_brightness", "Set the screen brightness.", ("percent", "integer", "0 to 100"));
            yield return Tool("lock_pc", "Lock the PC now.");
        }
        if (settings.GmailEnabled)
        {
            yield return Tool("gmail_unread", "List the user's unread Gmail messages with their ids.", ("?limit", "integer", "How many, up to 15"));
            yield return Tool("gmail_search", "Search Gmail.", ("query", "string", "Gmail search words, for example from:sam invoice"));
            yield return Tool("gmail_read", "Read one email.", ("id", "string", "The id from gmail_unread or gmail_search"));
            yield return Tool("gmail_draft", "Save a draft email or reply. It is not sent.", ("to", "string", "Recipient address"), ("subject", "string", "Subject"), ("body", "string", "The message"), ("?reply_to_id", "string", "Id of the email being replied to"));
            if (settings.GmailSendEnabled)
                yield return Tool("gmail_send", "Send a draft that was saved before. Only when the user asked to send it.", ("draft_id", "string", "The id gmail_draft returned"));
        }
        if (settings.CalendarEnabled)
        {
            yield return Tool("calendar_events", "List the user's Google Calendar events for one day.", ("?day", "string", "today, tomorrow, a weekday or yyyy-mm-dd"));
            if (settings.CalendarWriteEnabled)
                yield return Tool("calendar_add", "Add an event to Google Calendar.", ("title", "string", "What it is"), ("start", "string", "yyyy-mm-dd HH:mm"), ("?minutes", "integer", "Length, default 60"));
        }
        if (settings.AppUsageEnabled)
            yield return Tool("app_usage", "How long the user used each app on this PC.", ("?day", "string", "today or yesterday"));
        if (settings.MaintenanceTools)
        {
            yield return Tool("clean_temp_files", "Delete old temporary files to free space.");
            yield return Tool("startup_apps", "List the apps that start with Windows.");
            yield return Tool("set_startup_app", "Turn one startup app on or off.", ("name", "string", "The name from startup_apps"), ("enabled", "boolean", "true or false"));
        }
    }

    // Returns null when the name is not one of these tools.
    async Task<string?> FeatureAsync(string name, JsonObject a)
    {
        if (!FeatureTools().Any(t => t["function"]?["name"]?.GetValue<string>() == name)) return null;
        if (name.StartsWith("gmail_") || name.StartsWith("calendar_"))
        {
            if (!Google.Connected(settings)) return "Google isn't connected. The user has to press Connect in Settings > Connections.";
            if (settings.IsOnline && !settings.OnlineMayReadMail) return "The user hasn't allowed the online AI to read mail or calendar.";
        }
        switch (name)
        {
            case "set_brightness": return SystemActions.SetBrightness(Int(a, "percent"));
            case "lock_pc": return SystemActions.Lock();
            case "gmail_unread": return Gmail.Describe(await Gmail.ListAsync(settings, "is:unread in:inbox", Int(a, "limit") is > 0 and var n ? Math.Min(n, 15) : 8), true);
            case "gmail_search": return Gmail.Describe(await Gmail.ListAsync(settings, Str(a, "query"), 8), true);
            case "gmail_read": return await Gmail.ReadAsync(settings, Str(a, "id"));
            case "gmail_draft":
            {
                var to = Str(a, "to").Trim(); var subject = Str(a, "subject"); var text = Str(a, "body");
                if (!Gmail.ValidAddress(to)) return "That is not an email address. Ask the user for it.";
                if (!await confirm($"Save this Gmail draft?\nTo: {to}\nSubject: {subject}\n\n{Short(text)}")) return "The user denied the draft.";
                var id = await Gmail.DraftAsync(settings, to, subject, text, Str(a, "reply_to_id"));
                return "Draft saved in Gmail (not sent). draft_id: " + id;
            }
            case "gmail_send":
            {
                var id = Str(a, "draft_id");
                var preview = await Gmail.DraftPreviewAsync(settings, id);
                if (!await confirm("SEND this email now?\n" + Short(preview))) return "The user denied sending.";
                await Gmail.SendDraftAsync(settings, id);
                return "Sent.";
            }
            case "calendar_events":
            {
                var day = GoogleCommands.ParseDay(Str(a, "day"), DateTime.Now);
                return Calendar.Describe(await Calendar.DayAsync(settings, day), day);
            }
            case "calendar_add":
            {
                if (!DateTime.TryParse(Str(a, "start"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var start)) return "Use yyyy-mm-dd HH:mm for the start.";
                int minutes = Int(a, "minutes") is > 0 and var m ? m : 60;
                var title = Str(a, "title");
                if (!await confirm($"Add to Google Calendar?\n{title}\n{start:dddd d MMMM, h:mm tt}, {minutes} minutes")) return "The user denied it.";
                await Calendar.AddAsync(settings, title, start, minutes);
                return "Added to the calendar.";
            }
            case "app_usage": return AppUsage.Describe(Str(a, "day"));
            case "clean_temp_files":
            {
                var found = await Task.Run(() => Maintenance.TempSize());
                if (!await confirm($"Delete {found.files} temporary files ({found.bytes / 1048576.0:0} MB)? They can't be restored.")) return "The user denied the cleanup.";
                return await Task.Run(() => Maintenance.CleanTemp());
            }
            case "startup_apps": return Maintenance.StartupList();
            case "set_startup_app":
            {
                var app = Str(a, "name"); bool on = Bool(a, "enabled");
                if (!await confirm($"Turn {(on ? "on" : "off")} the startup app \"{app}\"?")) return "The user denied it.";
                return Maintenance.SetStartup(app, on);
            }
            default: return null;
        }
    }
}
