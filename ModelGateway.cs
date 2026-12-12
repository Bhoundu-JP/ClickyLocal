using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

// One online service in the free model router.
public sealed class RouterProvider
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string KeyProtected { get; set; } = "";
    public bool Enabled { get; set; } = true;
    [JsonIgnore]
    public string Key { get => Secret.Unprotect(KeyProtected); set => KeyProtected = Secret.Protect(value); }
}

// Every model request goes through here: secrets are redacted first, then it goes to the chosen engine.
// The router follows Open Ultron's idea (src/ultron/engine/openai_compat_engines.py and server/ultron_brain.py, Apache 2.0):
// an ordered list of free providers, and this PC's own model when none of them answers. A reply that has
// started streaming is never switched to another model.
public static class ModelGateway
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };
    static readonly ConcurrentDictionary<string, DateTime> cooling = new();
    static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(3);

    // Which service answered the last request, for the dashboard.
    public static string LastProvider { get; private set; } = "";

    public static List<RouterProvider> Defaults() => new()
    {
        new RouterProvider { Name = "NVIDIA", BaseUrl = "https://integrate.api.nvidia.com/v1", Model = "nvidia/llama-3.1-nemotron-70b-instruct" },
        new RouterProvider { Name = "OpenRouter", BaseUrl = "https://openrouter.ai/api/v1", Model = "meta-llama/llama-3.3-70b-instruct:free" },
        new RouterProvider { Name = "Extra", BaseUrl = "", Model = "" },
    };

    // Returns a successful response. OpenAi says which reply format it uses (false means Ollama's).
    public static async Task<(HttpResponseMessage Response, bool OpenAi)> SendAsync(Settings s, JsonObject ollamaBody, bool stream, CancellationToken ct = default)
    {
        var body = Redactor.Request(s, ollamaBody);
        if (s.RouterEnabled) return await RouteAsync(s, body, stream, ct);

        bool api = s.UseApi;
        using var req = api ? ApiChat.BuildRequest(s, body, stream) : OllamaRequest(s, body);
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, Completion(stream), ct); }
        catch (HttpRequestException) { throw new InvalidOperationException(api ? (s.IsBuiltin ? "The built-in AI is still starting. Try again in a few seconds." : "Can't reach the API. Check your internet and the address in Settings.") : "Ollama isn't running. Start Ollama and try again."); }
        if (!resp.IsSuccessStatusCode)
        {
            using (resp)
            {
                var error = await resp.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException(api ? ApiChat.ErrorText((int)resp.StatusCode, error) : $"Local model error {(int)resp.StatusCode}: {(error.Length > 200 ? error[..200] : error)}");
            }
        }
        LastProvider = s.IsBuiltin ? "Built-in AI" : api ? "API" : "Ollama";
        return (resp, api);
    }

    static HttpCompletionOption Completion(bool stream) => stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;

    static HttpRequestMessage OllamaRequest(Settings s, JsonObject body)
    {
        var copy = (JsonObject)body.DeepClone();
        copy["keep_alive"] ??= "30m";
        return new HttpRequestMessage(HttpMethod.Post, s.OllamaUrl.TrimEnd('/') + "/api/chat")
        {
            Content = new StringContent(copy.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    static async Task<(HttpResponseMessage, bool)?> Attempt(HttpRequestMessage req, bool stream, int seconds, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        var resp = await Http.SendAsync(req, Completion(stream), limit.Token);
        return (resp, true);
    }

    static async Task<(HttpResponseMessage, bool)> RouteAsync(Settings s, JsonObject body, bool stream, CancellationToken ct)
    {
        foreach (var p in s.Router.Where(p => p.Enabled && p.BaseUrl.Length > 0 && p.Model.Length > 0 && p.KeyProtected.Length > 0))
        {
            if (cooling.TryGetValue(p.Name, out var until) && until > DateTime.UtcNow) continue;
            try
            {
                using var req = ApiChat.Build(p.BaseUrl, p.Model, p.Key, s.ApiVision, false, body, stream);
                var (resp, _) = (await Attempt(req, stream, stream ? 20 : 45, ct))!.Value;
                if (resp.IsSuccessStatusCode)
                {
                    LastProvider = p.Name;
                    Log.Write(s, "router: answered by " + p.Name);
                    return (resp, true);
                }
                int code = (int)resp.StatusCode;
                resp.Dispose();
                // Rate limits, server faults and bad keys won't fix themselves in seconds, so skip this provider for a while.
                if (code is 401 or 403 or 408 or 429 || code >= 500) cooling[p.Name] = DateTime.UtcNow + Cooldown;
                Log.Write(s, $"router: {p.Name} returned {code}, trying the next one");
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                cooling[p.Name] = DateTime.UtcNow + Cooldown;
                Log.Write(s, $"router: {p.Name} did not answer, trying the next one");
            }
        }

        // Nothing online answered: this PC's Ollama, then the built-in AI.
        try
        {
            using var req = OllamaRequest(s, body);
            var resp = await Http.SendAsync(req, Completion(stream), ct);
            if (resp.IsSuccessStatusCode)
            {
                LastProvider = "Ollama on this PC";
                Log.Write(s, "router: answered by Ollama on this PC");
                return (resp, false);
            }
            resp.Dispose();
        }
        catch (HttpRequestException) { }

        if (LlamaServer.Installed)
        {
            await LlamaServer.EnsureAsync(_ => { });
            using var req = ApiChat.Build($"http://127.0.0.1:{LlamaServer.Port}/v1", "local", null, true, true, body, stream);
            var resp = await Http.SendAsync(req, Completion(stream), ct);
            if (resp.IsSuccessStatusCode)
            {
                LastProvider = "Built-in AI";
                Log.Write(s, "router: answered by the built-in AI");
                return (resp, true);
            }
            resp.Dispose();
        }
        throw new InvalidOperationException("No model answered: the online providers failed and no local model is running.");
    }
}
