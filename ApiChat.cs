using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace ClickyLocal;

// Talks to any OpenAI-compatible chat service. The rest of Clicky builds requests in Ollama's format;
// this class translates them, and translates the replies back, so both engines work with the same code.
public static class ApiChat
{
    public static string MissingKeyMessage => "Add your API key first: open Settings > AI model.";

    public static HttpRequestMessage BuildRequest(Settings s, JsonObject ollamaBody, bool stream)
    {
        if (!s.IsBuiltin && s.ApiKey.Length == 0) throw new InvalidOperationException(MissingKeyMessage);
        return s.IsBuiltin
            ? Build($"http://127.0.0.1:{LlamaServer.Port}/v1", "local", null, true, true, ollamaBody, stream)
            : Build(s.ApiBaseUrl, s.ApiModel, s.ApiKey, s.ApiVision, false, ollamaBody, stream);
    }

    // One request to any OpenAI-compatible address.
    public static HttpRequestMessage Build(string address, string model, string? key, bool vision, bool local, JsonObject ollamaBody, bool stream)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = ConvertMessages(vision, ollamaBody["messages"] as JsonArray ?? new JsonArray()),
            ["stream"] = stream
        };
        var opts = ollamaBody["options"] as JsonObject;
        if (opts?["temperature"] is JsonNode t) body["temperature"] = t.DeepClone();
        // Some online models "think" first and spend part of the limit on it, leaving an empty answer, so give them room.
        if (opts?["num_predict"] is JsonNode n) body["max_tokens"] = local ? n.GetValue<int>() : Math.Max(n.GetValue<int>(), 1500);
        if (address.Contains("openrouter", StringComparison.OrdinalIgnoreCase)) body["reasoning"] = new JsonObject { ["enabled"] = false }; // answers 2 to 3 times faster; thinking was only slowing a spoken reply
        if (local && ollamaBody["tools"] is JsonArray { Count: > 0 } list) BuiltinTools.Apply(body, ollamaBody["messages"] as JsonArray ?? new JsonArray(), list);
        else if (ollamaBody["tools"] is JsonNode tools) body["tools"] = tools.DeepClone();

        // Accept the address with or without "/chat/completions" on the end.
        var baseUrl = address.Trim().TrimEnd('/');
        if (baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) baseUrl = baseUrl[..^"/chat/completions".Length];
        var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return req;
    }

    static JsonArray ConvertMessages(bool vision, JsonArray messages)
    {
        var result = new JsonArray();
        var pendingIds = new Queue<string>();
        int counter = 0;
        foreach (var m in messages)
        {
            string role = m?["role"]?.GetValue<string>() ?? "user";
            string content = m?["content"]?.GetValue<string>() ?? "";

            if (role == "tool")
            {
                result.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = pendingIds.Count > 0 ? pendingIds.Dequeue() : "call_0",
                    ["content"] = content
                });
                continue;
            }

            if (role == "assistant" && m?["tool_calls"] is JsonArray calls && calls.Count > 0)
            {
                var outCalls = new JsonArray();
                foreach (var c in calls)
                {
                    var id = "call_" + counter++;
                    pendingIds.Enqueue(id);
                    var fn = c?["function"];
                    outCalls.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = fn?["name"]?.GetValue<string>() ?? "",
                            ["arguments"] = (fn?["arguments"] ?? new JsonObject()).ToJsonString()
                        }
                    });
                }
                result.Add(new JsonObject { ["role"] = "assistant", ["content"] = string.IsNullOrEmpty(content) ? null : content, ["tool_calls"] = outCalls });
                continue;
            }

            if (role == "user" && m?["images"] is JsonArray images && images.Count > 0)
            {
                if (vision)
                {
                    var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = content } };
                    foreach (var img in images)
                        parts.Add(new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + img?.GetValue<string>() }
                        });
                    result.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
                }
                else
                {
                    result.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = content + "\n\n[You can't see the screen right now because this AI model only reads text. If the question needs the screen, say so briefly.]"
                    });
                }
                continue;
            }

            result.Add(new JsonObject { ["role"] = role, ["content"] = content });
        }
        return result;
    }

    // Turns an OpenAI reply into the Ollama shape the rest of the code reads: { content, tool_calls: [{ function: { name, arguments } }] }.
    public static JsonNode? ParseMessage(string json)
    {
        var msg = JsonNode.Parse(json)?["choices"]?[0]?["message"];
        if (msg == null) return null;
        var outMsg = new JsonObject { ["role"] = "assistant", ["content"] = msg["content"]?.GetValue<string>() ?? "" };
        if (msg["tool_calls"] is JsonArray calls && calls.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var c in calls)
            {
                var fn = c?["function"];
                JsonNode? args = null;
                try { args = JsonNode.Parse(fn?["arguments"]?.GetValue<string>() ?? "{}"); } catch { }
                arr.Add(new JsonObject
                {
                    ["function"] = new JsonObject { ["name"] = fn?["name"]?.GetValue<string>() ?? "", ["arguments"] = args ?? new JsonObject() }
                });
            }
            outMsg["tool_calls"] = arr;
        }
        return outMsg;
    }

    public static string ErrorText(int status, string body)
    {
        var text = body.Length > 300 ? body[..300] : body;
        return status == 401 || status == 403 ? "The API rejected your key. Check it in Settings > AI model." : $"API error {status}: {text}";
    }
}
