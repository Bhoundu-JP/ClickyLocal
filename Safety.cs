using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ClickyLocal;

// The stop key, the "ask first" rules, password-window blackout and the one-app screen limit.
// These ideas are adapted from Freefall (MIT, third-party/freefall-LICENSE.txt):
// clients/core/src/safety.rs and privacy.rs, clients/windows/src/winlist.rs, src/freefall/safety/gate.py.

// Esc twice. Every agent run holds the token that was current when it started, so one press stops all of them.
public static class Panic
{
    static CancellationTokenSource current = new();
    public static CancellationToken Token => current.Token;
    public static event Action? Stopped;

    public static void Trigger()
    {
        var old = Interlocked.Exchange(ref current, new CancellationTokenSource());
        old.Cancel();
        Input.ReleaseAll();
        Stopped?.Invoke();
    }
}

// What cannot be undone: sending, deleting, paying, closing. Includes Hindi typed in Latin letters and in Devanagari.
public static class Risk
{
    static readonly Regex Words = new(
        @"\b(send|delete|remove|erase|discard|pay|buy|purchase|order|check ?out|submit|post|publish|transfer|uninstall|format|empty|reset|sign ?out|log ?out|quit|close|confirm" +
        @"|bhej(?:o|do| do)?|mita(?:o| do)?|hata(?:o| do)|kharid(?:o| lo))\b|भेज|हटा|मिटा|खरीद",
        RegexOptions.IgnoreCase);

    static readonly Regex Chat = new(@"whatsapp|telegram|discord|slack|teams|messenger|outlook|gmail|signal|instagram|messages", RegexOptions.IgnoreCase);

    public static bool Name(string controlName) => Words.IsMatch(controlName ?? "");

    // Enter sends the message in a chat or mail window, so it counts as sending there.
    public static bool Keys(string keys, string windowTitle)
    {
        var parts = (keys ?? "").ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var chord = string.Join("+", parts.Select(p => p switch { "control" => "ctrl", "del" => "delete", "return" => "enter", _ => p }));
        if (chord is "alt+f4" or "ctrl+w" or "ctrl+f4" or "ctrl+q" or "delete" or "shift+delete" or "ctrl+shift+delete") return true;
        return chord is "enter" or "ctrl+enter" && Chat.IsMatch(windowTitle ?? "");
    }

    public static bool Typing(string text, string windowTitle) => (text ?? "").Contains('\n') && Chat.IsMatch(windowTitle ?? "");
}

// Which parts of the desktop may be seen. Windows are read front to back, so only the visible part of one counts.
public static class ScreenPrivacy
{
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    static readonly string[] Vaults = { "1password", "bitwarden", "keepassxc", "keepass", "dashlane", "lastpass", "proton pass", "protonpass", "credentialuibroker" };

    public static bool IsPasswordManager(string process, string title)
    {
        var p = (process ?? "").ToLowerInvariant();
        return Vaults.Contains(p) || (p == "explorer" && title == "Credential Manager");
    }

    public static bool InScope(string process, string privateApp)
    {
        var want = (privateApp ?? "").Trim();
        if (want.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) want = want[..^4];
        return want.Length == 0 || want.Equals(process, StringComparison.OrdinalIgnoreCase);
    }

    static (string process, string title) Describe(IntPtr h)
    {
        var title = new StringBuilder(256);
        GetWindowText(h, title, title.Capacity);
        GetWindowThreadProcessId(h, out var pid);
        try { using var p = Process.GetProcessById((int)pid); return (p.ProcessName, title.ToString()); }
        catch (ArgumentException) { return ("", title.ToString()); }
        catch (InvalidOperationException) { return ("", title.ToString()); }
    }

    public static (string process, string title) Foreground() => Describe(GetForegroundWindow());

    public static bool MayRead(IntPtr h, string privateApp)
    {
        var (process, title) = Describe(h);
        return !IsPasswordManager(process, title) && InScope(process, privateApp);
    }

    // The visible part of every window that matches, in screen pixels.
    static Region Visible(Func<string, string, bool> match)
    {
        var found = new Region(Rectangle.Empty);
        using var above = new Region(Rectangle.Empty);
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            if (DwmGetWindowAttribute(h, 14 /* cloaked */, out int cloaked, 4) == 0 && cloaked != 0) return true;
            // Click-through layers, such as Clicky's own pointer overlay, hide nothing.
            int ex = GetWindowLong(h, -20);
            if ((ex & 0x80000) != 0 && (ex & 0x20) != 0) return true;
            if (DwmGetWindowAttribute(h, 9 /* frame bounds */, out RECT r, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(h, out r)) return true;
            var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            var (process, title) = Describe(h);
            if (match(process, title))
            {
                using var part = new Region(rect);
                part.Exclude(above);
                found.Union(part);
            }
            above.Union(rect);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Everything that must be painted black on a screen: password managers, and anything outside the private app.
    public static Region Hidden(Rectangle screen, bool hidePasswords, string privateApp)
    {
        var hidden = new Region(Rectangle.Empty);
        if ((privateApp ?? "").Trim().Length > 0)
        {
            using var shown = Visible((p, _) => InScope(p, privateApp!));
            hidden.Union(screen);
            hidden.Exclude(shown);
        }
        if (hidePasswords)
        {
            using var vaults = Visible(IsPasswordManager);
            hidden.Union(vaults);
        }
        return hidden;
    }
}
