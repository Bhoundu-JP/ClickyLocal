using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ClickyLocal;

// Lets another AI program on this PC use Clicky, over MCP on stdio ("ClickyLocal.exe --mcp").
// Nothing happens without a yes on this PC: once per session to see and control the screen, and again for each
// action that could send, delete or close something. Esc twice stops it until the program asks to resume and you agree.
// The tool set follows Freefall's MCP server (MIT), src/freefall/mcp_server.py.
public sealed class ClickyMcpServer
{
    readonly Settings settings;
    readonly PcAgent agent;
    readonly TextReader input;
    readonly TextWriter output;
    readonly Func<string, Task<bool>> ask;
    readonly SemaphoreSlim oneAtATime = new(1, 1);
    bool allowed, stopped;
    Shot? lastShot;

    public ClickyMcpServer(Settings s, TextReader from, TextWriter to, Func<string, Task<bool>> consent)
    {
        input = from;
        output = TextWriter.Synchronized(to);
        ask = consent;
        settings = s;
        settings.AskBeforeRisky = true; // an outside program never gets to act unasked; this is not saved
        agent = new PcAgent(s, new LocalVisionClient(s));
        Panic.Stopped += () => stopped = true;
    }

    public async Task RunAsync()
    {
        var running = new List<Task>();
        while (await input.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonNode? id = null;
            try
            {
                var message = JsonNode.Parse(line);
                id = message?["id"]?.DeepClone();
                var method = message?["method"]?.GetValue<string>();
                if (id == null) continue; // a notification needs no answer
                switch (method)
                {
                    case "initialize":
                        Reply(id, new JsonObject
                        {
                            ["protocolVersion"] = "2024-11-05",
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                            ["serverInfo"] = new JsonObject { ["name"] = "clickylocal", ["version"] = "1.0" }
                        });
                        break;
                    case "ping": Reply(id, new JsonObject()); break;
                    case "tools/list": Reply(id, new JsonObject { ["tools"] = Tools() }); break;
                    case "tools/call":
                        // In the background, so that session_stop is read while a task is still running.
                        running.RemoveAll(t => t.IsCompleted);
                        running.Add(AnswerAsync(id, message!["params"] as JsonObject ?? new JsonObject()));
                        break;
                    default: Fail(id, -32601, "Unknown method: " + method); break;
                }
            }
            catch (JsonException) { Fail(id, -32700, "That was not JSON."); }
            catch (Exception ex) { if (id != null) Fail(id, -32603, ex.Message); }
        }
        await Task.WhenAll(running);
    }

    async Task AnswerAsync(JsonNode id, JsonObject call)
    {
        await Task.Yield();
        try { Reply(id, await CallAsync(call)); }
        catch (Exception ex) { Fail(id, -32603, ex.Message); }
    }

    static JsonObject Tool(string name, string description, string schema) =>
        new() { ["name"] = name, ["description"] = description, ["inputSchema"] = JsonNode.Parse(schema) };

    static JsonArray Tools() => new()
    {
        Tool("desktop_observe", "Take a picture of the screen the user's pointer is on. Secrets and password managers are blacked out.", """{"type":"object","properties":{}}"""),
        Tool("desktop_act", "Do one action. x and y are pixels in the last desktop_observe picture.",
            """{"type":"object","properties":{"action":{"type":"string","enum":["click","type","key","scroll","drag","wait"]},"x":{"type":"integer"},"y":{"type":"integer"},"to_x":{"type":"integer"},"to_y":{"type":"integer"},"button":{"type":"string","enum":["left","right","middle"]},"count":{"type":"integer"},"text":{"type":"string"},"keys":{"type":"string","description":"For example ctrl+s"},"direction":{"type":"string","enum":["up","down","left","right"]},"amount":{"type":"integer"},"seconds":{"type":"number"}},"required":["action"]}"""),
        Tool("session_status", "Whether the user has allowed this session, and whether it is stopped.", """{"type":"object","properties":{}}"""),
        Tool("session_stop", "Stop, and let go of any held key or button.", """{"type":"object","properties":{}}"""),
        Tool("session_resume", "Ask the user to let a stopped session continue.", """{"type":"object","properties":{}}"""),
        Tool("clicky_ask", "Give Clicky a task in plain words. It asks the user before anything risky.", """{"type":"object","properties":{"question":{"type":"string"}},"required":["question"]}""")
    };

