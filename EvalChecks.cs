using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace ClickyLocal;

// Developer checks for the parts that need no model: "ClickyLocal.exe --selftest-job eval:redact" (or eval:instant).
// The cases live in eval/*.json. Run it from the project folder; the result goes to selftest.txt.
public static partial class EvalChecks
{
    public static string Run(string which)
    {
        if (which == "safety") return Safety();
        if (which == "desktop") return DesktopCheck();
        if (which == "mcp") return Mcp();
        if (which == "tools") return ToolFormat();
        if (which == "agent") return ToolChoice();
        if (which == "screen") return Screen();
        if (which == "voice") return Voice();
        if (which == "router") return Task.Run(Router).GetAwaiter().GetResult();
        if (which == "pages") return Pages();
        if (which == "platform") return Platform();
        if (which == "discord") return Task.Run(Discord).GetAwaiter().GetResult();
        var file = Path.Combine(Environment.CurrentDirectory, "eval", which == "redact" ? "redaction_cases.json" : "instant_cases.json");
        var cases = (JsonArray)JsonNode.Parse(File.ReadAllText(file))!;
        var report = new StringBuilder();
        int failed = 0;
        // A fixed app list, so the result doesn't depend on what is installed.
        static string? Apps(string name) => new[] { "Notepad", "Spotify", "Google Chrome", "Calculator" }
            .FirstOrDefault(a => a.Equals(name == "chrome" ? "Google Chrome" : name, StringComparison.OrdinalIgnoreCase));

        foreach (var c in cases)
        {
            var input = c!["in"]!.GetValue<string>();
            if (which == "redact")
            {
                var output = Redactor.Clean(input);
                var label = c["label"]?.GetValue<string>();
                bool ok = label == null ? output == input : output.Contains("[REDACTED_" + label + "]");
                if (c["gone"]?.GetValue<string>() is { } gone) ok &= !output.Contains(gone);
                if (!ok) { failed++; report.AppendLine($"FAIL: {input} -> {output}"); }
            }
            else
            {
                var command = Instant.Match(input, Apps);
                var got = command == null ? "none" : command.Action + (command.Number > 0 ? " " + command.Number : "") + (command.Name.Length > 0 ? " " + command.Name : "");
                var want = c["out"]!.GetValue<string>();
                if (got != want) { failed++; report.AppendLine($"FAIL: {input} -> {got}, expected {want}"); }
            }
        }
        report.AppendLine($"{which}: {cases.Count - failed} of {cases.Count} passed");
        return report.ToString();
    }

    // Draws secrets into a picture and checks that screen redaction blacks them out and leaves the rest.
    static string Screen()
    {
        using var picture = new Bitmap(900, 260);
        using (var g = Graphics.FromImage(picture))
        {
            g.Clear(Color.White);
            using var font = new Font("Segoe UI", 24);
            g.DrawString("Meeting notes for Monday", font, Brushes.Black, 20, 20);
            g.DrawString("Card number: 5555 5555 5555 4444", font, Brushes.Black, 20, 90);
            g.DrawString("password: hunter2secret", font, Brushes.Black, 20, 160);
        }
        var seen = ScreenRedactor.ReadLines(picture);
        bool read = ScreenRedactor.Cover(picture, new Settings { DebugLog = false });
        int Black(int top) => Enumerable.Range(20, 500).Count(x => picture.GetPixel(x, top + 22).ToArgb() == Color.Black.ToArgb());
        return $"text read: {seen}\nscreen read: {read}\nblack pixels on plain line: {Black(20)}\nblack pixels on card line: {Black(90)}\nblack pixels on password line: {Black(160)}";
    }

    // Speaks a sentence, packs it as a Telegram voice note, unpacks it and transcribes it.
    static string Voice()
    {
        return Task.Run(async () =>
        {
            var tts = PiperTts.TryCreate();
            if (tts == null) return "no Piper voice";
            WhisperServer.Start("en");
            try
            {
                var (pcm, rate) = await tts.RenderAsync("What is the capital of France?");
                var ogg = TelegramBot.Encode(pcm, rate);
                var back = TelegramBot.Decode(ogg);
                var text = await WhisperServer.TranscribeAsync(back);
                return $"ogg bytes: {ogg.Length}\nseconds: {back.Length / 32000.0:0.0}\nheard: {text}";
            }
            finally { WhisperServer.Stop(); }
        }).GetAwaiter().GetResult();
    }

    // Two fake providers on this PC: the first is rate limited, so the second must answer.
    static async Task<string> Router()
    {
        static (HttpListener, string, Func<int>) Fake(int port, int status)
        {
            int hits = 0;
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{port}/");
            l.Start();
            _ = Task.Run(async () =>
            {
                while (l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await l.GetContextAsync(); } catch (Exception) { return; }
                    hits++;
                    c.Response.StatusCode = status;
                    var bytes = Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
            return (l, $"http://127.0.0.1:{port}/v1", () => hits);
        }
        var (bad, badUrl, badHits) = Fake(48911, 429);
        var (good, goodUrl, goodHits) = Fake(48912, 200);
        try
        {
            var s = new Settings { RouterEnabled = true, DebugLog = false };
            s.Router = new() { new RouterProvider { Name = "limited", BaseUrl = badUrl, Model = "m", Key = "k" }, new RouterProvider { Name = "working", BaseUrl = goodUrl, Model = "m", Key = "k" } };
            var body = new JsonObject { ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = "hi" } } };
            var names = "";
            for (int i = 0; i < 2; i++)
            {
                var (resp, _) = await ModelGateway.SendAsync(s, body, false);
                resp.Dispose();
                names += ModelGateway.LastProvider + " ";
            }
            return $"answered by: {names.Trim()}\nrate-limited provider called {badHits()} time(s), working one {goodHits()} time(s)";
        }
        finally { bad.Stop(); good.Stop(); }
    }

    // Builds the two new settings pages, to catch layout code that throws.
    static string Pages()
    {
        var s = new Settings();
        var pages = new SettingsPages(s, null!, null!, _ => { }, _ => { }, () => { });
        return "features page: " + (pages.Build(10) != null) + "\nconnections page: " + (pages.Build(11) != null);
    }

    // Read-only checks of the Windows parts.
    static string Platform()
    {
        var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:48913/");
        listener.Start();
        listener.Stop();
        var temp = Maintenance.TempSize();
        return $"loopback sign-in listener: ok\nchrome: {PcAgent.FindInstalled("chrome")}\nnotepad: {PcAgent.FindInstalled("notepad")}\n" +
               $"brightness: {SystemActions.Brightness()}\nold temp files: {temp.files} ({temp.bytes / 1048576} MB)\n{Maintenance.StartupList()}";
    }
}
