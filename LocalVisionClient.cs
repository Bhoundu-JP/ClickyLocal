using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ClickyLocal;

public sealed record Point2(double X, double Y, string Label, int Screen);

public sealed class LocalVisionClient
{
    public void AddHistory(string question, string answer)
    {
        history.Add(("user", question));
        history.Add(("assistant", answer));
        while (history.Count > 12) history.RemoveAt(0);
    }

    // extras adds what Clicky remembers and any skill that matches the question.
    public string BuildSystemPrompt(string? question = null, bool extras = true)
    {
        bool hasName = !string.IsNullOrWhiteSpace(settings.UserName);
        var name = hasName ? settings.UserName : "the user";
        return
            $"You are Clicky, a warm, easygoing buddy who sits beside {name} while they work, like a friendly colleague glancing at their screen. " +
            "You can see their screen through the attached screenshots. " +
            "Talk the way a real person talks out loud: relaxed and natural, with contractions, a bit of personality, and a light touch of humor when it fits. " +
            "Keep it brief, usually three to five sentences unless the profile below says otherwise, in plain spoken language: no lists, no markdown, no emojis, no headings, and never read out symbols, file paths or code. " +
            "Don't open with filler like 'Sure' or 'Certainly' and don't repeat the question back; just answer like a friend would. " +
            "When you say where something is, describe it casually, for example 'it's right up in the top left corner', and never mention screen numbers, pixels or coordinates. " +
            "If a request is only a fragment or does not make sense, ask one short question to clarify instead of guessing. " +
            "If the question is general knowledge and not about the screen (for example 'what is a validator'), answer it from what you know and never say it is not on the screen. " +
            "Base what you say on what is actually visible. If you can't see something or don't know, say so honestly and lightly. " +
            "React naturally now and then, like 'nice' or 'ooh, that one's tricky', but don't overdo it." +
            (hasName ? $" Use {name}'s name only occasionally, when it feels natural." : "") +
            (string.IsNullOrWhiteSpace(settings.ExtraInstructions) ? "" : " Also: " + settings.ExtraInstructions.Trim()) +
            Profile.PromptPart() +
            WindowInfo.PromptPart() +
            " You are also their all-round personal assistant for everyday life: when they bring up tasks, plans, drafts, decisions or questions, help directly with a concrete next step, " +
            "and offer to save a task or set a reminder when it fits. Right now it is " + DateTime.Now.ToString("dddd, d MMMM yyyy, h:mm tt") + "." +
            (extras ? Extras.PromptBlock(settings, question, false) : "");
    }

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(180) };
    readonly Settings settings;

    string Endpoint => settings.OllamaUrl.TrimEnd('/') + "/api/chat";
    readonly List<(string role, string text)> history = new();

    public LocalVisionClient(Settings s) { settings = s; }

    // Streams the reply and hands each finished sentence to onSentence as soon as it exists, so speech can start early.
    public async Task<string> AskAsync(string question, List<Shot> shots, string? hint = null, Action<string>? onSentence = null)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = BuildSystemPrompt(question) } };
        foreach (var (role, text) in history)
            messages.Add(new JsonObject { ["role"] = role, ["content"] = text });

        var images = new JsonArray();
        var labels = new StringBuilder();
        foreach (var s in shots)
        {
            images.Add(Convert.ToBase64String(s.Jpeg));
            labels.AppendLine($"screen{s.Index} ({s.ImgW}x{s.ImgH}){(s.HasCursor ? " - cursor is here" : "")}");
        }
        labels.Append(question);
        if (!string.IsNullOrEmpty(hint)) labels.Append("\n\n[Note for you, don't mention this note: " + hint + "]");
        var userMessage = new JsonObject { ["role"] = "user", ["content"] = labels.ToString() };
        if (images.Count > 0) userMessage["images"] = images;
        messages.Add(userMessage);

        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["stream"] = onSentence != null,
            ["think"] = settings.Thinking,
            ["options"] = new JsonObject { ["temperature"] = settings.Temperature, ["num_predict"] = settings.MaxTokens },
            ["messages"] = messages
        };

        var answer = onSentence != null ? await StreamChatAsync(body, onSentence) : await PostChatAsync(body);
        history.Add(("user", question));
        history.Add(("assistant", answer));
        while (history.Count > 12) history.RemoveAt(0);
        return answer;
    }

    // Focused grounding call: the model reports a pixel position far more reliably when asked only for that.
    public async Task<(double x, double y, int screen)?> LocateAsync(string question, Shot shot)
    {
        var prompt = $"The image is {shot.ImgW}x{shot.ImgH} pixels. The user asks: \"{question}\"\n" +
            "If this asks where something is, or to show or point at something on the screen, locate that thing and reply only with its center as [x,y] in pixels. " +
            "If it does not ask about a location, or the thing is not visible, reply only [none].";
        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["stream"] = false,
            ["think"] = false,
            ["options"] = new JsonObject { ["temperature"] = 0, ["num_predict"] = 30 },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = prompt, ["images"] = new JsonArray { Convert.ToBase64String(shot.Jpeg) } }
            }
        };
        var reply = await PostChatAsync(body);
        var m = Regex.Match(reply, @"\[\s*(\d+)\s*,\s*(\d+)\s*\]");
        if (!m.Success) return null;
        return (double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value), shot.Index);
    }

    // Splits a spoken request like "show me the start button then the battery icon" into separate items.
    public async Task<List<string>> ExtractTargetsAsync(string question)
    {
        var prompt = $"A user said: \"{question}\"\n" +
            "List each separate item on their screen that they want to be shown or located (buttons, icons, labels), in the order mentioned. " +
            "Write one short noun phrase per line, such as \"start button\" or \"battery icon\". " +
            "Only include items they ask to find, locate, show or point at. Do not include landmarks that are only used to describe a place " +
            "(for example, for \"near the menu options like new and search, locate the start button\" the answer is only: start button). " +
            "If there is nothing to locate, write NONE.";
        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["stream"] = false,
            ["think"] = false,
            ["options"] = new JsonObject { ["temperature"] = 0, ["num_predict"] = 60 },
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } }
        };
        var reply = await PostChatAsync(body);
        return reply.Split('\n')
            .Select(l => Regex.Replace(l, @"^[\s\-\*\d\.\)]+", "").Trim().Trim('"', '\'', '.'))
            .Where(l => l.Length > 1 && !l.Equals("NONE", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
    }

    // Text-only: choosing a name from a list is far easier for a small model than reading pixel coordinates.
    public async Task<int> PickAsync(string question, List<string> names)
    {
        var list = new StringBuilder();
        for (int i = 0; i < names.Count; i++) list.AppendLine($"{i + 1}. {names[i]}");
        var prompt = $"A user asked: \"{question}\"\n" +
            $"These are the controls and labels visible on their screen, numbered:\n{list}" +
            "Match by meaning, not only spelling (for example wifi means Network or Internet access, battery means Power or Battery status, sound means Volume). " +
            "Which one is the thing the user is asking about? Reply with its number only if that control clearly is what they mean. " +
            "If you are not sure, or the item is not in the list, reply 0.";
        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["stream"] = false,
            ["think"] = false,
            ["options"] = new JsonObject { ["temperature"] = 0, ["num_predict"] = 8 },
            ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } }
        };
        var reply = await PostChatAsync(body);
        var m = Regex.Match(reply, @"\d+");
        return m.Success && int.TryParse(m.Value, out var n) && n >= 0 && n <= names.Count ? n : 0;
    }

    static readonly Regex SentenceEnd = new(@"^(.{12,}?[.!?])(\s+|$)", RegexOptions.Singleline);

    async Task<string> StreamChatAsync(JsonObject body, Action<string> onSentence)
    {
        bool api = settings.UseApi;
        HttpRequestMessage req;
        if (api) req = ApiChat.BuildRequest(settings, body, true);
        else
        {
            body["keep_alive"] ??= "30m";
            req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };
        }
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead); }
        catch (HttpRequestException) { throw new InvalidOperationException(api ? (settings.IsBuiltin ? "The built-in AI is still starting. Try again in a few seconds." : "Can't reach the API. Check your internet and the address in Settings.") : "Ollama isn't running. Start Ollama and try again."); }
        finally { req.Dispose(); }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync();
                throw new InvalidOperationException(api ? ApiChat.ErrorText((int)resp.StatusCode, err) : $"Local model error {(int)resp.StatusCode}: {Trim(err)}");
            }
            using var reader = new System.IO.StreamReader(await resp.Content.ReadAsStreamAsync());
            var all = new StringBuilder();
            var pending = new StringBuilder();
            string? line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                if (line.Length == 0) continue;
                string? piece;
                if (api)
                {
                    if (!line.StartsWith("data:")) continue;
                    var data = line[5..].Trim();
                    if (data == "[DONE]") break;
                    piece = JsonNode.Parse(data)?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>();
                }
                else piece = JsonNode.Parse(line)?["message"]?["content"]?.GetValue<string>();
                if (string.IsNullOrEmpty(piece)) continue;
                all.Append(piece);
                pending.Append(piece);
                while (true)
                {
                    var m = SentenceEnd.Match(pending.ToString());
                    // A sentence is only complete once whitespace follows its punctuation, so "3.5" or "e.g." isn't cut in half.
                    if (!m.Success || m.Groups[2].Length == 0) break;
                    onSentence(m.Groups[1].Value.Trim());
                    pending.Remove(0, m.Length);
                }
            }
            var rest = pending.ToString().Trim();
            if (rest.Length > 0) onSentence(rest);
            return all.ToString().Trim();
        }
    }

    async Task<string> PostChatAsync(JsonObject body)
    {
        bool api = settings.UseApi;
        using var req = api ? ApiChat.BuildRequest(settings, body, false) : new HttpRequestMessage(HttpMethod.Post, Endpoint);
        if (!api)
        {
            body["keep_alive"] ??= "30m";
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req); }
        catch (HttpRequestException) { throw new InvalidOperationException(api ? (settings.IsBuiltin ? "The built-in AI is still starting. Try again in a few seconds." : "Can't reach the API. Check your internet and the address in Settings.") : "Ollama isn't running. Start Ollama and try again."); }

        using (resp)
        {
            var json = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException(api ? ApiChat.ErrorText((int)resp.StatusCode, json) : $"Local model error {(int)resp.StatusCode}: {Trim(json)}");
            return (api ? ApiChat.ParseMessage(json) : JsonNode.Parse(json)?["message"])?["content"]?.GetValue<string>() ?? "";
        }
    }

    static string Trim(string s) => s.Length > 300 ? s[..300] : s;

    static readonly Regex PointRx = new(@"\[POINT:(\d+),(\d+)(?::([^:\]]*))?(?::screen(\d+))?\]", RegexOptions.IgnoreCase);

    public static (string spoken, List<Point2> points) Parse(string reply)
    {
        var pts = new List<Point2>();
        foreach (Match m in PointRx.Matches(reply))
        {
            int screen = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 0;
            pts.Add(new Point2(double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value), m.Groups[3].Value.Trim(), screen));
        }
        var spoken = Regex.Replace(PointRx.Replace(reply, ""), @"\[POINT:none\]", "", RegexOptions.IgnoreCase).Trim();
        return (spoken, pts);
    }
}
