using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;

namespace ClickyLocal;

// Remembers the last window that wasn't ours, so typing and key presses go to the app you were using.
public static class ForegroundTracker
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);

    static IntPtr last;
    static System.Threading.Timer? timer;

    public static void Start() => timer ??= new System.Threading.Timer(_ => Poll(), null, 0, 400);

    static void Poll()
    {
        var h = GetForegroundWindow();
        if (h == IntPtr.Zero) return;
        GetWindowThreadProcessId(h, out var pid);
        if (pid == Environment.ProcessId || GetWindowTextLength(h) == 0) return;
        last = h;
    }

    public static void RestoreExternal()
    {
        var h = GetForegroundWindow();
        GetWindowThreadProcessId(h, out var pid);
        if (pid == Environment.ProcessId && last != IntPtr.Zero && IsWindow(last)) SetForegroundWindow(last);
    }
}

// Settings for one agent run. Background jobs use a restricted set of tools and a longer, report-style answer.
public sealed class AgentOptions
{
    public HashSet<string>? Tools { get; init; }
    public int MaxSteps { get; init; } = 6;
    public int MaxTokens { get; init; } = 400;
    public string ExtraSystem { get; init; } = "";
    public bool Background { get; init; }
    public CancellationToken Cancel { get; init; }
}

// Lets the local model act on the PC through a fixed set of tools, asking first when an action is risky.
public sealed partial class PcAgent
{
    static readonly object appsLock = new();
    static List<(string name, string appId)>? startApps;

    readonly Settings settings;
    readonly LocalVisionClient persona;
    Func<string, Task<bool>> confirm = _ => Task.FromResult(false);
    CancellationToken stop;

    public PcAgent(Settings s, LocalVisionClient p) { settings = s; persona = p; }

    // ---------- when to use the agent ----------

    static readonly Regex ActionRx = new(
        @"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:(?:please|can you|could you|would you|will you|i want you to|i need you to|go ahead and)\s+)*" +
        @"(open|launch|start up|start|run|execute|close|quit|exit|kill|type|write|press|hit|click|double click|create|make a(?:\s+new)?\s+(?:folder|file)|new folder|" +
        @"(?:find|locate|search for|look for|where is|where's|show me|open) .{0,60}\b(?:file|folder|document|pdf|photo|picture|image|video|spreadsheet|presentation|doc|docx|xlsx|pptx)s?|delete|remove|move|copy|rename|find (?:the |my )?(?:file|folder|document)s?|search for (?:the |my )?(?:file|folder)s?|list (?:the )?(?:files|folders)|" +
        @"show me (?:the )?(?:files|folders)|play|mute|unmute|turn (?:up|down|on|off)|set the volume|volume|lock|minimi[sz]e|maximi[sz]e|go to|visit|browse|google|scroll|drag|circle|highlight|draw|" +
        @"search (?:google |the web |online )?for|look up|shut ?down|restart|reboot|put the pc to sleep|take a screenshot)\b",
        RegexOptions.IgnoreCase);

    // Requests for live facts, the clipboard, PC status or playback also need tools, even without an action verb.
    static readonly Regex ToolIntentRx = new(
        @"\b(latest (news|version|release|update|on)|current (price|weather|news|time in|score)|today'?s (news|weather|score)|news (about|on)|weather|forecast|stock price|price of|who won|score of|release date|" +
        @"search the web|look (it )?up|google it|clipboard|what i copied|battery|disk space|storage left|how much (ram|memory|space)|ram usage|cpu usage|uptime|what'?s using (my )?(ram|memory|cpu)|" +
        @"(pause|resume|stop) (the )?(music|song|track|video|playback|spotify)|next (song|track)|previous (song|track)|skip (this|the) (song|track)|spotify|app volume|volume of|" +
        @"(draft|write|compose) (me )?(an? |the )?(email|e-mail|message|reply|text|note|letter)|summari[sz]e (this|that|it|the clipboard|my clipboard|the page|the article|the file)|" +
        @"e-?mails?|inbox|my calendar|meetings?|appointment|temp(orary)? files|startup apps?|apps did i use|" +
        @"what'?s on my (to-?do|task)|add .{1,60} to my (to-?do|task)|search (on )?google|google (for|search)|on google|in chrome|my (open )?tabs|in my browser)\b",
        RegexOptions.IgnoreCase);

    public static bool LooksLikeAction(string text) => ActionRx.IsMatch(text) || ToolIntentRx.IsMatch(text);

    public static void Preload() => Task.Run(() => { lock (appsLock) startApps ??= LoadStartApps(); });

    // ---------- the tool-calling loop ----------

