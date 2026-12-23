using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace ClickyLocal;

// What the agent, the instant commands and the MCP server share when they act on the screen.
// The order (check the app, find the target, act, never type into a password field) is adapted from
// Freefall (MIT), clients/windows/src/uia.rs.
// These calls wait and sleep, so run them off the interface thread: that thread also watches for the stop key.
public static class Desktop
{
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    // Set by the app: draws "circle", "highlight" or "arrow" over an area of the screen.
    public static Action<string, Rect>? Draw { get; set; }

    public sealed record Target(string Name, int X, int Y, Rect Area);

    // Brings the user's window back and waits for Ctrl, Alt, Shift and Win to be let go.
    // Returns why input must not be sent, or null when it may.
    public static string? Focus(Settings s)
    {
        for (int i = 0; i < 40 && new[] { 0x11, 0x12, 0x10, 0x5B }.Any(k => (GetAsyncKeyState(k) & 0x8000) != 0); i++) Thread.Sleep(50);
        ForegroundTracker.RestoreExternal();
        Thread.Sleep(150);
        var (process, title) = ScreenPrivacy.Foreground();
        if (ScreenPrivacy.IsPasswordManager(process, title)) return "A password manager is in front, so I won't touch it.";
        if (!ScreenPrivacy.InScope(process, s.PrivateApp)) return $"I'm limited to {s.PrivateApp}, and {process} is in front.";
        return null;
    }

    public static string WindowTitle()
    {
        var (process, title) = ScreenPrivacy.Foreground();
        return title + " [" + process + "]";
    }

    // The title of the window that input would go to, even while Clicky's own panel has the focus.
    public static string WindowTitleBehind()
    {
        ForegroundTracker.RestoreExternal();
        Thread.Sleep(100);
        return WindowTitle();
    }

    public static bool PasswordFieldFocused()
    {
        try { return AutomationElement.FocusedElement?.Current.IsPassword == true; }
        catch (ElementNotAvailableException) { return false; }
        catch (COMException) { return false; }
    }

    public static string NameAt(int x, int y)
    {
        try { return AutomationElement.FromPoint(new Point(x, y))?.Current.Name ?? ""; }
        catch (ElementNotAvailableException) { return ""; }
        catch (COMException) { return ""; }
        catch (ArgumentException) { return ""; }
    }

    public static async Task<Target?> FindAsync(string name)
    {
        var items = await Task.Run(() => UiLocator.Collect());
        var hit = UiLocator.Lexical(name, items);
        if (hit == null) return null;
        var area = items.First(i => i.Name == hit.Name && UiLocator.ToHit(i) == hit).R;
        return new Target(hit.Name, (int)hit.X, (int)hit.Y, area);
    }

    // Presses the control through Windows accessibility, which leaves the pointer where it is.
    // Falls back to a real mouse click when the control can't be pressed that way.
    public static bool Click(Target t, string button, int count)
    {
        if (button == "left" && count == 1)
        {
            try
            {
                var element = AutomationElement.FromPoint(new Point(t.X, t.Y));
                if (element != null && element.Current.Name == t.Name && element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
                {
                    // Some apps only return once the dialog they opened is closed, so don't wait long.
                    var press = Task.Run(((InvokePattern)pattern).Invoke);
                    try { press.Wait(2000); return true; }
                    catch (AggregateException) { } // the control refused; use the mouse
                }
            }
            catch (ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            catch (COMException) { }
        }
        return Input.Click(t.X, t.Y, button, count);
    }

    public static string Type(string text, CancellationToken stop) =>
        PasswordFieldFocused() ? "That is a password field. Type it yourself." : Input.Type(text, stop);

    public static string Scroll(string direction, int notches)
    {
        var p = Input.Pointer();
        bool sideways = direction is "left" or "right";
        int signed = direction is "up" or "left" ? -notches : notches;
        return Input.Scroll(p.X, p.Y, signed, sideways) ? $"Scrolled {direction}." : "Windows blocked the scroll.";
    }
}
