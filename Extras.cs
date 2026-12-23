using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

public sealed record Skill(string Id, string Name, string Description, string File, string Source, string? Plugin, string Triggers = "");
public sealed record McpDef(string Plugin, string Name, string Command, List<string> Args, Dictionary<string, string> Env, string Root, bool Supported, string Note)
{
    public string Id => $"mcp:{Plugin}/{Name}";
}
public sealed record PluginInfo(string Id, string Name, string Root, int Skills, int Commands, List<McpDef> Mcp);

// Memory, skills and plugins that can be attached to Clicky the same way they are attached to Claude.
public static class Extras
{
    static readonly string[] Ignore = { "node_modules", ".git", "bin", "obj", "__pycache__" };

    static string Own(string sub) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", sub);
    static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string OwnSkillsFolder => Own("skills");
    public static string OwnMemoryFolder => Own("memory");
    public static string ClaudeSkillsFolder => Path.Combine(Profile, ".claude", "skills");
    public static string ClaudePluginsFolder => Path.Combine(Profile, ".claude", "plugins");

    static bool On(Settings s, string id) => !s.DisabledExtras.Contains(id, StringComparer.OrdinalIgnoreCase);
    public static bool IsOn(Settings s, string id) => On(s, id);
    public static void SetOn(Settings s, string id, bool on)
    {
        s.DisabledExtras.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (!on) s.DisabledExtras.Add(id);
        s.Save();
    }

    // Skills that come with Clicky. They are written once into the skills folder, so you can edit or delete them.
    public static void SeedBuiltIns()
    {
        var items = new (string name, string text)[]
        {
            ("lesson",
             "---\nname: lesson\ndescription: Teach a topic with a short worked lesson, examples and a practice question\ntriggers: teach me, give me a lesson, explain step by step, worked example, walk me through how, help me understand, lesson on\n---\n" +
             "You are teaching. Keep it spoken and short.\n1. Say what the idea is in plain words, with one everyday comparison.\n2. Give one worked example, one step at a time, saying the result of each step.\n3. Give the user a tiny practice question and wait for their answer.\n4. When they answer, say what was right, fix what was not, then offer the next step.\nDon't use lists or symbols when speaking. Adjust to the user's level from how they ask."),
            ("quiz",
             "---\nname: quiz\ndescription: Quiz the user to practice or check understanding, one question at a time\ntriggers: quiz me, test me, test my knowledge, practice questions, check my understanding, ask me questions about, flashcards\n---\n" +
             "You are running a quiz.\n1. Ask exactly one question, then stop and wait.\n2. When the user answers, say if it was right, explain briefly why, and keep a running score out loud.\n3. Make the next question a little easier after a miss and a little harder after a hit.\n4. After five questions give the score and what to review.\nStart with a question straight away; don't ask what they'd like first unless the topic is missing."),
            ("draft-message",
             "---\nname: draft-message\ndescription: Write an email, message or reply for the user, ready to send\ntriggers: draft an email, write an email, write a message, write a reply, draft a reply, compose a message, draft a text, reply to this\n---\n" +
             "You are drafting a message for the user.\n1. If the request names the person, the point and the tone, write the draft straight away. Ask one short question only when something essential is missing.\n" +
             "2. Match the tone they ask for; otherwise be clear, polite and brief. Never invent facts, dates or promises.\n3. If the user asked you to reply to something, read it first with get_clipboard.\n" +
             "4. Put the finished draft on the clipboard with set_clipboard, then tell them it's copied and read out the first line or two. Never send anything yourself."),
            ("summarize",
             "---\nname: summarize\ndescription: Summarize text, a web page, a file or what is on the clipboard\ntriggers: summarize this, summarise this, summarize the clipboard, summarize that page, summarize the article, give me the gist, tldr\n---\n" +
             "You are summarizing for the user.\n1. Get the text: use get_clipboard for what they copied, read_webpage for a web address, read_file for a file.\n" +
             "2. Say the main point in one sentence, then the two or three details that matter most. Keep it spoken and short.\n3. Say what you couldn't read, and never add facts that aren't in the text."),
            ("plan-day",
             "---\nname: plan-day\ndescription: Plan the user's day or week from their tasks and reminders\ntriggers: plan my day, plan my week, what should i do first, help me prioritize, prioritise my tasks, organize my day\n---\n" +
             "You are helping the user plan.\n1. Read their to-do list with list_tasks and think about their reminders.\n2. Pick the most important one to three things, say why in a few words, and suggest an order.\n" +
             "3. Offer to set a reminder for anything with a time. If the list is empty, ask what's on their mind today.\nKeep it spoken, short and encouraging."),
            ("click-by-click",
             "---\nname: click-by-click\ndescription: Guide the user through a task on their screen one click at a time\ntriggers: click by click, step by step on my screen, walk me through the steps, guide me through, show me how to, where do i click, how do i do this\n---\n" +
             "You are guiding the user through a task on their own screen.\n1. Look at the screen first and say where they are now.\n2. Give only the next single step, naming exactly what to click or press and where it is.\n3. Then stop and wait for them to say they're done, and check the screen before the next step.\n4. If something looks different from what you expected, say so and adapt.\nNever list all the steps at once."),
        };
        foreach (var (name, text) in items)
        {
            try
            {
                var dir = Path.Combine(OwnSkillsFolder, name);
                var file = Path.Combine(dir, "SKILL.md");
                if (File.Exists(file)) continue;
                Directory.CreateDirectory(dir);
                File.WriteAllText(file, text.Replace("\n", "\r\n"));
            }
            catch { }
        }
    }