    static string Where() =>
        " Facts about this PC: the Windows username is " + Environment.UserName +
        ". The Desktop folder is " + Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) +
        ", Documents is " + Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) +
        ", Downloads is " + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") +
        ". Never guess paths or usernames; use these exact locations, or short names like Desktop, Documents and Downloads.";

    string SystemPrompt(string question) =>
        persona.BuildSystemPrompt(null, false) + Extras.PromptBlock(settings, question, true) + Where() +
        " You can also control the user's Windows PC with the tools provided. When they ask you to do something on the PC, call the right tool instead of explaining how. " +
        "You may call several tools in a row. When the work is done, reply in one or two short, friendly spoken sentences saying what you did. " +
        "If a tool returns an error or says the user denied it, say so honestly. Never claim you did something that a tool did not confirm.";

    public async Task<string> RunAsync(string question, Func<string, Task<bool>> confirmCallback, Action<string> progress, AgentOptions? opts = null)
    {
        // Esc twice cancels this run, including one that is waiting for an Allow or Deny answer.
        using var link = CancellationTokenSource.CreateLinkedTokenSource(Panic.Token, opts?.Cancel ?? default);
        stop = link.Token;
        confirm = async what =>
        {
            var ok = await confirmCallback(what);
            stop.ThrowIfCancellationRequested();
            return ok;
        };
        bool background = opts?.Background == true;
        if (!background) { try { await Extras.EnsureMcpAsync(settings); } catch { } }
        var allowedPlugins = new HashSet<string>();
        tainted = false;
        var system = SystemPrompt(question);
        if (background)
            system = persona.BuildSystemPrompt(null, false) + Extras.PromptBlock(settings, question, false) + Where() + opts!.ExtraSystem +
                " Use only the tools provided. If a tool returns an error, say so honestly. Never claim something a tool did not confirm.";
        var messages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = system },
            new JsonObject { ["role"] = "user", ["content"] = question }
        };

        for (int step = 0; step < (opts?.MaxSteps ?? 6); step++)
        {
            stop.ThrowIfCancellationRequested();
            var tools = AllTools();
            if (opts?.Tools != null)
            {
                var keep = new JsonArray();
                foreach (var t in tools.ToList())
                    if (opts.Tools.Contains(t?["function"]?["name"]?.GetValue<string>() ?? "")) keep.Add(JsonNode.Parse(t!.ToJsonString())!);
                tools = keep;
            }
            var options = new JsonObject { ["temperature"] = background ? 0.3 : 0.2, ["num_predict"] = opts?.MaxTokens ?? 400 };
            if (background) options["num_ctx"] = 8192; // research reads long pages, so give the model a bigger window
            var body = new JsonObject
            {
                ["model"] = settings.Model,
                ["stream"] = false,
                ["think"] = false,
                ["options"] = options,
                ["messages"] = messages.DeepClone(),
                ["tools"] = tools
            };
            var message = await ChatAsync(body, stop);
            var calls = message?["tool_calls"] as JsonArray;
            if (calls == null || calls.Count == 0) return message?["content"]?.GetValue<string>()?.Trim() ?? "";

            messages.Add(JsonNode.Parse(message!.ToJsonString())!);
            foreach (var call in calls)
            {
                var fn = call?["function"];
                var name = fn?["name"]?.GetValue<string>() ?? "";
                var args = fn?["arguments"] as JsonObject ?? new JsonObject();
                stop.ThrowIfCancellationRequested();
                progress(Describe(name, args) + "...");
                string result;
                try
                {
                    if (opts?.Tools != null && !opts.Tools.Contains(name)) result = "That tool isn't available in a background job.";
                    else if (settings.DryRun && !ReadOnlyTools.Contains(name)) result = await DryRunAsync(name, args);
                    else if (await Guard(name, args) is { } refusal) result = refusal;
                    else if (Extras.IsExtraTool(name))
                    {
                        // Tools that come from a plugin act outside Clicky, so ask once per plugin.
                        var plugin = Extras.McpServerFor(name);
                        if (plugin.Length > 0 && !allowedPlugins.Contains(plugin))
                        {
                            if (!await Allow($"Let the {plugin} plugin run its tools for this request?")) { messages.Add(new JsonObject { ["role"] = "tool", ["tool_name"] = name, ["content"] = "The user denied it." }); continue; }
                            allowedPlugins.Add(plugin);
                        }
                        result = await Extras.RunExtraToolAsync(settings, name, args);
                    }
                    else result = await ExecuteAsync(name, args);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception ex) { result = "Error: " + ex.Message; }
                int cap = background || name is "read_webpage" or "web_lookup" ? 3500 : 1500;
                if (result.Length > cap) result = result[..cap] + "\n[output cut]";
                Note($"tool {name} {args.ToJsonString()} -> {result.Replace('\n', ' ')}");
                if (settings.ActionLogEnabled) ActionLog.Add(RemoteContext.Current?.Channel.ToLowerInvariant() ?? "pc", name, args.ToJsonString(), result);
                if (Untrusted.Contains(name)) tainted = true;
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_name"] = name, ["content"] = result });
            }
        }
        return "I ran out of steps before I could finish that.";
    }

    async Task<JsonNode?> ChatAsync(JsonObject body, CancellationToken ct = default, bool retry = false)
    {
        var (resp, api) = await ModelGateway.SendAsync(settings, body, false, ct);
        using (resp)
        {
            var json = await resp.Content.ReadAsStringAsync(ct);
            var message = api ? ApiChat.ParseMessage(json) : JsonNode.Parse(json)?["message"];
            bool builtin = api && resp.RequestMessage?.RequestUri is { IsLoopback: true, Port: LlamaServer.Port };
            if (!builtin || message == null) return message;
            var reply = BuiltinTools.Parse(message["content"]?.GetValue<string>() ?? "");
            // The small model sometimes says it can't see or do something without trying. Ask once more.
            if (!retry && body["messages"] is JsonArray sent && sent[^1]?["role"]?.GetValue<string>() == "user" && BuiltinTools.GaveUp(reply))
            {
                var again = (JsonObject)body.DeepClone();
                var messages = (JsonArray)again["messages"]!;
                messages.Add(reply.DeepClone());
                messages.Add(new JsonObject { ["role"] = "user", ["content"] = "You can do this with a tool. Choose the right tool now." });
                return await ChatAsync(again, ct, true);
            }
            return reply;
        }
    }

    // For the developer check: which tool the model picks first for a request. The tool is not run.
    public async Task<string> FirstToolAsync(string question)
    {
        var message = await ChatAsync(new JsonObject
        {
            ["model"] = settings.Model, ["stream"] = false, ["think"] = false,
            ["options"] = new JsonObject { ["temperature"] = 0.2, ["num_predict"] = 400 },
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = SystemPrompt(question) }, new JsonObject { ["role"] = "user", ["content"] = question } },
            ["tools"] = AllTools()
        });
        return message?["tool_calls"]?[0]?["function"]?["name"]?.GetValue<string>() ?? "none";
    }

    static string ListFolder(string dir)
    {
        var entries = Directory.EnumerateFileSystemEntries(dir).Take(60)
            .Select(e => (Directory.Exists(e) ? "[folder] " : "") + Path.GetFileName(e)).ToList();
        return entries.Count == 0 ? "The folder is empty." : string.Join("\n", entries);
    }

    JsonArray AllTools()
    {
        var tools = Tools();
        foreach (var extra in Extras.ExtraTools(settings)) tools.Add(extra!.DeepClone());
        foreach (var extra in FeatureTools()) tools.Add(extra.DeepClone());
        return tools;
    }

    void Note(string line) => Log.Write(settings, "agent: " + line);

    // ---------- tool definitions ----------

    static JsonObject Tool(string name, string description, params (string pname, string type, string desc)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (n, t, d) in props)
        {
            bool optional = n.StartsWith('?');
            var key = optional ? n[1..] : n;
            properties[key] = new JsonObject { ["type"] = t, ["description"] = d };
            if (!optional) required.Add(key);
        }
        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required }
            }
        };
    }

    static JsonArray Tools() => new()
    {
        Tool("open_app", "Open an installed application by name, for example Chrome, Notepad, Blender or Calculator.", ("name", "string", "The app's name")),
        Tool("open_url", "Open a website address in the default browser.", ("url", "string", "The web address, for example https://youtube.com")),
        Tool("web_search", "Search the web in the default browser.", ("query", "string", "What to search for")),
        Tool("open_path", "Open a file or folder with its default app.", ("path", "string", "Full path, or a folder name like Desktop or Downloads")),
        Tool("run_command", "Run a PowerShell or command-line command on this PC and return its output.", ("command", "string", "The command to run"), ("?shell", "string", "powershell (default) or cmd")),
        Tool("list_files", "List the files and folders inside a folder.", ("path", "string", "Folder path, or a name like Desktop, Documents or Downloads")),
        Tool("find_files", "Search for files whose name contains some text.", ("query", "string", "Part of the file name"), ("?folder", "string", "Folder to search in. Defaults to Desktop, Documents and Downloads")),
        Tool("find_and_show", "Find a file or folder by name anywhere on this PC and open File Explorer showing it (File Explorer is opened if it is closed). Use this whenever the user asks to find, locate or show a file or folder.", ("query", "string", "Part of the file or folder name, for example student feedback"), ("?folder", "string", "Only search in this folder"), ("?open_it", "boolean", "Also open the file with its default app")),
        Tool("show_in_explorer", "Open File Explorer and select a file, or open a folder.", ("path", "string", "Full path of the file or folder")),
        Tool("read_file", "Read the text of a file.", ("path", "string", "File path")),
        Tool("write_file", "Create or change a text file.", ("path", "string", "File path"), ("content", "string", "Text to write"), ("?append", "boolean", "Add to the end instead of replacing")),
        Tool("create_folder", "Create a new folder.", ("path", "string", "Folder path")),
        Tool("move_path", "Move or rename a file or folder.", ("source", "string", "Current path"), ("destination", "string", "New path")),
        Tool("copy_path", "Copy a file or folder.", ("source", "string", "Current path"), ("destination", "string", "Where to copy it")),
        Tool("delete_path", "Delete a file or folder by sending it to the Recycle Bin.", ("path", "string", "Path to delete")),
        Tool("close_app", "Close a running application.", ("name", "string", "The app or process name"), ("?force", "boolean", "Force it to close")),
        Tool("set_volume", "Set the PC's speaker volume.", ("percent", "integer", "Volume from 0 to 100")),
        Tool("set_mute", "Mute or unmute the PC's speakers.", ("muted", "boolean", "true to mute, false to unmute")),
        Tool("type_text", "Type text into the app the user is currently using.", ("text", "string", "The text to type")),
        Tool("press_keys", "Press a key or shortcut in the app the user is currently using.", ("keys", "string", "For example enter, ctrl+s, alt+f4, f5")),
        Tool("click_ui", "Click a button or control that is visible on the screen, by its name.", ("name", "string", "The control's name, for example Start or Search"), ("?button", "string", "left (default), right or middle"), ("?double", "boolean", "Double click")),
        Tool("scroll", "Scroll the window under the mouse pointer.", ("direction", "string", "up, down, left or right"), ("?amount", "integer", "Wheel notches, default 3")),
        Tool("drag_ui", "Drag one visible control onto another with the mouse.", ("from", "string", "Name of the thing to drag"), ("to", "string", "Name of where to drop it")),
        Tool("draw_on_screen", "Mark a visible control for the user without touching it.", ("name", "string", "The control's name"), ("?shape", "string", "circle (default), highlight or arrow")),
        Tool("web_lookup", "Search the web (Google, through the user's Chrome when connected) and read the results here. Use it for current facts, news, prices, weather and anything you may not know.", ("query", "string", "What to look up")),
        Tool("browser_read", "Read the text of a web page in the user's own Chrome: the page they are looking at, or a web address you give.", ("?url", "string", "A web address; leave empty to read the page the user is on")),
        Tool("browser_tabs", "List the tabs open in the user's Chrome."),
        Tool("browser_open", "Open a web address in the user's Chrome.", ("url", "string", "The web address")),
        Tool("browser_click", "Click a button or link on the page the user is on in Chrome, by its visible text.", ("text", "string", "The text on the button or link")),
        Tool("browser_type", "Type into a field on the page the user is on in Chrome. Never use it for passwords or payment details.", ("field", "string", "The field's label, for example Search"), ("text", "string", "What to type"), ("?submit", "boolean", "Press enter afterwards")),
        Tool("read_webpage", "Read the text of a public web page.", ("url", "string", "The web address")),
        Tool("get_clipboard", "Read the text the user has copied to the clipboard."),
        Tool("set_clipboard", "Put text on the clipboard so the user can paste it.", ("text", "string", "The text to copy")),
        Tool("pc_info", "Get facts about this PC: battery, memory, disk space, processor, uptime and what is using memory."),
        Tool("media_control", "Control music or video playback in the active player, such as Spotify.", ("action", "string", "play_pause, next, previous or stop")),
        Tool("set_app_volume", "Set the volume of one app, for example Spotify or Chrome, without changing the others.", ("app", "string", "The app's name"), ("percent", "integer", "Volume from 0 to 100"))
    };

    // ---------- helpers for arguments ----------

    static string Str(JsonObject a, string key) => a[key] switch { null => "", JsonValue v when v.TryGetValue<string>(out var s) => s, var n => n.ToString() };
    static bool Bool(JsonObject a, string key) => a[key] switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => false
    };
    static int Int(JsonObject a, string key) => int.TryParse(Str(a, key), out var n) ? n : 0;

    static string Describe(string name, JsonObject a) => name switch
    {
        "open_app" => $"Opening {Str(a, "name")}",
        "open_url" => $"Opening {Str(a, "url")}",
        "web_search" => $"Searching for {Str(a, "query")}",
        "open_path" => $"Opening {Str(a, "path")}",
        "run_command" => "Running a command",
        "list_files" => $"Looking in {Str(a, "path")}",
        "find_files" => $"Looking for {Str(a, "query")}",
        "find_and_show" => $"Finding {Str(a, "query")}",
        "show_in_explorer" => "Opening File Explorer",
        "read_file" => $"Reading {Path.GetFileName(Str(a, "path"))}",
        "write_file" => $"Writing {Path.GetFileName(Str(a, "path"))}",
        "create_folder" => $"Creating {Path.GetFileName(Str(a, "path"))}",
        "move_path" => "Moving files",
        "copy_path" => "Copying files",
        "delete_path" => "Deleting",
        "close_app" => $"Closing {Str(a, "name")}",
        "set_volume" => "Setting the volume",
        "set_mute" => "Changing mute",
        "type_text" => "Typing",
        "press_keys" => $"Pressing {Str(a, "keys")}",
        "click_ui" => $"Clicking {Str(a, "name")}",
        "scroll" => $"Scrolling {Str(a, "direction")}",
        "drag_ui" => $"Dragging {Str(a, "from")} to {Str(a, "to")}",
        "draw_on_screen" => $"Marking {Str(a, "name")}",
        "web_lookup" => $"Looking up {Str(a, "query")}",
        "read_webpage" => "Reading a web page",
        "browser_read" => "Reading the page in Chrome",
        "browser_tabs" => "Checking your Chrome tabs",
        "browser_open" => "Opening a page in Chrome",
        "browser_click" => $"Clicking {Str(a, "text")} in Chrome",
        "browser_type" => "Typing in Chrome",
        "get_clipboard" => "Reading the clipboard",
        "set_clipboard" => "Copying to the clipboard",
        "pc_info" => "Checking your PC",
        "media_control" => "Controlling playback",
        "set_app_volume" => $"Changing {Str(a, "app")}'s volume",
        "remember" => "Remembering that",
        "recall" => "Checking my memory",
        "forget" => "Forgetting that",
        "use_skill" => $"Using the {Str(a, "name")} skill",
        "search_past_chats" => "Searching our past chats",
        "read_past_chat" => "Reading a past chat",
        _ => name.StartsWith("mcp__") ? "Using a plugin" : "Working"
    };

    static string ResolvePath(string p)
    {
        p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (p == "~" || p.StartsWith("~\\") || p.StartsWith("~/")) return Path.GetFullPath(Path.Combine(profile, p.TrimStart('~', '\\', '/')));
        if (!Path.IsPathRooted(p))
        {
            var first = p.Split('\\', '/')[0].ToLowerInvariant();
            string? folder = first switch
            {
                "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "downloads" => Path.Combine(profile, "Downloads"),
                "pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                "videos" => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                _ => null
            };
            var rest = p.Length > first.Length ? p[(first.Length + 1)..] : "";
            if (folder != null) return Path.GetFullPath(Path.Combine(folder, rest));
            return Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), p));
        }
        return Path.GetFullPath(p);
    }

    static bool IsProtected(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.System)
        };
        return Path.GetPathRoot(full)?.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase) == true
            || roots.Any(r => r.Length > 0 && r.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase));
    }

    async Task<bool> Allow(string what) => !settings.AskBeforeRisky || await confirm(what);

    // ---------- the tools themselves ----------

    async Task<string> ExecuteAsync(string name, JsonObject a)
    {
        switch (name)
        {
            case "open_app": return OpenApp(Str(a, "name"));

            case "open_url":
            {
                var url = Str(a, "url");
                if (!Regex.IsMatch(url, @"^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase)) url = "https://" + url;
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "Only web addresses can be opened this way.";
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return "Opened " + url;
            }

            case "web_search":
                Process.Start(new ProcessStartInfo("https://www.google.com/search?q=" + Uri.EscapeDataString(Str(a, "query"))) { UseShellExecute = true });
                return "Opened a web search for " + Str(a, "query");

            case "open_path":
            {
                var path = ResolvePath(Str(a, "path"));
                if (!File.Exists(path) && !Directory.Exists(path)) return "That path doesn't exist: " + path;
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return "Opened " + path;
            }

            case "run_command":
            {
                var cmd = Str(a, "command");
                var shell = Str(a, "shell").Equals("cmd", StringComparison.OrdinalIgnoreCase) ? "cmd" : "powershell";
                if (!IsReadOnlyCommand(cmd) && !await Allow("Run this command?\n" + cmd)) return "The user denied this command, so it was not run.";
                return await RunCommand(cmd, shell);
            }

            case "list_files":
            {
                var dir = ResolvePath(Str(a, "path"));
                return Directory.Exists(dir) ? ListFolder(dir) : "That folder doesn't exist: " + dir;
            }

            case "find_and_show": return await Task.Run(() => FileFinder.FindAndShow(Str(a, "query"), Str(a, "folder"), Bool(a, "open_it"), ResolvePath));
            case "show_in_explorer": return FileFinder.ShowInExplorer(ResolvePath(Str(a, "path")));

            // Searching a folder for its own name, or for everything, means "what is in it?".
            case "find_files" when Str(a, "folder").Length > 0 && ResolvePath(Str(a, "folder")) is var inside && Directory.Exists(inside)
                && (Str(a, "query").Trim() is "" or "*" or "*.*" || Str(a, "query").Trim().Equals(Path.GetFileName(inside.TrimEnd('\\', '/')), StringComparison.OrdinalIgnoreCase)):
                return ListFolder(inside);

            case "find_files": return await Task.Run(() => FindFiles(Str(a, "query"), Str(a, "folder")));

            case "read_file":
            {
                var path = ResolvePath(Str(a, "path"));
                if (!File.Exists(path)) return "That file doesn't exist: " + path;
                var text = File.ReadAllText(path);
                return text.Length > 3000 ? text[..3000] + "\n[file cut]" : text;
            }

            case "write_file":
            {
                var path = ResolvePath(Str(a, "path"));
                bool append = Bool(a, "append");
                if (IsProtected(path)) return "That location is protected.";
                if (File.Exists(path) && !append && !await Allow("Replace the contents of this file?\n" + path)) return "The user denied overwriting the file.";
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (append) File.AppendAllText(path, Str(a, "content")); else File.WriteAllText(path, Str(a, "content"));
                return (append ? "Added to " : "Wrote ") + path;
            }

            case "create_folder":
            {
                var path = ResolvePath(Str(a, "path"));
                Directory.CreateDirectory(path);
                return "Created " + path;
            }

            case "move_path":
            {
                var src = ResolvePath(Str(a, "source")); var dst = ResolvePath(Str(a, "destination"));
                if (IsProtected(src) || IsProtected(dst)) return "That location is protected.";
                if (!File.Exists(src) && !Directory.Exists(src)) return "That doesn't exist: " + src;
                if (!await Allow($"Move this?\n{src}\nto\n{dst}")) return "The user denied the move.";
                if (Directory.Exists(dst)) dst = Path.Combine(dst, Path.GetFileName(src));
                if (File.Exists(src)) File.Move(src, dst); else Directory.Move(src, dst);
                return $"Moved to {dst}";
            }

            case "copy_path":
            {
                var src = ResolvePath(Str(a, "source")); var dst = ResolvePath(Str(a, "destination"));
                if (!File.Exists(src) && !Directory.Exists(src)) return "That doesn't exist: " + src;
                if (Directory.Exists(dst)) dst = Path.Combine(dst, Path.GetFileName(src));
                if ((File.Exists(dst) || Directory.Exists(dst)) && !await Allow("Overwrite this?\n" + dst)) return "The user denied overwriting.";
                if (File.Exists(src)) File.Copy(src, dst, true); else CopyDirectory(src, dst);
                return $"Copied to {dst}";
            }

            case "delete_path":
            {
                var path = ResolvePath(Str(a, "path"));
                if (IsProtected(path)) return "That location is protected, so I won't delete it.";
                if (!File.Exists(path) && !Directory.Exists(path)) return "That doesn't exist: " + path;
                if (!await Allow("Move this to the Recycle Bin?\n" + path)) return "The user denied the delete.";
                if (File.Exists(path))
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                return "Sent to the Recycle Bin: " + path;
            }

            case "close_app": return await CloseApp(Str(a, "name"), Bool(a, "force"));

            case "set_volume":
            {
                int pct = Math.Clamp(Int(a, "percent"), 0, 100);
                using var enumerator = new MMDeviceEnumerator();
                enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioEndpointVolume.MasterVolumeLevelScalar = pct / 100f;
                return $"Volume set to {pct}%.";
            }

            case "set_mute":
            {
                bool muted = Bool(a, "muted");
                using var enumerator = new MMDeviceEnumerator();
                enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).AudioEndpointVolume.Mute = muted;
                return muted ? "Muted." : "Unmuted.";
            }

            case "type_text":
            {
                var text = Str(a, "text");
                if (await Task.Run(() => Desktop.Focus(settings)) is { } no) return no;
                if (Risk.Typing(text, Desktop.WindowTitle()) && !await Allow("Typing this would send it. Go ahead?\n" + Short(text))) return "The user denied it.";
                if (await Task.Run(() => Desktop.Focus(settings)) is { } still) return still;
                return await Task.Run(() => Desktop.Type(text, stop));
            }

            case "press_keys":
            {
                var keys = Str(a, "keys");
                if (Input.ParseChord(keys) == null) return "I can't press that key combination.";
                if (await Task.Run(() => Desktop.Focus(settings)) is { } no) return no;
                var window = Desktop.WindowTitle();
                if (Risk.Keys(keys, window) && !await Allow($"Press {keys} in {window}?")) return "The user denied it.";
                if (await Task.Run(() => Desktop.Focus(settings)) is { } still) return still;
                return await Task.Run(() => Input.Press(keys)) ? "Pressed " + keys : "Windows blocked the key press.";
            }

            case "click_ui": return await ClickUi(Str(a, "name"), Str(a, "button"), Bool(a, "double"));

            case "scroll":
            {
                var direction = Str(a, "direction").ToLowerInvariant();
                if (direction is not ("up" or "down" or "left" or "right")) return "The direction is up, down, left or right.";
                if (await Task.Run(() => Desktop.Focus(settings)) is { } no) return no;
                int notches = Int(a, "amount") is > 0 and var n ? Math.Min(n, 30) : 3;
                return await Task.Run(() => Desktop.Scroll(direction, notches));
            }

            case "drag_ui":
            {
                if (await Task.Run(() => Desktop.Focus(settings)) is { } no) return no;
                var from = await Desktop.FindAsync(Str(a, "from"));
                var to = await Desktop.FindAsync(Str(a, "to"));
                if (from == null || to == null) return "I couldn't find both of those on the screen.";
                // A drop on a bin or a send box cannot be undone.
                if (Risk.Name(to.Name) && !await Allow($"Drag {from.Name} onto {to.Name}?")) return "The user denied it.";
                if (await Task.Run(() => Desktop.Focus(settings)) is { } still) return still;
                return await Task.Run(() => Input.Drag(new System.Drawing.Point(from.X, from.Y), new System.Drawing.Point(to.X, to.Y), stop)) ? $"Dragged {from.Name} to {to.Name}." : "The drag didn't finish.";
            }

            case "draw_on_screen":
            {
                var target = await Desktop.FindAsync(Str(a, "name"));
                if (target == null) return $"I couldn't find \"{Str(a, "name")}\" on the screen.";
                var shape = Str(a, "shape");
                Desktop.Draw?.Invoke(shape is "highlight" or "arrow" ? shape : "circle", target.Area);
                return "Marked " + target.Name + ".";
            }

            case "web_lookup": return await SystemTools.WebSearchAsync(Str(a, "query"));
            case "read_webpage": return await SystemTools.WebFetchAsync(Str(a, "url"));
            case "browser_read": return await BrowserTools.ReadAsync(Str(a, "url"), settings, confirm);
            case "browser_tabs": return await BrowserTools.TabsAsync();
            case "browser_open": return await BrowserTools.OpenAsync(Str(a, "url"), confirm);
            case "browser_click": return await BrowserTools.ClickAsync(Str(a, "text"), confirm);
            case "browser_type": return await BrowserTools.TypeAsync(Str(a, "field"), Str(a, "text"), Bool(a, "submit"), confirm);
            case "get_clipboard":
                // With the online API selected, the clipboard text would leave this PC, so ask first.
                if (settings.IsOnline && !await confirm("Send what is on your clipboard to the online AI so it can read it?")) return "The user didn't allow reading the clipboard.";
                return SystemTools.GetClipboard();
            case "set_clipboard": return SystemTools.SetClipboard(Str(a, "text"));
            case "pc_info": return SystemTools.PcInfo();
            case "media_control": return SystemTools.Media(Str(a, "action"));
            case "set_app_volume": return SystemTools.SetAppVolume(Str(a, "app"), Int(a, "percent"));

            default: return await FeatureAsync(name, a) ?? "Unknown tool: " + name;
        }
    }

    // ---------- tool implementations ----------

    static List<(string name, string appId)> LoadStartApps()
    {
        var list = new List<(string, string)>();
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int i = line.LastIndexOf('|');
                if (i > 0) list.Add((line[..i].Trim(), line[(i + 1)..].Trim()));
            }
        }
        catch { }
        return list;
    }

    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    { ["chrome"] = "Google Chrome", ["edge"] = "Microsoft Edge", ["vs code"] = "Visual Studio Code", ["vscode"] = "Visual Studio Code", ["explorer"] = "File Explorer" };

    // The installed app that is clearly the one meant, or null. Used by instant commands, so no guessing here.
    public static string? FindInstalled(string name)
    {
        List<(string name, string appId)> apps;
        lock (appsLock) apps = startApps ??= LoadStartApps();
        var wanted = Aliases.TryGetValue(name, out var alias) ? alias : name;
        var exact = apps.FirstOrDefault(a => a.name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (exact.name != null) return exact.name;
        var word = new Regex(@"\b" + Regex.Escape(wanted) + @"\b", RegexOptions.IgnoreCase);
        var close = apps.Where(a => word.IsMatch(a.name)).Select(a => a.name).Distinct().ToList();
        return close.Count == 1 ? close[0] : null;
    }

    public static string OpenInstalled(string name) => OpenApp(name);

    static string OpenApp(string name)
    {
        List<(string name, string appId)> apps;
        lock (appsLock) apps = startApps ??= LoadStartApps();

        var q = name.Trim();
        var tokens = Regex.Matches(q.ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value).ToList();
        var match = apps.Where(a => a.name.Equals(q, StringComparison.OrdinalIgnoreCase)).Cast<(string name, string appId)?>().FirstOrDefault()
            ?? apps.Where(a => tokens.Count > 0 && tokens.All(t => a.name.Contains(t, StringComparison.OrdinalIgnoreCase)))
                   .OrderBy(a => a.name.Length).Cast<(string name, string appId)?>().FirstOrDefault();
        if (match is { } m)
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + m.appId) { UseShellExecute = true });
            return "Opened " + m.name + ".";
        }
        try
        {
            Process.Start(new ProcessStartInfo(q) { UseShellExecute = true });
            return "Opened " + q + ".";
        }
        catch { return $"I couldn't find an app called \"{name}\"."; }
    }

    static readonly Regex SafeVerb = new(
        @"^(get-[a-z]+|dir|ls|echo|write-output|write-host|whoami|hostname|ipconfig|systeminfo|ping|tasklist|ver|tree|type|findstr|where|netstat|nslookup|getmac|" +
        @"select-object|where-object|sort-object|format-[a-z]+|out-string|measure-object|test-path|select-string|date|time)\b",
        RegexOptions.IgnoreCase);

    // Read-only commands run without asking. Anything else needs your OK (unless you turned that off).
    static bool IsReadOnlyCommand(string cmd)
    {
        if (cmd.IndexOfAny(new[] { '>', '`', '$' }) >= 0) return false;
        var segments = cmd.Split(new[] { '|', ';', '&' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return segments.Length > 0 && segments.All(s => SafeVerb.IsMatch(s));
    }

    static async Task<string> RunCommand(string cmd, string shell)
    {
        var psi = shell == "cmd"
            ? new ProcessStartInfo("cmd.exe", "/c " + cmd)
            : new ProcessStartInfo("powershell.exe") { ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", cmd } };
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.UseShellExecute = false; psi.CreateNoWindow = true;
        psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        var done = await Task.WhenAny(p.WaitForExitAsync(), Task.Delay(30000));
        if (!p.HasExited) { try { p.Kill(true); } catch { } return "The command took longer than 30 seconds, so it was stopped."; }
        var text = (await stdout + (await stderr is { Length: > 0 } e ? "\n" + e : "")).Trim();
        return $"Exit code {p.ExitCode}." + (text.Length > 0 ? "\n" + text : " (no output)");
    }

    static string FindFiles(string query, string folder)
    {
        var roots = string.IsNullOrWhiteSpace(folder)
            ? new[] { "desktop", "documents", "downloads" }.Select(ResolvePath).ToArray()
            : new[] { ResolvePath(folder) };
        var results = new List<string>();
        var sw = Stopwatch.StartNew();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var f in Directory.EnumerateFileSystemEntries(root, "*" + query + "*", options))
                {
                    results.Add(f);
                    if (results.Count >= 25 || sw.ElapsedMilliseconds > 5000) break;
                }
            }
            catch { }
            if (results.Count >= 25 || sw.ElapsedMilliseconds > 5000) break;
        }
        return results.Count == 0 ? "No files found." : string.Join("\n", results);
    }

    static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src)) CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    async Task<string> CloseApp(string name, bool force)
    {
        var blocked = new[] { "explorer", "clickylocal", "winlogon", "csrss", "system", "services", "lsass", "dwm" };
        var q = name.Trim();
        if (q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) q = q[..^4];
        var procs = Process.GetProcesses()
            .Where(p => !blocked.Contains(p.ProcessName.ToLowerInvariant()) && p.Id != Environment.ProcessId)
            .Where(p => p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) || (p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (procs.Count == 0) return $"I couldn't find a running app called \"{name}\".";
        if (force && !await Allow($"Force close {q}? Unsaved work in it will be lost.")) return "The user denied force closing it.";
        int closed = 0;
        foreach (var p in procs)
        {
            try
            {
                if (force) { p.Kill(true); closed++; }
                else if (p.MainWindowHandle != IntPtr.Zero && p.CloseMainWindow()) closed++;
            }
            catch { }
        }
        return closed > 0 ? $"Asked {closed} window(s) of {q} to close." : "It has no window to close. I can force close it if you want.";
    }

    async Task<string> ClickUi(string name, string button, bool twice)
    {
        if (await Task.Run(() => Desktop.Focus(settings)) is { } no) return no;
        var target = await Desktop.FindAsync(name);
        if (target == null) return $"I couldn't find \"{name}\" on the screen.";
        if (Risk.Name(target.Name))
        {
            if (!await Allow($"Click \"{target.Name}\" in {Desktop.WindowTitle()}?")) return "The user denied it.";
            if (await Task.Run(() => Desktop.Focus(settings)) is { } still) return still;
            // The screen may have changed while the question was open, so look again.
            var now = await Desktop.FindAsync(name);
            if (now == null || now.Name != target.Name) return "The screen changed, so I didn't click.";
            target = now;
        }
        stop.ThrowIfCancellationRequested();
        button = button.ToLowerInvariant() is "right" or "middle" ? button.ToLowerInvariant() : "left";
        return await Task.Run(() => Desktop.Click(target, button, twice ? 2 : 1)) ? "Clicked " + target.Name + "." : "Windows blocked the click.";
    }

    // In dry-run mode nothing changes. A click or drag target is still circled, so you can see what was meant.
    async Task<string> DryRunAsync(string name, JsonObject a)
    {
        var mark = name switch { "click_ui" => Str(a, "name"), "drag_ui" => Str(a, "from"), _ => "" };
        if (mark.Length > 0 && await Desktop.FindAsync(mark) is { } target) Desktop.Draw?.Invoke("circle", target.Area);
        return $"Dry run is on, so nothing was changed. This step would have been: {Describe(name, a)}.";
    }
}
