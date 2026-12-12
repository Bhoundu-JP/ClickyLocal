using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ClickyLocal;

// Every tool Clicky ran, on this PC only. Secrets are masked before writing.
// The idea follows Open Ultron's action log (src/ultron/server/ultron_safety.py, Apache 2.0).
public static class ActionLog
{
    static readonly object gate = new();
    public static string PathFile => Path.Combine(Settings.Folder, "actions.log");

    public static void Add(string channel, string tool, string args, string result)
    {
        try
        {
            static string Clip(string s) { s = Redactor.Clean(s).Replace('\r', ' ').Replace('\n', ' '); return s.Length > 300 ? s[..300] : s; }
            lock (gate)
            {
                File.AppendAllText(PathFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{channel}\t{tool}\t{Clip(args)}\t{Clip(result)}{Environment.NewLine}");
                if (new FileInfo(PathFile).Length > 1_000_000) File.WriteAllLines(PathFile, File.ReadAllLines(PathFile).TakeLast(2000));
            }
        }
        catch (IOException) { }
    }

    public static List<string> Recent(int count)
    {
        try { return File.Exists(PathFile) ? File.ReadAllLines(PathFile).TakeLast(count).Reverse().ToList() : new(); }
        catch (IOException) { return new(); }
    }
}

// Which apps were in front, and for how long. Only app names are kept, never window titles.
// The approach (sample every few seconds, ignore idle time) follows Open Ultron, src/ultron/server/app_tracker.py, Apache 2.0.
public static class AppUsage
{
    const int Seconds = 5, IdleLimit = 120;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [StructLayout(LayoutKind.Sequential)] struct LastInput { public uint Size, Time; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput info);

    static readonly object gate = new();
    static System.Threading.Timer? timer;
    static Dictionary<string, Dictionary<string, int>>? days;
    static int unsaved;
    static string PathFile => Path.Combine(Settings.Folder, "app_usage.json");

    public static void Start() => timer ??= new System.Threading.Timer(_ => Tick(), null, Seconds * 1000, Seconds * 1000);

    public static void Stop() { timer?.Dispose(); timer = null; lock (gate) Save(); }

    static Dictionary<string, Dictionary<string, int>> Load()
    {
        if (days != null) return days;
        try { days = File.Exists(PathFile) ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(File.ReadAllText(PathFile)) : null; }
        catch (JsonException) { days = null; }
        return days ??= new();
    }

    static void Save()
    {
        if (days == null) return;
        var keep = days.Keys.OrderByDescending(k => k).Take(30).ToHashSet();
        foreach (var old in days.Keys.Where(k => !keep.Contains(k)).ToList()) days.Remove(old);
        try { File.WriteAllText(PathFile, JsonSerializer.Serialize(days)); } catch (IOException) { }
    }

    static void Tick()
    {
        try
        {
            var idle = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
            if (GetLastInputInfo(ref idle) && (uint)Environment.TickCount - idle.Time > IdleLimit * 1000) return;
            GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
            if (pid == 0) return;
            using var p = Process.GetProcessById((int)pid);
            var name = p.ProcessName;
            if (name is "LockApp" or "Idle" or "ClickyLocal") return;
            lock (gate)
            {
                var all = Load();
                var key = DateTime.Now.ToString("yyyy-MM-dd");
                if (!all.TryGetValue(key, out var apps)) all[key] = apps = new();
                apps[name] = apps.GetValueOrDefault(name) + Seconds;
                if (++unsaved >= 12) { unsaved = 0; Save(); }
            }
        }
        catch (ArgumentException) { } // the process ended between the two calls
        catch (InvalidOperationException) { }
    }

    public static string Describe(string day)
    {
        bool yesterday = day.Contains("yesterday", StringComparison.OrdinalIgnoreCase);
        var date = yesterday ? DateTime.Now.AddDays(-1) : DateTime.Now;
        var word = yesterday ? "Yesterday" : "Today";
        lock (gate)
        {
            if (!Load().TryGetValue(date.ToString("yyyy-MM-dd"), out var apps) || apps.Count == 0) return $"I have no app usage for {word.ToLower()} yet.";
            var top = apps.OrderByDescending(a => a.Value).Take(5)
                .Select(a => $"{a.Key} {(a.Value >= 3600 ? $"{a.Value / 3600} hours " : "")}{a.Value % 3600 / 60} minutes");
            return $"{word} you used " + string.Join(", ", top) + ".";
        }
    }
}