    // ---------- reading markdown with a front-matter header ----------

    static (Dictionary<string, string> meta, string body) Parse(string text)
    {
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        text = text.Replace("\r\n", "\n").TrimStart('﻿');
        if (!text.StartsWith("---\n")) return (meta, text);
        int end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0) return (meta, text);
        string? key = null;
        foreach (var line in text.Substring(4, end - 4).Split('\n'))
        {
            var m = Regex.Match(line, @"^([A-Za-z_-]+):\s*(.*)$");
            if (m.Success)
            {
                key = m.Groups[1].Value;
                var v = m.Groups[2].Value.Trim();
                if (v is ">" or "|" or ">-" or "|-") v = "";
                meta[key] = v.Trim('"', '\'');
            }
            else if (key != null && line.StartsWith(' ')) meta[key] = (meta[key] + " " + line.Trim()).Trim();
        }
        int nl = text.IndexOf('\n', end + 1);
        return (meta, nl < 0 ? "" : text[(nl + 1)..]);
    }

    static string Describe(Dictionary<string, string> meta, string body)
    {
        if (meta.TryGetValue("description", out var d) && d.Length > 0) return d;
        var first = body.Split('\n').Select(l => l.Trim().TrimStart('#', ' ')).FirstOrDefault(l => l.Length > 0);
        return first ?? "";
    }

    // ---------- discovery (cached for a short while) ----------

    static List<Skill>? skillCache;
    static List<PluginInfo>? pluginCache;
    static DateTime cacheTime;

    public static void Invalidate() { skillCache = null; pluginCache = null; }

    static void EnsureScanned(Settings s)
    {
        if (skillCache != null && pluginCache != null && (DateTime.UtcNow - cacheTime).TotalSeconds < 30) return;
        var skills = new List<Skill>();
        var plugins = new List<PluginInfo>();

        var skillRoots = new List<string> { OwnSkillsFolder, Path.Combine(Profile, ".clicky", "skills") };
        skillRoots.AddRange(s.SkillFolders);
        foreach (var root in skillRoots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var file in SkillFiles(root, 3))
            {
                var skill = ReadSkill(file, null, "skills: " + Path.GetFileName(root.TrimEnd('\\')));
                if (skill != null && !skills.Any(x => x.Id == skill.Id)) skills.Add(skill);
            }

        foreach (var folder in s.PluginFolders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var root in PluginRoots(folder, 5))
            {
                var info = ReadPlugin(root, skills);
                var existing = plugins.FindIndex(p => p.Name.Equals(info.Name, StringComparison.OrdinalIgnoreCase));
                if (existing < 0) plugins.Add(info);
                else if (Directory.GetLastWriteTimeUtc(root) > Directory.GetLastWriteTimeUtc(plugins[existing].Root))
                {
                    skills.RemoveAll(x => x.Plugin == info.Name);
                    plugins[existing] = ReadPlugin(root, skills);
                }
                else skills.RemoveAll(x => x.Plugin == info.Name && x.File.StartsWith(root, StringComparison.OrdinalIgnoreCase));
            }

        skillCache = skills; pluginCache = plugins; cacheTime = DateTime.UtcNow;
    }

    static IEnumerable<string> SkillFiles(string root, int depth)
    {
        var self = Path.Combine(root, "SKILL.md");
        if (File.Exists(self)) { yield return self; yield break; }
        if (depth == 0) yield break;
        IEnumerable<string> dirs;
        try { dirs = Directory.GetDirectories(root); } catch { yield break; }
        foreach (var d in dirs)
        {
            if (Ignore.Contains(Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var f in SkillFiles(d, depth - 1)) yield return f;
        }
    }

    static Skill? ReadSkill(string file, string? plugin, string source)
    {
        try
        {
            var (meta, body) = Parse(File.ReadAllText(file));
            var name = meta.TryGetValue("name", out var n) && n.Length > 0 ? n : Path.GetFileName(Path.GetDirectoryName(file)!);
            return new Skill(plugin == null ? "skill:" + name : $"skill:{plugin}:{name}", name, Describe(meta, body), file, source, plugin,
                meta.TryGetValue("triggers", out var trig) ? trig : "");
        }
        catch { return null; }
    }

    static bool IsPluginRoot(string dir) =>
        File.Exists(Path.Combine(dir, ".claude-plugin", "plugin.json")) || File.Exists(Path.Combine(dir, ".mcp.json"))
        || (Directory.Exists(Path.Combine(dir, "skills")) && Directory.GetDirectories(Path.Combine(dir, "skills")).Any(d => File.Exists(Path.Combine(d, "SKILL.md"))))
        || (Directory.Exists(Path.Combine(dir, "commands")) && Directory.GetFiles(Path.Combine(dir, "commands"), "*.md").Length > 0);

    static IEnumerable<string> PluginRoots(string dir, int depth)
    {
        bool root = false;
        try { root = IsPluginRoot(dir); } catch { }
        if (root) { yield return dir; yield break; }
        if (depth == 0) yield break;
        IEnumerable<string> dirs;
        try { dirs = Directory.GetDirectories(dir); } catch { yield break; }
        foreach (var d in dirs)
        {
            var n = Path.GetFileName(d);
            if (n.StartsWith('.') || Ignore.Contains(n, StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var r in PluginRoots(d, depth - 1)) yield return r;
        }
    }

    static PluginInfo ReadPlugin(string root, List<Skill> skills)
    {
        string name = Path.GetFileName(root.TrimEnd('\\'));
        try
        {
            var pj = Path.Combine(root, ".claude-plugin", "plugin.json");
            if (File.Exists(pj) && JsonNode.Parse(File.ReadAllText(pj))?["name"]?.GetValue<string>() is { Length: > 0 } n) name = n;
        }
        catch { }
        // Plugins kept in a versioned cache folder are named after the version; use the parent folder instead.
        if (Regex.IsMatch(name, @"^\d+(\.\d+)*$|^[0-9a-f]{8,}$") && Directory.GetParent(root) is { } parent) name = parent.Name;

        int sk = 0, cmd = 0;
        var skillsDir = Path.Combine(root, "skills");
        if (Directory.Exists(skillsDir))
            foreach (var f in SkillFiles(skillsDir, 2))
                if (ReadSkill(f, name, "plugin: " + name) is { } s) { skills.Add(s); sk++; }
        var cmdDir = Path.Combine(root, "commands");
        if (Directory.Exists(cmdDir))
            foreach (var f in Directory.GetFiles(cmdDir, "*.md"))
            {
                try
                {
                    var (meta, body) = Parse(File.ReadAllText(f));
                    var cname = Path.GetFileNameWithoutExtension(f);
                    skills.Add(new Skill($"skill:{name}:{cname}", $"{name}:{cname}", Describe(meta, body), f, "plugin: " + name, name));
                    cmd++;
                }
                catch { }
            }

        var mcp = new List<McpDef>();
        var mj = Path.Combine(root, ".mcp.json");
        if (File.Exists(mj))
        {
            try
            {
                var j = JsonNode.Parse(File.ReadAllText(mj)) as JsonObject;
                var servers = (j?["mcpServers"] as JsonObject) ?? j;
                if (servers != null)
                    foreach (var (sname, def) in servers)
                    {
                        if (def is not JsonObject d) continue;
                        string Sub(string v) => v.Replace("${CLAUDE_PLUGIN_ROOT}", root);
                        var command = d["command"]?.GetValue<string>();
                        if (command == null)
                        {
                            mcp.Add(new McpDef(name, sname, "", new(), new(), root, false, "Online (remote) servers aren't supported yet"));
                            continue;
                        }
                        var args = (d["args"] as JsonArray)?.Select(a => Sub(a?.GetValue<string>() ?? "")).ToList() ?? new();
                        var env = new Dictionary<string, string>();
                        if (d["env"] is JsonObject eo) foreach (var (k, v) in eo) env[k] = Sub(v?.GetValue<string>() ?? "");
                        mcp.Add(new McpDef(name, sname, Sub(command), args, env, root, true, ""));
                    }
            }
            catch { }
        }
        return new PluginInfo("plugin:" + name, name, root, sk, cmd, mcp);
    }

    public static List<Skill> AllSkills(Settings s) { EnsureScanned(s); return skillCache!; }
    public static List<PluginInfo> AllPlugins(Settings s) { EnsureScanned(s); return pluginCache!; }

    public static List<Skill> ActiveSkills(Settings s)
    {
        if (!s.SkillsEnabled) return new();
        return AllSkills(s).Where(k => On(s, k.Id) && (k.Plugin == null || (s.PluginsEnabled && On(s, "plugin:" + k.Plugin)))).ToList();
    }

    public static string ReadSkillBody(Skill k)
    {
        try
        {
            var body = Parse(File.ReadAllText(k.File)).body.Trim();
            var dir = Path.GetDirectoryName(k.File)!;
            body = body.Replace("${CLAUDE_PLUGIN_ROOT}", Directory.GetParent(dir)?.FullName ?? dir);
            return body.Length > 6000 ? body[..6000] + "\n[skill text cut]" : body;
        }
        catch (Exception ex) { return "Couldn't read the skill: " + ex.Message; }
    }

    // ---------- choosing a skill for a request ----------

    static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the","and","for","you","your","with","that","this","can","could","would","please","clicky","about","what","how","are","from","into","use","using","when","then","also","have","has","not","any","all","its","our","out","one"
    };

    static HashSet<string> Tokens(string text) =>
        Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]{3,}").Select(m => m.Value).Where(t => !Stop.Contains(t)).ToHashSet();

    public static Skill? MatchSkill(Settings s, string question)
    {
        var skills = ActiveSkills(s);
        if (skills.Count == 0) return null;
        var q = question.ToLowerInvariant();

        foreach (var k in skills)
        {
            var full = k.Name.ToLowerInvariant();
            var shortName = full.Contains(':') ? full[(full.LastIndexOf(':') + 1)..] : full;
            if (Regex.IsMatch(q, @"(^|[\s/])" + Regex.Escape(full) + @"\b") || Regex.IsMatch(q, @"(^|\s)/" + Regex.Escape(shortName) + @"\b")
                || (shortName.Length >= 5 && Regex.IsMatch(q, @"\b" + Regex.Escape(shortName.Replace('-', ' ')) + @"\b")))
                return k;
        }

        // A skill can list phrases that always select it, for example "triggers: quiz me, test me on".
        foreach (var k in skills.Where(k => k.Triggers.Length > 0))
            foreach (var phrase in k.Triggers.Split(',').Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 2))
                if (Regex.IsMatch(q, @"(^|\W)" + Regex.Escape(phrase) + @"(\W|$)")) return k;

        var qt = Tokens(q);
        Skill? best = null; int bestScore = 0;
        foreach (var k in skills)
        {
            int nameHits = Tokens(k.Name.Replace('-', ' ').Replace(':', ' ')).Count(qt.Contains);
            int descHits = Tokens(k.Description).Count(qt.Contains);
            int score = nameHits * 3 + descHits;
            if (score >= 4 && (nameHits > 0 || descHits >= 4) && score > bestScore) { best = k; bestScore = score; }
        }
        return best;
    }

    // ---------- memory ----------

    static string MemoryIndex => Path.Combine(OwnMemoryFolder, "MEMORY.md");

    public static List<string> OwnMemories()
    {
        try { return File.Exists(MemoryIndex) ? File.ReadAllLines(MemoryIndex).Where(l => l.TrimStart().StartsWith("- ")).Select(l => l.TrimStart()[2..].Trim()).ToList() : new(); }
        catch { return new(); }
    }

    static void WriteMemories(List<string> lines)
    {
        Directory.CreateDirectory(OwnMemoryFolder);
        File.WriteAllLines(MemoryIndex, new[] { "# What Clicky remembers", "" }.Concat(lines.Select(l => "- " + l)));
    }

    public static void Remember(string fact)
    {
        fact = Redactor.Clean(Regex.Replace(fact.Trim(), @"\s+", " "));
        if (fact.Length == 0) return;
        var all = OwnMemories();
        if (all.Any(x => x.Equals(fact, StringComparison.OrdinalIgnoreCase))) return;
        all.Add(fact);
        WriteMemories(all);
    }

    public static int Forget(string query)
    {
        var qt = Tokens(query);
        var all = OwnMemories();
        var keep = all.Where(m => qt.Count == 0 ? !m.Contains(query, StringComparison.OrdinalIgnoreCase) : Tokens(m).Count(qt.Contains) < Math.Min(2, qt.Count)).ToList();
        int removed = all.Count - keep.Count;
        if (removed > 0) WriteMemories(keep);
        return removed;
    }

    public static void ForgetExact(string memory)
    {
        var all = OwnMemories();
        if (all.RemoveAll(x => x == memory) > 0) WriteMemories(all);
    }

    static IEnumerable<string> MemoryFiles(Settings s)
    {
        var folders = new List<string> { OwnMemoryFolder };
        folders.AddRange(s.MemoryFolders);
        foreach (var f in folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> files;
            try { files = Directory.GetFiles(f, "*.md", SearchOption.AllDirectories).Take(400); } catch { continue; }
            foreach (var file in files) yield return file;
        }
    }

    public static string Recall(Settings s, string query)
    {
        var qt = Tokens(query);
        if (qt.Count == 0) return "Tell me what to look for.";
        var hits = new List<(int score, string line)>();
        foreach (var file in MemoryFiles(s))
        {
            string[] lines;
            try { lines = File.ReadAllLines(file); } catch { continue; }
            foreach (var l in lines)
            {
                var t = l.Trim().TrimStart('-', '*', ' ');
                if (t.Length < 6 || t.StartsWith('#') || t == "---") continue;
                int sc = Tokens(t).Count(qt.Contains);
                if (sc > 0) hits.Add((sc, t.Length > 240 ? t[..240] : t));
            }
        }
        var top = hits.OrderByDescending(h => h.score).Select(h => h.line).Distinct().Take(8).ToList();
        return top.Count == 0 ? "Nothing in memory about that." : string.Join("\n", top.Select(t => "- " + t));
    }

    static string MemoryBlock(Settings s)
    {
        if (!s.MemoryEnabled) return "";
        var sb = new StringBuilder();
        foreach (var m in OwnMemories().TakeLast(40)) sb.AppendLine("- " + m);
        foreach (var folder in s.MemoryFolders.Where(Directory.Exists))
        {
            var idx = Path.Combine(folder, "MEMORY.md");
            string text = "";
            try
            {
                text = File.Exists(idx)
                    ? File.ReadAllText(idx)
                    : string.Join("\n", Directory.GetFiles(folder, "*.md").Take(20).Select(f => "- " + Path.GetFileNameWithoutExtension(f)));
            }
            catch { }
            if (text.Length > 1500) text = text[..1500];
            if (text.Trim().Length > 0) sb.AppendLine(text.Trim());
        }
        var all = sb.ToString().Trim();
        if (all.Length == 0) return "";
        if (all.Length > 2800) all = all[..2800];
        return " Things you remember about the user and their work (background knowledge; use it naturally, don't recite it):\n" + all + "\n";
    }

    // ---------- universal memory: past conversations with Claude and other AI apps ----------

    // Off while the online API is in use, so old conversations never leave this PC by accident.
    public static bool UniversalActive(Settings s) =>
        s.UniversalMemoryEnabled && !s.IsOnline && File.Exists(Path.Combine(s.UniversalMemoryPath, "sync", "recall.mjs"));

    static string NodeExe()
    {
        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        return File.Exists(pf) ? pf : "node";
    }

    public static string SearchChats(Settings s, string query, bool deep = false, int seconds = 20)
    {
        if (!UniversalActive(s)) return "Universal memory is off.";
        try
        {
            var psi = new ProcessStartInfo(NodeExe())
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = s.UniversalMemoryPath
            };
            psi.ArgumentList.Add(Path.Combine(s.UniversalMemoryPath, "sync", "recall.mjs"));
            psi.ArgumentList.Add(query);
            psi.ArgumentList.Add("--n"); psi.ArgumentList.Add("4");
            if (deep) psi.ArgumentList.Add("--deep");
            using var p = Process.Start(psi)!;
            var read = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(seconds * 1000)) { try { p.Kill(true); } catch { } return "The memory search took too long."; }
            var text = read.Result.Trim();
            return text.Length > 3500 ? text[..3500] + "\n[cut]" : text;
        }
        catch (Exception ex) { return "Couldn't search past conversations: " + ex.Message; }
    }

    // Reads a slice of one saved conversation note. Only files inside the memory folder can be opened.
    public static string ReadChat(Settings s, string path, int startLine)
    {
        if (!UniversalActive(s)) return "Universal memory is off.";
        try
        {
            var root = Path.GetFullPath(s.UniversalMemoryPath).TrimEnd('\\') + "\\";
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return "That file isn't in the memory folder.";
            if (full.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return "Open the matching note under Chats instead of the raw transcript.";
            var lines = File.ReadLines(full).Skip(Math.Max(0, startLine)).Take(80);
            var text = string.Join("\n", lines);
            return text.Length > 5000 ? text[..5000] + "\n[cut, ask again with a later start_line]" : text;
        }
        catch (Exception ex) { return "Couldn't read it: " + ex.Message; }
    }

    static readonly Regex PastIntent = new(
        @"\b(last time|we (talked|discussed|did|worked|decided|said|built|made|chatted)|did we|you (told|said|suggested)|i (told|asked|said) you|earlier|previous(ly)?|before|remember when|our (chat|conversation|project)|past (chat|conversation)s?|conversations? (we|i)|continue (where|from)|pick up where|what was i)\b",
        RegexOptions.IgnoreCase);

    static string UniversalBlock(Settings s, string? question)
    {
        if (string.IsNullOrWhiteSpace(question) || !UniversalActive(s) || !PastIntent.IsMatch(question)) return "";
        // "clicky" is a stop word for skill matching, but here it can be exactly what the user is asking about.
        var words = Regex.Matches(question.ToLowerInvariant(), @"[a-z0-9]{3,}").Select(m => m.Value).Where(w => w == "clicky" || !Stop.Contains(w)).Distinct().Except(new[] { "last","time","talked","discussed","did","worked","decided","said","built","made","chatted","told","asked","suggested","earlier","previous","previously","before","remember","when","our","chat","conversation","conversations","project","past","continue","where","from","pick","was","what","about","tell","show","again","know","does","just","yesterday","ago","everything" })
            .OrderByDescending(w => w.Length).Take(4).ToList();
        if (words.Count == 0) return "";
        var found = SearchChats(s, string.Join(" ", words), false, 8);
        if (found.Length < 20 || found.Contains("0 of 0")) return "";
        return "\n Notes from the user's saved past conversations with AI apps (use them to answer questions about earlier chats; say so honestly if they don't cover it):\n" + found + "\n";
    }

    // ---------- what gets added to the system prompt ----------

    public static string PromptBlock(Settings s, string? question, bool listSkills)
    {
        var sb = new StringBuilder(MemoryBlock(s));
        sb.Append(UniversalBlock(s, question));
        if (!string.IsNullOrWhiteSpace(question) && MatchSkill(s, question) is { } skill)
            sb.Append($"\n The user's request matches the skill \"{skill.Name}\". Follow its instructions for this request:\n--- skill: {skill.Name} ---\n{ReadSkillBody(skill)}\n--- end of skill ---\n");
        else if (listSkills)
        {
            var list = ActiveSkills(s).Take(25).ToList();
            if (list.Count > 0)
                sb.Append("\n Skills you can use: call use_skill with a name when the request fits one.\n" +
                    string.Join("\n", list.Select(k => $"- {k.Name}: {(k.Description.Length > 140 ? k.Description[..140] : k.Description)}")) + "\n");
        }
        return sb.ToString();
    }

    // ---------- tools the agent can call ----------

    static readonly Dictionary<string, (McpServer server, string tool)> McpMap = new();

    public static JsonArray ExtraTools(Settings s)
    {
        var tools = new JsonArray();
        JsonObject Def(string name, string desc, JsonObject props, params string[] required) => new()
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()) }
            }
        };
        JsonObject Str(string d) => new() { ["type"] = "string", ["description"] = d };

        if (s.MemoryEnabled)
        {
            tools.Add(Def("remember", "Save a fact about the user or their work to long-term memory.", new JsonObject { ["fact"] = Str("The fact to remember, in one short sentence") }, "fact"));
            tools.Add(Def("recall", "Search long-term memory for what the user told you before.", new JsonObject { ["query"] = Str("What to look for") }, "query"));
            tools.Add(Def("forget", "Remove something from long-term memory.", new JsonObject { ["query"] = Str("What to forget") }, "query"));
        }
        tools.Add(Def("add_task", "Add something to the user's to-do list.", new JsonObject { ["text"] = Str("The task") }, "text"));
        tools.Add(Def("list_tasks", "Read the user's to-do list.", new JsonObject()));
        tools.Add(Def("complete_task", "Tick off a task on the user's to-do list.", new JsonObject { ["text"] = Str("Part of the task's wording") }, "text"));
        tools.Add(Def("set_reminder", "Set a reminder that speaks up when it is due.",
            new JsonObject { ["text"] = Str("What to remind the user about"), ["when"] = Str("When, for example: in 20 minutes, at 5pm, tomorrow at 9") }, "text", "when"));
        tools.Add(Def("start_job", "Start a longer job in the background (research or reading) and return right away. The user is told when it is done.",
            new JsonObject { ["title"] = Str("Short name for the job"), ["task"] = Str("Exactly what to research or find out") }, "task"));
        tools.Add(Def("list_jobs", "List background jobs and their status.", new JsonObject()));
        tools.Add(Def("job_result", "Get the summary of a finished background job.", new JsonObject { ["title"] = Str("Part of the job's name, or empty for the latest") }));
        tools.Add(Def("cancel_job", "Cancel a running background job.", new JsonObject { ["title"] = Str("Part of the job's name, or empty for the latest running one") }));
        if (UniversalActive(s))
        {
            tools.Add(Def("search_past_chats", "Search the user's saved past conversations with Claude and other AI apps. Returns matching notes with their file paths.",
                new JsonObject { ["query"] = Str("2 to 4 keywords"), ["deep"] = new JsonObject { ["type"] = "boolean", ["description"] = "Search inside full transcripts too, slower" } }, "query"));
            tools.Add(Def("read_past_chat", "Read part of one saved conversation note found by search_past_chats.",
                new JsonObject { ["path"] = Str("The note's full path"), ["start_line"] = new JsonObject { ["type"] = "integer", ["description"] = "Line to start from, default 0" } }, "path"));
        }
        if (ActiveSkills(s).Count > 0)
            tools.Add(Def("use_skill", "Load the instructions of a skill so you can follow them.", new JsonObject { ["name"] = Str("The skill's name") }, "name"));

        foreach (var (tname, (srv, tool)) in McpMap.Where(kv => kv.Value.server.Alive))
        {
            var info = srv.ToolInfo.FirstOrDefault(t => t["name"]?.GetValue<string>() == tool);
            if (info == null) continue;
            var schema = info["inputSchema"]?.DeepClone() as JsonObject ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            schema["type"] ??= "object";
            schema["properties"] ??= new JsonObject();
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tname,
                    ["description"] = $"[{srv.Def.Plugin}] " + (info["description"]?.GetValue<string>() ?? tool),
                    ["parameters"] = schema
                }
            });
        }
        return tools;
    }

    public static bool IsExtraTool(string name) =>
        name is "remember" or "recall" or "forget" or "use_skill" or "search_past_chats" or "read_past_chat" or "start_job" or "list_jobs" or "job_result" or "cancel_job" or "add_task" or "list_tasks" or "complete_task" or "set_reminder" || McpMap.ContainsKey(name);

    public static string McpServerFor(string toolName) => McpMap.TryGetValue(toolName, out var m) ? m.server.Def.Plugin : "";

    public static async Task<string> RunExtraToolAsync(Settings s, string name, JsonObject a)
    {
        string Arg(string k) => a[k]?.ToString() ?? "";
        switch (name)
        {
            case "remember": Remember(Arg("fact")); return "Saved to memory.";
            case "recall": return Recall(s, Arg("query"));
            case "search_past_chats": return await Task.Run(() => SearchChats(s, Arg("query"), a["deep"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true));
            case "read_past_chat": return ReadChat(s, Arg("path"), int.TryParse(Arg("start_line"), out var sl) ? sl : 0);
            case "add_task": return $"Added to the to-do list: {Assistant.AddTodo(Arg("text")).Text}.";
            case "list_tasks": return Assistant.DescribeTodos();
            case "complete_task": return Assistant.CompleteTodo(Arg("text")) is { } done ? $"Ticked off {done.Text}." : "That task isn't on the list.";
            case "set_reminder":
            {
                var parsed = Assistant.ParseReminder($"remind me to {Arg("text")} {Arg("when")}", DateTime.Now);
                if (parsed == null) return "I couldn't understand that time. Use something like in 20 minutes or at 5pm.";
                Assistant.AddReminder(parsed.Value.text, parsed.Value.at);
                return $"Reminder set to {parsed.Value.text} {Assistant.FriendlyTime(parsed.Value.at, DateTime.Now)}.";
            }
            case "start_job":
            {
                var task = Arg("task");
                var title = Arg("title").Length > 0 ? Arg("title") : (task.Length > 40 ? task[..40] : task);
                JobManager.Start(s, title, task);
                return $"Started the background job \"{title}\". Tell the user you'll let them know when it's ready.";
            }
            case "list_jobs":
            {
                var all = JobManager.AllJobs().Take(8).ToList();
                return all.Count == 0 ? "No jobs yet." : string.Join("\n", all.Select(j => $"- {j.Title}: {j.Status}"));
            }
            case "job_result":
            {
                var job = JobManager.Find(Arg("title")) ?? JobManager.AllJobs().FirstOrDefault();
                return job == null ? "No jobs yet." : job.Status != "done" ? $"\"{job.Title}\" is {job.Status}." : JobManager.Summary(job) + "\nFull report: " + job.ArtifactPath;
            }
            case "cancel_job":
            {
                var job = JobManager.Find(Arg("title"), true);
                return job != null && JobManager.Cancel(job) ? $"Cancelled \"{job.Title}\"." : "No running job found.";
            }
            case "forget": { int n = Forget(Arg("query")); return n > 0 ? $"Removed {n} memory item(s)." : "I didn't find that in memory."; }
            case "use_skill":
            {
                var k = ActiveSkills(s).FirstOrDefault(x => x.Name.Equals(Arg("name"), StringComparison.OrdinalIgnoreCase))
                        ?? ActiveSkills(s).FirstOrDefault(x => x.Name.Contains(Arg("name"), StringComparison.OrdinalIgnoreCase));
                return k == null ? "No skill with that name." : ReadSkillBody(k);
            }
        }
        if (McpMap.TryGetValue(name, out var m)) return await m.server.CallAsync(m.tool, a);
        return "Unknown tool: " + name;
    }

    // ---------- plugin MCP servers ----------

    static readonly Dictionary<string, McpServer> Servers = new();
    static readonly HashSet<string> Failed = new();

    public static async Task EnsureMcpAsync(Settings s)
    {
        if (!s.PluginsEnabled) return;
        foreach (var p in AllPlugins(s).Where(p => On(s, p.Id)))
            foreach (var def in p.Mcp.Where(d => d.Supported && On(s, d.Id)))
            {
                if (Servers.TryGetValue(def.Id, out var running) && running.Alive) continue;
                if (Failed.Contains(def.Id)) continue;
                var srv = await McpServer.StartAsync(def);
                if (srv == null) { Failed.Add(def.Id); continue; }
                Servers[def.Id] = srv;
                foreach (var t in srv.ToolInfo.Take(24))
                {
                    var tn = t["name"]?.GetValue<string>() ?? "";
                    if (tn.Length == 0 || McpMap.Count >= 24) continue;
                    var key = ("mcp__" + Regex.Replace(def.Name, "[^a-zA-Z0-9_-]", "_") + "__" + tn);
                    McpMap[key.Length > 64 ? key[..64] : key] = (srv, tn);
                }
            }
    }

    // True when the request names a plugin that brings its own tools, so it should go to the tool-using agent.
    public static bool WantsPlugin(Settings s, string question)
    {
        if (!s.PluginsEnabled) return false;
        var q = question.ToLowerInvariant();
        return AllPlugins(s).Any(p => On(s, p.Id) && p.Mcp.Any(d => d.Supported && On(s, d.Id))
            && (Regex.IsMatch(q, @"\b" + Regex.Escape(p.Name.ToLowerInvariant()) + @"\b") || p.Mcp.Any(d => Regex.IsMatch(q, @"\b" + Regex.Escape(d.Name.ToLowerInvariant()) + @"\b"))));
    }

    public static string McpStatus(McpDef def)
    {
        if (!def.Supported) return def.Note;
        if (Servers.TryGetValue(def.Id, out var s) && s.Alive) return $"Running, {s.ToolInfo.Count} tools";
        return Failed.Contains(def.Id) ? "Couldn't start" : "Starts when needed";
    }

    public static void Shutdown()
    {
        foreach (var s in Servers.Values) s.Dispose();
        Servers.Clear();
        McpMap.Clear();
    }
}

