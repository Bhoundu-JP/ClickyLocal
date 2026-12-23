using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ClickyLocal;

// Checks for the stop key, the "ask first" rules, the hidden windows and real input.
public static partial class EvalChecks
{
    // Pure rules: nothing on the PC is touched, so this also runs on the build server.
    static string Safety()
    {
        var report = new StringBuilder();
        int run = 0, failed = 0;
        void Check(string what, bool ok) { run++; if (!ok) { failed++; report.AppendLine("FAIL: " + what); } }

        foreach (var name in new[] { "Send", "Delete file", "Pay now", "Check out", "Sign out", "Close", "Message bhejo", "File hatao", "भेजें", "Buy Now" }) Check($"asks for {name}", Risk.Name(name));
        foreach (var name in new[] { "Search", "Back", "Sender", "Playlist", "Next", "Settings", "Closed captions", "Ordering guide", "" }) Check($"does not ask for {name}", !Risk.Name(name));
        foreach (var keys in new[] { "alt+f4", "Ctrl+W", "control+w", "delete", "shift+del" }) Check($"asks for {keys}", Risk.Keys(keys, "Notepad"));
        Check("enter in chat asks", Risk.Keys("enter", "Sam - WhatsApp [WhatsApp]"));
        Check("enter in Notepad does not ask", !Risk.Keys("enter", "Untitled - Notepad [notepad]"));
        Check("ctrl+c does not ask", !Risk.Keys("ctrl+c", "Sam - WhatsApp"));
        Check("a new line in chat asks", Risk.Typing("hi\n", "general - Discord"));

        Check("KeePassXC is hidden", ScreenPrivacy.IsPasswordManager("KeePassXC", "x"));
        Check("Windows password prompt is hidden", ScreenPrivacy.IsPasswordManager("CredentialUIBroker", ""));
        Check("Credential Manager is hidden", ScreenPrivacy.IsPasswordManager("explorer", "Credential Manager"));
        Check("a normal folder is not hidden", !ScreenPrivacy.IsPasswordManager("explorer", "Downloads"));
        Check("no limit means every app", ScreenPrivacy.InScope("chrome", ""));
        Check("limit accepts .exe", ScreenPrivacy.InScope("notepad", "Notepad.exe"));
        Check("limit refuses others", !ScreenPrivacy.InScope("notepad++", "notepad"));

        Check("ctrl+shift+t", Input.ParseChord("ctrl+shift+t") is { Length: 3 });
        Check("f12", Input.ParseChord("f12") is [0x7B]);
        Check("not a key", Input.ParseChord("the start button") == null && Input.ParseChord("") == null && Input.ParseChord("f99") == null);

        var before = Panic.Token;
        Panic.Trigger();
        Check("the stop key cancels what was running", before.IsCancellationRequested);
        Check("the next request starts clean", !Panic.Token.IsCancellationRequested);

        report.AppendLine($"safety: {run - failed} of {run} passed");
        return report.ToString();
    }

