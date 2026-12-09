using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClickyLocal;

public sealed class TodoItem
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Done { get; set; }
    public DateTime Created { get; set; } = DateTime.Now;
}

public sealed class Reminder
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime At { get; set; }
    public bool Fired { get; set; }
}

// The everyday assistant parts: a to-do list, reminders that speak up when they are due, and the material for a daily briefing.
public static class Assistant
{
    static readonly object gate = new();
    static List<TodoItem> todos = new();
    static List<Reminder> reminders = new();
    static bool loaded;
    static Timer? timer;

    public static event Action<Reminder>? ReminderDue;
    public static event Action? Changed;

    static string Dir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "assistant");
            Directory.CreateDirectory(d);
            return d;
        }
    }
    static string TodoFile => Path.Combine(Dir, "tasks.json");
    static string ReminderFile => Path.Combine(Dir, "reminders.json");

    static void Load()
    {
        if (loaded) return;
        loaded = true;
        try { if (File.Exists(TodoFile)) todos = JsonSerializer.Deserialize<List<TodoItem>>(File.ReadAllText(TodoFile)) ?? new(); } catch { }
        try { if (File.Exists(ReminderFile)) reminders = JsonSerializer.Deserialize<List<Reminder>>(File.ReadAllText(ReminderFile)) ?? new(); } catch { }
    }

    static void Save()
    {
        try { File.WriteAllText(TodoFile, JsonSerializer.Serialize(todos, new JsonSerializerOptions { WriteIndented = true })); } catch { }
        try { File.WriteAllText(ReminderFile, JsonSerializer.Serialize(reminders, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }

    // ---------- to-do list ----------

    public static List<TodoItem> Todos() { lock (gate) { Load(); return todos.ToList(); } }

    public static TodoItem AddTodo(string text)
    {
        text = Regex.Replace(text.Trim(' ', '.', ',', '!'), @"\s+", " ");
        var item = new TodoItem { Id = "t" + DateTime.Now.Ticks, Text = text };
        lock (gate) { Load(); todos.Add(item); Save(); }
        Changed?.Invoke();
        return item;
    }

    static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase) { "the", "my", "task", "tasks", "todo", "item", "and", "for", "that", "this", "list" };

    static TodoItem? FindTodo(string query, bool openOnly)
    {
        var words = Regex.Matches(query.ToLowerInvariant(), @"[a-z0-9]{2,}").Select(m => m.Value).Where(w => !Filler.Contains(w)).ToList();
        if (words.Count == 0) return null;
        return todos.Where(t => !openOnly || !t.Done)
            .Select(t => (t, score: words.Count(w => t.Text.ToLowerInvariant().Contains(w))))
            .Where(x => x.score > 0).OrderByDescending(x => x.score).Select(x => x.t).FirstOrDefault();
    }

    public static TodoItem? CompleteTodo(string query)
    {
        TodoItem? t;
        lock (gate) { Load(); t = FindTodo(query, true); if (t != null) { t.Done = true; Save(); } }
        if (t != null) Changed?.Invoke();
        return t;
    }

    public static TodoItem? RemoveTodo(string query)
    {
        TodoItem? t;
        lock (gate) { Load(); t = FindTodo(query, false); if (t != null) { todos.Remove(t); Save(); } }
        if (t != null) Changed?.Invoke();
        return t;
    }

    public static void SetTodoDone(TodoItem item, bool done) { lock (gate) { item.Done = done; Save(); } Changed?.Invoke(); }

    public static string DescribeTodos()
    {
        var open = Todos().Where(t => !t.Done).ToList();
        if (open.Count == 0) return "Your to-do list is empty.";
        return $"You have {open.Count} thing{(open.Count > 1 ? "s" : "")} to do: " + string.Join(", ", open.Select(t => t.Text)) + ".";
    }

    // ---------- reminders ----------

    public static List<Reminder> Reminders() { lock (gate) { Load(); return reminders.Where(r => !r.Fired).OrderBy(r => r.At).ToList(); } }

    public static Reminder AddReminder(string text, DateTime at)
    {
        var r = new Reminder { Id = "r" + DateTime.Now.Ticks, Text = text, At = at };
        lock (gate) { Load(); reminders.Add(r); Save(); }
        Changed?.Invoke();
        return r;
    }

    public static Reminder? CancelReminder(string query)
    {
        var words = Regex.Matches(query.ToLowerInvariant(), @"[a-z0-9]{3,}").Select(m => m.Value).Where(w => !Filler.Contains(w) && w != "reminder").ToList();
        Reminder? found;
        lock (gate)
        {
            Load();
            var open = reminders.Where(r => !r.Fired).ToList();
            found = words.Count == 0 ? open.OrderBy(r => r.At).FirstOrDefault() : open.FirstOrDefault(r => words.Any(w => r.Text.ToLowerInvariant().Contains(w)));
            if (found != null) { reminders.Remove(found); Save(); }
        }
        if (found != null) Changed?.Invoke();
        return found;
    }

    static readonly string[] Days = { "sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday" };

    // Turns "remind me to call mom in 20 minutes" or "remind me at 5pm to send the report" into a time and a text. Null means no time was found.
    public static (string text, DateTime at)? ParseReminder(string input, DateTime now)
    {
        var m = Regex.Match(input, @"\bremind me\b[,\s]*(?:(?:to|that|about|of)\b\s*)?(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        string rest = m.Success ? m.Groups[1].Value : input;
        DateTime? at = null;

        // in 20 minutes / in an hour / in half an hour / in 2 days
        var rel = Regex.Match(rest, @"\bin\s+(half an?|an?|\d+)\s*(minutes?|mins?|hours?|hrs?|days?)\b", RegexOptions.IgnoreCase);
        if (rel.Success)
        {
            var amount = rel.Groups[1].Value.ToLowerInvariant();
            double n = amount.StartsWith("half") ? 0.5 : amount is "a" or "an" ? 1 : double.Parse(amount);
            var unit = rel.Groups[2].Value.ToLowerInvariant();
            at = unit.StartsWith('d') ? now.AddDays(n) : unit.StartsWith('h') ? now.AddHours(n) : now.AddMinutes(n);
            rest = rest.Remove(rel.Index, rel.Length);
        }
        else
        {
            var dayWord = Regex.Match(rest, @"\b(tomorrow|today|tonight|(?:on\s+)?(?:" + string.Join("|", Days) + @"))\b", RegexOptions.IgnoreCase);
            var clock = Regex.Match(rest, @"\b(?:at|around|by)\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm|a\.m\.|p\.m\.)?\b", RegexOptions.IgnoreCase);
            if (!clock.Success && !dayWord.Success) return null;

            var date = now.Date;
            bool dayGiven = false;
            if (dayWord.Success)
            {
                var w = Regex.Replace(dayWord.Value.ToLowerInvariant(), @"^on\s+", "");
                dayGiven = w != "today" && w != "tonight";
                if (w == "tomorrow") date = now.Date.AddDays(1);
                else if (Array.IndexOf(Days, w) is var di && di >= 0)
                {
                    int ahead = ((di - (int)now.DayOfWeek) + 7) % 7;
                    date = now.Date.AddDays(ahead == 0 ? 7 : ahead);
                }
            }

            int hour = 9, minute = 0;
            if (dayWord.Success && dayWord.Value.Equals("tonight", StringComparison.OrdinalIgnoreCase)) hour = 20;
            var candidates = new List<DateTime>();
            if (clock.Success)
            {
                hour = int.Parse(clock.Groups[1].Value);
                minute = clock.Groups[2].Success ? int.Parse(clock.Groups[2].Value) : 0;
                var ap = clock.Groups[3].Value.ToLowerInvariant().Replace(".", "");
                if (hour > 23 || minute > 59) return null;
                if (ap == "pm" && hour < 12) hour += 12;
                else if (ap == "am" && hour == 12) hour = 0;
                // Without am or pm, 7 to 11 usually means the morning and 1 to 6 the afternoon.
                if (ap.Length == 0 && hour >= 1 && hour <= 11)
                {
                    var am = date.AddHours(hour).AddMinutes(minute);
                    var pm = date.AddHours(hour + 12).AddMinutes(minute);
                    if (hour >= 7) { candidates.Add(am); candidates.Add(pm); } else { candidates.Add(pm); candidates.Add(am); }
                }
            }
            if (candidates.Count == 0) candidates.Add(date.AddHours(hour).AddMinutes(minute));
            at = candidates.Where(c => c > now.AddSeconds(20)).OrderBy(c => c).Cast<DateTime?>().FirstOrDefault() ?? (dayGiven ? candidates[0] : candidates[0].AddDays(1));

            // remove the matched phrases, last one first so the indexes stay valid
            foreach (var mm in new[] { clock, dayWord }.Where(x => x.Success).OrderByDescending(x => x.Index)) rest = rest.Remove(mm.Index, mm.Length);
        }

        var text = Regex.Replace(rest, @"\s+", " ").Trim(' ', ',', '.', '!');
        text = Regex.Replace(text, @"^(to|that|about|of)\s+", "", RegexOptions.IgnoreCase).Trim();
        return (text.Length > 0 ? text : "Reminder", at!.Value);
    }

    public static string FriendlyTime(DateTime at, DateTime now)
    {
        var span = at - now;
        if (span.TotalMinutes < 90) return $"in {Math.Max(1, (int)Math.Round(span.TotalMinutes))} minutes";
        var t = at.ToString("h:mm tt");
        if (at.Date == now.Date) return "at " + t;
        if (at.Date == now.Date.AddDays(1)) return "tomorrow at " + t;
        return at.ToString("dddd") + " at " + t;
    }

    // Checks every 15 seconds and announces what is due. It only runs while Clicky is open.
    public static void StartTimer()
    {
        lock (gate) Load();
        timer ??= new Timer(_ =>
        {
            List<Reminder> due;
            lock (gate)
            {
                var now = DateTime.Now;
                due = reminders.Where(r => !r.Fired && r.At <= now).ToList();
                foreach (var r in due) r.Fired = true;
                reminders.RemoveAll(r => r.Fired && r.At < now.AddDays(-2));
                if (due.Count > 0) Save();
            }
            foreach (var r in due) ReminderDue?.Invoke(r);
            if (due.Count > 0) Changed?.Invoke();
        }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public static void StopTimer() { timer?.Dispose(); timer = null; }

    // ---------- daily briefing ----------

    public static string BriefingPrompt(DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Give the user a short, friendly spoken daily briefing. Right now it is {now:dddd, d MMMM yyyy, h:mm tt}.");
        var open = Todos().Where(t => !t.Done).ToList();
        sb.AppendLine(open.Count == 0 ? "Their to-do list is empty." : "Their open tasks: " + string.Join("; ", open.Select(t => t.Text)) + ".");
        var today = Reminders().Where(r => r.At < now.Date.AddDays(2)).ToList();
        sb.AppendLine(today.Count == 0 ? "They have no reminders coming up." : "Upcoming reminders: " + string.Join("; ", today.Select(r => $"{r.Text} ({FriendlyTime(r.At, now)})")) + ".");
        sb.AppendLine("If you remember their city, look up today's weather with web_lookup and add one line about it. Say what matters most first, " +
            "suggest what to start with, and keep it to about five sentences. Don't invent anything that isn't listed here.");
        return sb.ToString();
    }
}