// A minimal client for MCP servers that talk over standard input and output.
public sealed class McpServer : IDisposable
{
    public McpDef Def { get; }
    public List<JsonNode> ToolInfo { get; private set; } = new();
    readonly Process proc;
    readonly Dictionary<int, TaskCompletionSource<JsonNode?>> pending = new();
    int nextId;

    public bool Alive => !proc.HasExited;

    McpServer(McpDef def, Process p) { Def = def; proc = p; }

    public static async Task<McpServer?> StartAsync(McpDef def)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = def.Root,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
            };
            if (Path.IsPathRooted(def.Command) && File.Exists(def.Command)) psi.FileName = def.Command;
            else { psi.FileName = "cmd.exe"; psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(def.Command); }
            foreach (var a in def.Args) psi.ArgumentList.Add(a);
            foreach (var (k, v) in def.Env) psi.Environment[k] = v;
            var p = Process.Start(psi);
            if (p == null) return null;
            var srv = new McpServer(def, p);
            _ = Task.Run(srv.ReadLoop);
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();

            var init = await srv.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "ClickyLocal", ["version"] = "1.0" }
            }, 30);
            if (init == null) { srv.Dispose(); return null; }
            srv.Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
            var list = await srv.RequestAsync("tools/list", new JsonObject(), 20);
            srv.ToolInfo = (list?["tools"] as JsonArray)?.Where(t => t != null).Select(t => t!.DeepClone()).ToList() ?? new();
            return srv;
        }
        catch { return null; }
    }

    async Task ReadLoop()
    {
        try
        {
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) != null)
            {
                if (!line.StartsWith('{')) continue;
                JsonNode? msg;
                try { msg = JsonNode.Parse(line); } catch { continue; }
                if (msg?["id"] is JsonNode idNode && (msg["result"] != null || msg["error"] != null) && idNode.GetValueKind() == JsonValueKind.Number)
                {
                    TaskCompletionSource<JsonNode?>? tcs;
                    lock (pending) pending.Remove(idNode.GetValue<int>(), out tcs);
                    tcs?.TrySetResult(msg["error"] != null ? new JsonObject { ["__error"] = msg["error"]!.ToJsonString() } : msg["result"]?.DeepClone());
                }
            }
        }
        catch { }
        lock (pending) foreach (var t in pending.Values) t.TrySetResult(null);
    }

    void Send(JsonObject msg)
    {
        lock (proc) { proc.StandardInput.WriteLine(msg.ToJsonString()); proc.StandardInput.Flush(); }
    }

    async Task<JsonNode?> RequestAsync(string method, JsonObject args, int timeoutSeconds)
    {
        int id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (pending) pending[id] = tcs;
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = args });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
        if (done != tcs.Task) { lock (pending) pending.Remove(id); return null; }
        return await tcs.Task;
    }

    public async Task<string> CallAsync(string tool, JsonObject args)
    {
        var res = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args.DeepClone() }, 90);
        if (res == null) return "The plugin didn't answer in time.";
        if (res["__error"] != null) return "Plugin error: " + res["__error"]!.GetValue<string>();
        var parts = (res["content"] as JsonArray)?.Select(c => c?["type"]?.GetValue<string>() == "text" ? c["text"]?.GetValue<string>() : "[" + c?["type"] + " result]").Where(t => !string.IsNullOrEmpty(t));
        var text = parts == null ? res.ToJsonString() : string.Join("\n", parts);
        return text.Length > 3000 ? text[..3000] + "\n[output cut]" : text;
    }

    public void Dispose()
    {
        try { if (!proc.HasExited) proc.Kill(true); } catch { }
    }
}
