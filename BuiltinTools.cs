using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClickyLocal;

// The built-in AI's chat template has no place for tools, so llama.cpp silently drops them and the model never knows
// that it can act. This puts the tool list into the prompt instead, and makes the server accept only a reply that is
// either one tool call or an answer. The rest of Clicky sees ordinary tool calls.
public static class BuiltinTools
{
    // Worked examples. A small model answers in words instead of acting without them.
    static readonly (string User, string Tool, string Reply)[] Examples =
    {
        ("Click the Save button", "click_ui", """{"tool":"click_ui","arguments":{"name":"Save"}}"""),
        ("Read C:/Notes/todo.txt. What is first?", "read_file", """{"tool":"read_file","arguments":{"path":"C:/Notes/todo.txt"}}"""),
        ("Tool result of read_file:\n1. Buy milk\n2. Call Sam", "read_file", """{"answer":"The first thing is to buy milk."}"""),
        ("How much memory is in use?", "pc_info", """{"tool":"pc_info","arguments":{}}"""),
        ("What is in D:/Music?", "list_files", """{"tool":"list_files","arguments":{"path":"D:/Music"}}"""),
        ("Type good morning", "type_text", """{"tool":"type_text","arguments":{"text":"good morning"}}"""),
        ("Press control c", "press_keys", """{"tool":"press_keys","arguments":{"keys":"ctrl+c"}}"""),
        ("Scroll up a bit", "scroll", """{"tool":"scroll","arguments":{"direction":"up","amount":1}}"""),
        ("Who wrote Hamlet?", "", """{"answer":"William Shakespeare wrote Hamlet."}"""),
        ("Circle the menu icon", "draw_on_screen", """{"tool":"draw_on_screen","arguments":{"name":"menu","shape":"circle"}}"""),
    };

    // Changes a request in place: body is in the OpenAI format, messages and tools are in Ollama's.
    public static void Apply(JsonObject body, JsonArray messages, JsonArray tools)
    {
        var names = new HashSet<string>();
        var list = new StringBuilder();
        var choices = new JsonArray();
        foreach (var fn in tools.Select(t => t?["function"]).OfType<JsonObject>())
        {
            var name = fn["name"]?.GetValue<string>() ?? "";
            if (name.Length == 0 || !names.Add(name)) continue;
            var required = (fn["parameters"]?["required"] as JsonArray)?.Select(r => r?.GetValue<string>() ?? "").ToHashSet() ?? new();
            var properties = new JsonObject();
            foreach (var p in fn["parameters"]?["properties"] as JsonObject ?? new JsonObject())
                properties[p.Key] = Simple(p.Value);
            list.Append("- ").Append(name).Append('(')
                .AppendJoin(", ", properties.Select(p => (required.Contains(p.Key) ? "" : "optional ") + p.Key)).Append("): ")
                .Append(fn["description"]?.GetValue<string>() ?? "").Append('\n');
            var needed = required.Where(properties.ContainsKey).ToList();
            choices.Add(Shape(new JsonObject
            {
                ["tool"] = new JsonObject { ["const"] = name },
                ["arguments"] = Shape(properties, needed)
            }));
        }
        choices.Add(Shape(new JsonObject { ["answer"] = new JsonObject { ["type"] = "string" } }));

        var result = new JsonArray();
        var system = string.Join("\n", messages.Where(m => Role(m) == "system").Select(Content));
        result.Add(Message("system", system + "\n\nTools:\n" + list +
            "\nReply with one JSON object only. To use a tool: {\"tool\": \"name\", \"arguments\": {...}}. " +
            "When no tool is needed, or a tool result already gives the answer: {\"answer\": \"short spoken answer\"}. " +
            "Never say you cannot access the PC, use a tool. Never make up what a file or the screen contains."));
        foreach (var e in Examples.Where(e => e.Tool.Length == 0 || names.Contains(e.Tool)))
        {
            result.Add(Message("user", e.User));
            result.Add(Message("assistant", e.Reply));
        }
        foreach (var m in messages.Where(m => Role(m) != "system"))
        {
            if (Role(m) == "tool") result.Add(Message("user", $"Tool result of {m?["tool_name"]?.GetValue<string>()}:\n{Content(m)}"));
            else if (m?["tool_calls"] is JsonArray calls && calls.Count > 0)
                result.Add(Message("assistant", new JsonObject
                {
                    ["tool"] = calls[0]?["function"]?["name"]?.DeepClone(),
                    ["arguments"] = calls[0]?["function"]?["arguments"]?.DeepClone() ?? new JsonObject()
                }.ToJsonString()));
            else result.Add(Message(Role(m), Content(m)));
        }

        body["messages"] = result;
        body["temperature"] = 0;
        body["max_tokens"] = Math.Max(body["max_tokens"]?.GetValue<int>() ?? 0, 800); // a cut-off reply is not valid JSON
        body["response_format"] = new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = new JsonObject { ["name"] = "step", ["schema"] = new JsonObject { ["anyOf"] = choices } }
        };
    }

    // The model's reply as an Ollama message: a tool call, or plain words.
    public static JsonObject Parse(string content)
    {
        JsonObject? reply = null;
        try { reply = JsonNode.Parse(content) as JsonObject; }
        catch (JsonException) { }
        if (reply?["tool"] is JsonNode tool)
            return new JsonObject
            {
                ["role"] = "assistant", ["content"] = "",
                ["tool_calls"] = new JsonArray { new JsonObject { ["function"] = new JsonObject { ["name"] = tool.DeepClone(), ["arguments"] = reply["arguments"]?.DeepClone() ?? new JsonObject() } } }
            };
        if (reply?["answer"] is JsonNode answer) return Message("assistant", answer.GetValue<string>());
        // Half a JSON object must not be read aloud or acted on.
        return Message("assistant", content.TrimStart().StartsWith('{') ? "I couldn't finish that step. Try a shorter request." : content);
    }

    // True for a refusal in place of a tool call.
    public static bool GaveUp(JsonObject reply) => reply["tool_calls"] == null &&
        System.Text.RegularExpressions.Regex.IsMatch(Content(reply).Replace('\u2019', '\''), @"\b(can't|cannot|can not|unable to|don't have (?:access|the ability)|not able to)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Keeps only the plain types. Plugins can send any schema, and the server refuses a request it can't turn into a grammar.
    static JsonObject Simple(JsonNode? schema) =>
        schema?["type"] is JsonValue v && v.TryGetValue<string>(out var type) && type is "string" or "integer" or "number" or "boolean"
            ? new JsonObject { ["type"] = type } : new JsonObject();

    static JsonObject Shape(JsonObject properties, IEnumerable<string>? required = null) => new()
    {
        ["type"] = "object",
        ["required"] = new JsonArray((required ?? properties.Select(p => p.Key)).Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
        ["properties"] = properties,
        ["additionalProperties"] = false
    };

    static string Role(JsonNode? m) => m?["role"]?.GetValue<string>() ?? "user";
    static string Content(JsonNode? m) => m?["content"]?.GetValue<string>() ?? "";
    static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };
}