    static JsonObject Text(string text, bool error = false) =>
        new() { ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } }, ["isError"] = error };

    async Task<JsonObject> CallAsync(JsonObject call)
    {
        var name = call["name"]?.GetValue<string>() ?? "";
        var args = call["arguments"] as JsonObject ?? new JsonObject();
        if (name == "session_status") return Text($"allowed={allowed} stopped={stopped} dry_run={settings.DryRun}");
        if (name == "session_stop") { Panic.Trigger(); return Text("Stopped."); }
        if (name == "session_resume")
        {
            if (!await ask("Another program wants to continue after you stopped it. Allow?")) return Text("The user said no.", true);
            stopped = false;
            return Text("Resumed.");
        }
        if (stopped) return Text("The session is stopped. Call session_resume to ask the user.", true);
        if (name is not ("desktop_observe" or "desktop_act" or "clicky_ask")) return Text("Unknown tool: " + name, true);

        await oneAtATime.WaitAsync();
        try
        {
            if (stopped) return Text("Stopped by the user.", true);
            if (!allowed)
            {
                allowed = await ask("Another program on this PC wants to see your screen and control your mouse and keyboard through Clicky. Allow it for this session?");
                if (!allowed) return Text("The user said no.", true);
            }
            if (name == "desktop_observe") return Observe();
            if (name == "desktop_act") return await ActAsync(args);
            var question = args["question"]?.GetValue<string>() ?? "";
            return Text(await agent.RunAsync(question, ask, _ => { }));
        }
        catch (OperationCanceledException) { return Text("Stopped by the user.", true); }
        finally { oneAtATime.Release(); }
    }

    JsonObject Observe()
    {
        var shots = ScreenGrab.CaptureAll(false, settings);
        var shot = shots.FirstOrDefault(s => s.HasCursor) ?? shots.FirstOrDefault();
        if (shot == null) return Text("The screen could not be captured.", true);
        lastShot = shot;
        var result = Text($"Picture is {shot.ImgW}x{shot.ImgH}.");
        ((JsonArray)result["content"]!).Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(shot.Jpeg), ["mimeType"] = "image/jpeg" });
        return result;
    }

    // Picture pixels to screen pixels.
    System.Drawing.Point? Spot(JsonObject a, string x, string y)
    {
        if (lastShot is not { } shot || a[x] is null || a[y] is null) return null;
        double px = a[x]!.GetValue<double>(), py = a[y]!.GetValue<double>();
        if (px < 0 || py < 0 || px >= shot.ImgW || py >= shot.ImgH) return null;
        return new System.Drawing.Point(shot.Bounds.X + (int)(px * shot.Bounds.Width / shot.ImgW), shot.Bounds.Y + (int)(py * shot.Bounds.Height / shot.ImgH));
    }

    async Task<JsonObject> ActAsync(JsonObject a)
    {
        var action = a["action"]?.GetValue<string>() ?? "";
        var stop = Panic.Token;
        if (!settings.PcControl) return Text("PC control is switched off in Clicky's settings.", true);
        if (action == "wait")
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(a["seconds"]?.GetValue<double>() ?? 1, 0, 10)), stop);
            return Text("Waited.");
        }
        if (settings.DryRun) return Text("Dry run is on, so nothing was changed.");
        if (Desktop.Focus(settings) is { } no) return Text(no, true);

        var button = a["button"]?.GetValue<string>() ?? "left";
        var at = Spot(a, "x", "y");
        var window = Desktop.WindowTitle();
        string? question = null;
        Func<bool> act;
        switch (action)
        {
            case "click":
            {
                if (at is not { } p) return Text("click needs x and y inside the last picture.", true);
                var target = Desktop.NameAt(p.X, p.Y);
                if (Risk.Name(target)) question = $"The other program wants to click \"{Clip(target)}\" in {window}. Allow?";
                act = () => Input.Click(p.X, p.Y, button, a["count"]?.GetValue<int>() ?? 1);
                break;
            }
            case "drag":
            {
                if (at is not { } from || Spot(a, "to_x", "to_y") is not { } to) return Text("drag needs x, y, to_x and to_y inside the last picture.", true);
                var target = Desktop.NameAt(to.X, to.Y);
                if (Risk.Name(target)) question = $"The other program wants to drag something onto \"{Clip(target)}\". Allow?";
                act = () => Input.Drag(from, to, stop);
                break;
            }
            case "scroll":
            {
                var direction = a["direction"]?.GetValue<string>() ?? "down";
                var p = at ?? Input.Pointer();
                int notches = Math.Clamp(a["amount"]?.GetValue<int>() ?? 3, 1, 30) * (direction is "up" or "left" ? -1 : 1);
                act = () => Input.Scroll(p.X, p.Y, notches, direction is "left" or "right");
                break;
            }
            case "key":
            {
                var keys = a["keys"]?.GetValue<string>() ?? "";
                if (Input.ParseChord(keys) == null) return Text("That is not a key combination.", true);
                // The Windows key opens system menus and the Run box, so it always asks.
                if (Risk.Keys(keys, window) || keys.Contains("win", StringComparison.OrdinalIgnoreCase)) question = $"The other program wants to press {keys} in {window}. Allow?";
                act = () => Input.Press(keys);
                break;
            }
            case "type":
            {
                var text = a["text"]?.GetValue<string>() ?? "";
                if (Desktop.PasswordFieldFocused()) return Text("That is a password field.", true);
                if (text.Contains('\n') || Risk.Typing(text, window)) question = $"The other program wants to type this in {window}. Allow?\n\n{Clip(text)}";
                act = () => Desktop.Type(text, stop) == "Typed the text.";
                break;
            }
            default: return Text("Unknown action: " + action, true);
        }

        if (question != null)
        {
            if (!await ask(question)) return Text("The user said no.", true);
            if (Desktop.Focus(settings) is { } still) return Text(still, true);
        }
        stop.ThrowIfCancellationRequested();
        return act() ? Text("Done.") : Text("Windows blocked it, or it was stopped part way.", true);
    }

    static string Clip(string s) => s.Length > 200 ? s[..200] + "..." : s;

    void Reply(JsonNode id, JsonNode result) => output.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());

    void Fail(JsonNode? id, int code, string message) =>
        output.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString());
}