    // Talks to the MCP server in memory. The answers to its questions are given here, and it never gets to act.
    static string Mcp()
    {
        var report = new StringBuilder();
        int run = 0, failed = 0;
        string Ask(string request, bool answer, Settings s, out int asked)
        {
            int count = 0;
            using var output = new StringWriter();
            var server = new ClickyMcpServer(s, new StringReader(request), output, _ => { count++; return System.Threading.Tasks.Task.FromResult(answer); });
            System.Threading.Tasks.Task.Run(server.RunAsync).GetAwaiter().GetResult();
            asked = count;
            return output.ToString();
        }
        string Call(string tool, string args = "{}") => $$$"""{"jsonrpc":"2.0","id":"a1","method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{args}}}}}""";
        void Check(string what, bool ok, string got) { run++; if (!ok) { failed++; report.AppendLine($"FAIL: {what} -> {got}"); } }
        Settings Fresh() => new() { DebugLog = false, AskBeforeRisky = false };

        var got = Ask("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""", false, Fresh(), out var asked);
        Check("initialize", got.Contains("clickylocal") && got.Contains("\"id\":1"), got);
        got = Ask("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", false, Fresh(), out asked);
        Check("a notification gets no answer", got == "", got);
        got = Ask("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", false, Fresh(), out asked);
        Check("tools", got.Contains("desktop_act") && !got.Contains("clicky_run_cli"), got);
        foreach (var tool in new[] { "desktop_observe", "desktop_act", "clicky_ask" })
        {
            got = Ask(Call(tool), false, Fresh(), out asked);
            Check($"{tool} asks first, and no means no", asked == 1 && got.Contains("The user said no") && !got.Contains("image/jpeg"), got);
        }
        got = Ask(Call("desktop_act", """{"action":"key","keys":"ctrl+s"}"""), true, new Settings { DebugLog = false, PcControl = false }, out asked);
        Check("respects the PC control switch", got.Contains("switched off"), got);
        got = Ask(Call("desktop_act", """{"action":"key","keys":"ctrl+s"}"""), true, new Settings { DebugLog = false, DryRun = true }, out asked);
        Check("respects dry run", got.Contains("Dry run"), got);
        got = Ask(Call("format_disk"), true, Fresh(), out asked);
        Check("unknown tool", got.Contains("Unknown tool") && asked == 0, got);
        got = Ask("not json", false, Fresh(), out asked);
        Check("bad input is answered", got.Contains("-32700"), got);
        report.AppendLine($"mcp: {run - failed} of {run} passed");
        return report.ToString();
    }

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    // Real clicks and keys, only on a small window of its own. If that window can't come to the front, nothing is sent.
    static string DesktopCheck()
    {
        var report = new StringBuilder();
        int run = 0, failed = 0;
        void Check(string what, bool ok) { run++; if (!ok) { failed++; report.AppendLine("FAIL: " + what); } }
        void Pump(int ms) { var w = Stopwatch.StartNew(); while (w.ElapsedMilliseconds < ms) { Application.DoEvents(); Thread.Sleep(5); } }
        // Input is sent from another thread, as in the app, while this one answers the window's messages.
        T Off<T>(Func<T> work) { var t = System.Threading.Tasks.Task.Run(work); while (!t.IsCompleted) Pump(10); return t.Result; }

        using var form = new Form { Text = "Clicky check", Width = 420, Height = 320, TopMost = true, StartPosition = FormStartPosition.CenterScreen, BackColor = Color.Lime };
        var button = new Button { Text = "Press here", Left = 20, Top = 20, Width = 120, Height = 40 };
        var box = new TextBox { Left = 20, Top = 80, Width = 300 };
        var password = new TextBox { Left = 20, Top = 120, Width = 300, UseSystemPasswordChar = true };
        int clicks = 0, wheel = 0, escapes = 0;
        button.Click += (_, _) => clicks++;
        form.MouseWheel += (_, e) => wheel += e.Delta;
        form.Controls.AddRange(new Control[] { button, box, password });
        form.Show();
        form.Activate();
        Pump(500);
        if (GetForegroundWindow() != form.Handle) return "desktop: skipped, the check window could not come to the front";
        var pointer = Input.Pointer();
        using var hook = new KeyboardHook { Mode = "" };
        hook.EscTwice += () => escapes++;
        hook.Start();

        Point Middle(Control c) => c.PointToScreen(new Point(c.Width / 2, c.Height / 2));
        var at = Middle(button);
        Check("click", Off(() => Input.Click(at.X, at.Y)));
        Pump(200);
        Check("the button was pressed once", clicks == 1);

        box.Focus(); Pump(100);
        var typed = Off(() => Desktop.Type("Hello + (50%) ñ नमस्ते", Panic.Token));
        Pump(200);
        Check($"typing arrives intact ({typed} {box.Text})", box.Text == "Hello + (50%) ñ नमस्ते");
        Off(() => Input.Press("ctrl+a")); Off(() => Input.Press("backspace")); Pump(200);
        Check("shortcuts work", box.Text == "");

        password.Focus(); Pump(200);
        Check("a password field is refused", Off(() => Desktop.Type("secret", Panic.Token)).Contains("password") && password.Text == "");

        box.Focus(); Pump(100);
        var stop = Panic.Token;
        var slow = System.Threading.Tasks.Task.Run(() => Input.Type(new string('x', 400), stop));
        Pump(300);
        Panic.Trigger();
        while (!slow.IsCompleted) Pump(10);
        Check($"the stop key ends typing ({slow.Result})", slow.Result.StartsWith("Stopped after") && box.Text.Length < 400);

        Off(() => Input.Press("esc")); Off(() => Input.Press("esc")); Pump(200);
        Check("Clicky's own Esc presses don't count as the stop key", escapes == 0);

        for (int i = 0; i < 2; i++) { keybd_event(0x1B, 1, 0, UIntPtr.Zero); keybd_event(0x1B, 1, 2, UIntPtr.Zero); Pump(150); }
        Check("Esc twice from the user counts once", escapes == 1);

        var question = Consent.AskAsync("This is a check. It closes by itself.");
        Pump(900);
        Check("the Allow window waits", !question.IsCompleted);
        Panic.Trigger();
        while (!question.IsCompleted) Pump(10);
        Check("the stop key answers no", !question.Result);
        form.Activate(); Pump(200);

        form.ActiveControl = null;
        var blank = form.PointToScreen(new Point(300, 220));
        Off(() => Input.Scroll(blank.X, blank.Y, 2)); Pump(200);
        Check("scroll down", wheel < 0);

        // One-app mode: this window is in the picture and everything around it is black.
        var shot = ScreenGrab.CaptureAll(false, new Settings { PrivateApp = Process.GetCurrentProcess().ProcessName, RedactSecrets = false, DebugLog = false })[0];
        using (var picture = new Bitmap(new MemoryStream(shot.Jpeg)))
        {
            Color At(Point p) => picture.GetPixel((p.X - shot.Bounds.X) * shot.ImgW / shot.Bounds.Width, (p.Y - shot.Bounds.Y) * shot.ImgH / shot.Bounds.Height);
            Check("one-app mode shows the app", At(blank).G > 200);
            Check("one-app mode hides the rest", At(new Point(form.Left - 40, form.Top + 100)).GetBrightness() < 0.05);
        }
        var found = Off(() => Desktop.FindAsync("press here").GetAwaiter().GetResult());
        Check("other apps' controls are found, not our own", found == null || found.Name != "Press here");

        Cursor.Position = pointer;
        report.AppendLine($"desktop: {run - failed} of {run} passed");
        return report.ToString();
    }
}
