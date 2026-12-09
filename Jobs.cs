using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

public sealed class Job
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string Status { get; set; } = "running"; // running, done, failed, cancelled
    public string Source { get; set; } = "you";      // "you" or the routine's title
    public DateTime Started { get; set; } = DateTime.Now;
    public DateTime? Finished { get; set; }
    public string Result { get; set; } = "";
    public string ArtifactPath { get; set; } = "";
    public string Progress { get; set; } = "";
    [JsonIgnore] public CancellationTokenSource? Cts { get; set; }
}

public sealed class Routine
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Task { get; set; } = "";
    public string Kind { get; set; } = "daily";   // interval, daily, weekly
    public int IntervalMinutes { get; set; }
    public int Hour { get; set; } = 9;
    public int Minute { get; set; }
    public List<int> Days { get; set; } = new();  // DayOfWeek numbers; empty means every day
    public bool Enabled { get; set; } = true;
    public DateTime? LastRun { get; set; }
    public DateTime NextRun { get; set; }

    [JsonIgnore]
    public string When
    {
        get
        {
            if (Kind == "interval") return IntervalMinutes % 60 == 0 ? $"every {IntervalMinutes / 60} hour(s)" : $"every {IntervalMinutes} minutes";
            var t = DateTime.Today.AddHours(Hour).AddMinutes(Minute).ToString("h:mm tt");
            return Days.Count == 0 ? $"every day at {t}" : $"every {string.Join(", ", Days.Select(d => ((DayOfWeek)d).ToString()))} at {t}";
        }
    }
}

// Background work: research and other read-only jobs that run while you do something else, plus repeating routines.
public static class JobManager
{
    static readonly object gate = new();
    static List<Job> jobs = new();
    static List<Routine> routines = new();
    static Timer? timer;
    static bool loaded;

    public static event Action<Job>? Finished;
    public static event Action? Changed;