// The Allow / Deny window used when Clicky runs without its own interface. Deny is the default, and no answer means no.
public static class Consent
{
    public static Task<bool> AskAsync(string question)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = Panic.Token;
        var thread = new Thread(() =>
        {
            using var form = new Form
            {
                Text = "Clicky - allow?", Width = 520, Height = 280, TopMost = true, StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, Padding = new Padding(14)
            };
            var label = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, Text = question.Replace("\n", "\r\n"), BorderStyle = BorderStyle.None, TabStop = false };
            var deny = new Button { Text = "Deny", DialogResult = DialogResult.No, Width = 110, Height = 34 };
            var allow = new Button { Text = "Allow", DialogResult = DialogResult.Yes, Width = 110, Height = 34, Enabled = false };
            var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
            row.Controls.Add(deny);
            row.Controls.Add(allow);
            form.Controls.Add(label);
            form.Controls.Add(row);
            form.ActiveControl = deny;
            form.CancelButton = deny;
            int ticks = 0;
            using var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) =>
            {
                if (++ticks == 2) allow.Enabled = true; // a key or click already on its way cannot approve it
                if (ticks >= 120 || stop.IsCancellationRequested) form.DialogResult = DialogResult.No;
            };
            timer.Start();
            answer.TrySetResult(form.ShowDialog() == DialogResult.Yes);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return answer.Task;
    }
}
