using System;
using System.Diagnostics;
using System.IO;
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
                if (proc is not { HasExited: false })
                {
                    KillStray();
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
    static void KillStray()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("llama-server"))
                try { if (string.Equals(p.MainModule?.FileName, Path.Combine(Dir, "llama-server.exe"), StringComparison.OrdinalIgnoreCase)) p.Kill(true); } catch { }
        }
        catch { }
    }

    public static void Stop()
    {
        try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
        proc = null;
    }
}