    static string Dir
    {
        get
        {
            var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "jobs");
            Directory.CreateDirectory(d);
            return d;
        }
    }
    static string JobsFile => Path.Combine(Dir, "jobs.json");
    static string RoutinesFile => Path.Combine(Dir, "routines.json");
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    // Tools a background job may use. Nothing here changes the PC, so no approval is needed while you are away.
    public static readonly HashSet<string> ReadOnlyTools = new()
    {
        "web_lookup", "read_webpage", "list_files", "find_files", "read_file", "pc_info", "recall", "search_past_chats", "read_past_chat", "use_skill"
    };

    static void Load()
    {
        if (loaded) return;
        loaded = true;
        try { if (File.Exists(JobsFile)) jobs = JsonSerializer.Deserialize<List<Job>>(File.ReadAllText(JobsFile)) ?? new(); } catch { }
        try { if (File.Exists(RoutinesFile)) routines = JsonSerializer.Deserialize<List<Routine>>(File.ReadAllText(RoutinesFile)) ?? new(); } catch { }
        // A job that was running when Clicky closed can't continue.
        foreach (var j in jobs.Where(j => j.Status == "running")) { j.Status = "failed"; j.Progress = "Clicky closed before it finished."; j.Finished = DateTime.Now; }
        // Runs missed while Clicky was closed are skipped; routines only run while Clicky is open.
        foreach (var r in routines) r.NextRun = ComputeNext(r, DateTime.Now);
    }

    static void SaveJobs() { try { File.WriteAllText(JobsFile, JsonSerializer.Serialize(jobs.TakeLast(60).ToList(), Pretty)); } catch { } }
    static void SaveRoutines() { try { File.WriteAllText(RoutinesFile, JsonSerializer.Serialize(routines, Pretty)); } catch { } }

    public static List<Job> AllJobs() { lock (gate) { Load(); return jobs.OrderByDescending(j => j.Started).ToList(); } }
    public static List<Routine> AllRoutines() { lock (gate) { Load(); return routines.ToList(); } }

    // ---------- jobs ----------

    public static Job Start(Settings s, string title, string prompt, string source = "you")
    {
        Job job;
        lock (gate)
        {
            Load();
            job = new Job { Id = "j" + DateTime.Now.ToString("yyMMddHHmmss") + jobs.Count, Title = title, Prompt = prompt, Source = source, Cts = new CancellationTokenSource() };
            jobs.Add(job);
            SaveJobs();
        }
        Changed?.Invoke();
        _ = Task.Run(() => RunAsync(s, job));
        return job;
    }

    const string ResearchRules =
        " This is a background job. The earlier style rules about being short and spoken do not apply: write a proper report instead. " +
        "Use web_lookup to search, then read_webpage on the two to four best results, and only state what you found there. " +
        "Write the report in markdown. Begin with a two-sentence summary as its own paragraph, then the details under short headings, " +
        "and finish with a list of the web addresses you used. Do not ask questions; do the work and report.";

    static async Task RunAsync(Settings s, Job job)
    {
        try
        {
            var agent = new PcAgent(s, new LocalVisionClient(s));
            var opts = new AgentOptions
            {
                Tools = ReadOnlyTools, MaxSteps = 12, MaxTokens = 1400, ExtraSystem = ResearchRules, Background = true, Cancel = job.Cts!.Token
            };
            var reply = await agent.RunAsync(job.Prompt, _ => Task.FromResult(false), p => { job.Progress = p; Changed?.Invoke(); }, opts);
            job.Result = reply;
            job.Status = job.Cts.IsCancellationRequested ? "cancelled" : "done";
            var slug = Regex.Replace(job.Title.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
            if (slug.Length > 40) slug = slug[..40];
            job.ArtifactPath = Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd-HHmm}-{slug}.md");
            File.WriteAllText(job.ArtifactPath, $"# {job.Title}\n\n_{DateTime.Now:f}_\n\n{reply}\n");
            job.Progress = "";
        }
        catch (OperationCanceledException) { job.Status = "cancelled"; }
        catch (Exception ex) { job.Status = "failed"; job.Progress = ex.Message; }
        job.Finished = DateTime.Now;
        lock (gate) SaveJobs();
        Changed?.Invoke();
        if (job.Status != "cancelled") Finished?.Invoke(job);
    }

    public static Job? Find(string? text, bool onlyRunning = false)
    {
        lock (gate)
        {
            Load();
            var list = jobs.Where(j => !onlyRunning || j.Status == "running").OrderByDescending(j => j.Started).ToList();
            if (string.IsNullOrWhiteSpace(text)) return list.FirstOrDefault();
            var words = Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]{3,}").Select(m => m.Value).ToList();
            return list.FirstOrDefault(j => words.Count > 0 && words.Any(w => j.Title.ToLowerInvariant().Contains(w) || j.Prompt.ToLowerInvariant().Contains(w)));
        }
    }

    public static bool Cancel(Job job)
    {
        if (job.Status != "running") return false;
        job.Cts?.Cancel();
        job.Status = "cancelled";
        job.Finished = DateTime.Now;
        lock (gate) SaveJobs();
        Changed?.Invoke();
        return true;
    }

    public static string Summary(Job job)
    {
        var text = job.Result.Trim();
        var first = Regex.Split(text, @"\n\s*\n").FirstOrDefault(p => p.Trim().Length > 0 && !p.TrimStart().StartsWith('#')) ?? text;
        first = Regex.Replace(first, @"[*_`#>]", "").Trim();
        return first.Length > 320 ? first[..320].TrimEnd() + "…" : first;
    }

    // ---------- routines ----------

    static readonly string[] DayNames = { "sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday" };

    public static bool TryParseWhen(string when, Routine r)
    {
        when = when.ToLowerInvariant().Trim();
        int hour = -1, minute = 0;
        var tm = Regex.Match(when, @"(?:at|around)\s+(\d{1,2})(?::(\d{2}))?\s*(am|pm)?");
        if (tm.Success)
        {
            hour = int.Parse(tm.Groups[1].Value);
            minute = tm.Groups[2].Success ? int.Parse(tm.Groups[2].Value) : 0;
            var ap = tm.Groups[3].Value;
            if (ap == "pm" && hour < 12) hour += 12;
            if (ap == "am" && hour == 12) hour = 0;
            if (hour > 23 || minute > 59) return false;
        }

        var im = Regex.Match(when, @"^(\d+)\s*(minutes?|mins?|hours?|hrs?)");
        if (im.Success)
        {
            int n = int.Parse(im.Groups[1].Value);
            r.Kind = "interval";
            r.IntervalMinutes = Math.Max(5, im.Groups[2].Value.StartsWith('h') ? n * 60 : n);
            return true;
        }
        if (when.StartsWith("hour")) { r.Kind = "interval"; r.IntervalMinutes = 60; return true; }

        var days = new List<int>();
        for (int i = 0; i < 7; i++) if (Regex.IsMatch(when, @"\b" + DayNames[i] + @"s?\b")) days.Add(i);
        if (when.StartsWith("weekday")) days = new() { 1, 2, 3, 4, 5 };
        if (when.StartsWith("weekend")) days = new() { 0, 6 };

        if (hour < 0) hour = when.StartsWith("morning") ? 8 : when.StartsWith("evening") ? 18 : when.StartsWith("night") ? 21 : 9;
        r.Kind = days.Count > 0 ? "weekly" : "daily";
        r.Days = days;
        r.Hour = hour; r.Minute = minute;
        return days.Count > 0 || Regex.IsMatch(when, @"^(day|morning|evening|night)");
    }

    static DateTime ComputeNext(Routine r, DateTime from)
    {
        if (r.Kind == "interval") return from.AddMinutes(Math.Max(5, r.IntervalMinutes));
        for (int i = 0; i < 8; i++)
        {
            var candidate = from.Date.AddDays(i).AddHours(r.Hour).AddMinutes(r.Minute);
            if (candidate > from && (r.Days.Count == 0 || r.Days.Contains((int)candidate.DayOfWeek))) return candidate;
        }
        return from.AddDays(1);
    }

    public static Routine AddRoutine(string title, string task, Routine schedule)
    {
        lock (gate)
        {
            Load();
            schedule.Id = "r" + DateTime.Now.ToString("yyMMddHHmmss") + routines.Count;
            schedule.Title = title; schedule.Task = task;
            schedule.NextRun = ComputeNext(schedule, DateTime.Now);
            routines.Add(schedule);
            SaveRoutines();
        }
        Changed?.Invoke();
        return schedule;
    }

    public static void SetRoutineEnabled(Routine r, bool on)
    {
        lock (gate) { r.Enabled = on; if (on) r.NextRun = ComputeNext(r, DateTime.Now); SaveRoutines(); }
        Changed?.Invoke();
    }

    public static bool RemoveRoutine(Routine r)
    {
        bool ok;
        lock (gate) { ok = routines.Remove(r); SaveRoutines(); }
        Changed?.Invoke();
        return ok;
    }

    public static Routine? FindRoutine(string text)
    {
        var words = Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]{3,}").Select(m => m.Value).Where(w => w != "routine" && w != "the" && w != "stop").ToList();
        lock (gate)
        {
            Load();
            return routines.FirstOrDefault(r => words.Count > 0 && words.Any(w => r.Title.ToLowerInvariant().Contains(w) || r.Task.ToLowerInvariant().Contains(w)));
        }
    }

    // Checks every half minute and starts whatever is due. It only runs while Clicky is open.
    public static void StartScheduler(Settings s)
    {
        lock (gate) Load();
        timer ??= new Timer(_ =>
        {
            List<Routine> due;
            lock (gate)
            {
                var now = DateTime.Now;
                due = routines.Where(r => r.Enabled && r.NextRun <= now).ToList();
                foreach (var r in due) { r.LastRun = now; r.NextRun = ComputeNext(r, now); }
                if (due.Count > 0) SaveRoutines();
            }
            foreach (var r in due) Start(s, r.Title, r.Task, r.Title + " (routine)");
        }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public static void StopAll()
    {
        timer?.Dispose(); timer = null;
        lock (gate) foreach (var j in jobs.Where(j => j.Status == "running")) j.Cts?.Cancel();
    }
}
