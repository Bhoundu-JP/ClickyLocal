using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace ClickyLocal;

// The built-in AI: runs the bundled llama.cpp server with the bundled vision model, fully offline, on this PC.
public static class LlamaServer
{
    public const int Port = 8179;
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "llama");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    static Process? proc;
    static readonly object gate = new();

    public static bool Installed => File.Exists(Path.Combine(Dir, "llama-server.exe")) && File.Exists(Path.Combine(Dir, "model.gguf"));

    static async Task<bool> HealthyAsync()
    {
        try { using var r = await Http.GetAsync($"http://127.0.0.1:{Port}/health"); return r.IsSuccessStatusCode; }
        catch { return false; }
    }

    public static async Task EnsureAsync(Action<string> status)
    {
        try
        {
            if (await HealthyAsync()) return;
            if (!Installed) { status("The built-in AI files are missing. Reinstall Clicky."); return; }
            lock (gate)
            {
                // Another Clicky (for example one started by a different program) may own the server and only be
                // slow to answer. Wait for it and never stop it.
                if (proc is not { HasExited: false } && !KillStray())
                {
                    var args = $"-m \"{Path.Combine(Dir, "model.gguf")}\" --host 127.0.0.1 --port {Port} -c 8192 -np 1 --jinja --image-max-tokens 700";
                    var mm = Path.Combine(Dir, "mmproj.gguf");
                    if (File.Exists(mm)) args += $" --mmproj \"{mm}\"";
                    proc = Process.Start(new ProcessStartInfo(Path.Combine(Dir, "llama-server.exe"), args)
                    {
                        WorkingDirectory = Dir, UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    });
                    if (proc != null) { proc.OutputDataReceived += (_, _) => { }; proc.ErrorDataReceived += (_, _) => { }; proc.BeginOutputReadLine(); proc.BeginErrorReadLine(); }
                }
            }
            status("Starting the built-in AI...");
            for (int i = 0; i < 120; i++)
            {
                if (await HealthyAsync()) { status("The built-in AI is ready."); return; }
                if (proc is { HasExited: true }) { status("The built-in AI stopped. Your PC may be low on memory."); return; }
                await Task.Delay(1000);
            }
            status("The built-in AI is taking long to start.");
        }
        catch (Exception ex) { status("The built-in AI did not start: " + ex.Message); }
    }

    // Kills a llama-server left over from a crashed Clicky, so the port is free.
    // Returns true when one belongs to a Clicky that is still running; that one is left alone.
    static bool KillStray()
    {
        bool inUse = false;
        try
        {
            foreach (var p in Process.GetProcessesByName("llama-server"))
                try
                {
                    if (!string.Equals(p.MainModule?.FileName, Path.Combine(Dir, "llama-server.exe"), StringComparison.OrdinalIgnoreCase)) continue;
                    if (OwnerRunning(p)) inUse = true;
                    else p.Kill(true);
                }
                catch { }
        }
        catch { }
        return inUse;
    }

    // True when the process that started p is still running. Windows reuses process numbers, so a "parent" that is
    // younger than its child is a different program. When this can't be read, the answer is yes, so nothing is killed.
    public static bool OwnerRunning(Process p)
    {
        int parent;
        try
        {
            using var search = new System.Management.ManagementObjectSearcher($"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId={p.Id}");
            using var found = search.Get();
            parent = found.Cast<System.Management.ManagementObject>().Select(o => Convert.ToInt32(o["ParentProcessId"])).First();
        }
        catch (Exception) { return true; }
        try
        {
            using var owner = Process.GetProcessById(parent);
            return owner.ProcessName.Equals("ClickyLocal", StringComparison.OrdinalIgnoreCase) && owner.StartTime <= p.StartTime;
        }
        catch (ArgumentException) { return false; } // the owner has ended
        catch (Exception) { return true; }
    }

    public static void Stop()
    {
        try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
        proc = null;
    }
}
