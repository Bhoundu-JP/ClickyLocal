using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

// Makes sure Ollama is running (starting it if needed), the chosen model is installed, and the model is loaded.
public static class OllamaServer
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    static Process? proc;

    static string? FindExe()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama.exe");
        if (File.Exists(local)) return local;
        var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama", "ollama.exe");
        if (File.Exists(pf)) return pf;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => { try { return Path.Combine(d.Trim(), "ollama.exe"); } catch { return ""; } })
            .FirstOrDefault(File.Exists);
    }

    static async Task<JsonNode?> TagsAsync(string url)
    {
        try { return JsonNode.Parse(await Http.GetStringAsync(url.TrimEnd('/') + "/api/tags")); }
        catch { return null; }
    }

    static bool IsLocal(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    // Switches between the local model and the API. Going to the API frees the local model's memory;
    // going back to local starts Ollama again if needed and loads the model.
    public static event Action? EngineChanged;

    public static async Task SetProviderAsync(Settings s, string provider, Action<string> status)
    {
        s.Provider = provider;
        s.Save();
        EngineChanged?.Invoke();
        await UnloadAsync(s, keepBuiltin: true);
        if (provider != "api") await EnsureAsync(s, status);
        if (provider != "builtin") LlamaServer.Stop();
    }

    public static async Task EnsureAsync(Settings s, Action<string> status)
    {
        if (s.IsBuiltin) { await LlamaServer.EnsureAsync(status); return; }
        if (s.UseApi) return;
        try
        {
            var tags = await TagsAsync(s.OllamaUrl);
            if (tags == null)
            {
                if (!IsLocal(s.OllamaUrl)) { status("Can't reach Ollama at " + s.OllamaUrl); return; }
                var exe = FindExe();
                if (exe == null) { status("Ollama isn't installed. Install it from ollama.com."); return; }
                status("Starting Ollama...");
                proc = Process.Start(new ProcessStartInfo(exe, "serve") { UseShellExecute = false, CreateNoWindow = true });
                for (int i = 0; i < 60 && tags == null; i++)
                {
                    await Task.Delay(500);
                    tags = await TagsAsync(s.OllamaUrl);
                }
                if (tags == null) { status("Ollama didn't start."); return; }
            }

            var have = (tags["models"] as JsonArray)?.Select(m => m?["name"]?.GetValue<string>() ?? "").ToList() ?? new();
            bool hasModel = have.Any(n => n.Equals(s.Model, StringComparison.OrdinalIgnoreCase)
                || n.Equals(s.Model + ":latest", StringComparison.OrdinalIgnoreCase));
            if (!hasModel)
            {
                status($"Downloading model {s.Model} (first run only)...");
                if (!await PullAsync(s)) { status($"Couldn't download {s.Model}. Check your internet."); return; }
            }

            // Load the model into memory now so the first question isn't slow.
            using var warm = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            var body = new JsonObject { ["model"] = s.Model, ["keep_alive"] = "30m" }.ToJsonString();
            await warm.PostAsync(s.OllamaUrl.TrimEnd('/') + "/api/generate", new StringContent(body, Encoding.UTF8, "application/json"));
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(Settings.Folder, "debug.log"), $"{DateTime.Now:T} ollama error: {ex.GetType().Name}: {ex.Message}\n"); } catch { }
        }
    }

    static async Task<bool> PullAsync(Settings s)
    {
        using var pull = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var body = new JsonObject { ["model"] = s.Model, ["stream"] = false }.ToJsonString();
        using var resp = await pull.PostAsync(s.OllamaUrl.TrimEnd('/') + "/api/pull", new StringContent(body, Encoding.UTF8, "application/json"));
        return resp.IsSuccessStatusCode;
    }

    // Frees the model's memory (GPU and RAM) right away; if Clicky started Ollama, shuts it down completely.
    public static async Task UnloadAsync(Settings s, bool keepBuiltin = false)
    {
        if (!keepBuiltin) LlamaServer.Stop();
        try
        {
            var body = new JsonObject { ["model"] = s.Model, ["keep_alive"] = 0 }.ToJsonString();
            await Http.PostAsync(s.OllamaUrl.TrimEnd('/') + "/api/generate", new StringContent(body, Encoding.UTF8, "application/json"));
        }
        catch { }
        Stop();
    }

    // Only stops Ollama if Clicky started it; an Ollama you were already running is left alone.
    public static void Stop()
    {
        try { if (proc is { HasExited: false }) proc.Kill(true); } catch { }
    }
}
