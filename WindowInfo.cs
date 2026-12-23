using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ClickyLocal;

// Hard facts about the desktop (active window, open windows) so Clicky does not guess from a screenshot.
public static class WindowInfo
{
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

    static string Title(IntPtr h)
    {
        int n = GetWindowTextLength(h);
        if (n <= 0) return "";
        var sb = new StringBuilder(n + 1);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string Proc(IntPtr h)
    {
        try { GetWindowThreadProcessId(h, out uint pid); using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch { return "?"; }
    }

    static readonly Dictionary<string, string> Friendly = new(StringComparer.OrdinalIgnoreCase)
    {
        ["msedge"] = "Microsoft Edge", ["chrome"] = "Chrome", ["explorer"] = "File Explorer", ["code"] = "VS Code", ["firefox"] = "Firefox",
        ["spotify"] = "Spotify", ["discord"] = "Discord", ["claude"] = "Claude", ["fdm"] = "Free Download Manager", ["blender"] = "Blender"
    };

    // The "one app only" setting; titles of other apps and of password managers are left out.
    static string Scope() => UiLocator.Scope();

    // Plain list of the apps that have a window, for a direct spoken answer.
    public static string SpokenOpenApps()
    {
        try
        {
            var fg = GetForegroundWindow();
            var names = new List<string>(); string active = "";
            EnumWindows((h, _) =>
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    DwmGetWindowAttribute(h, 13, out int cloaked, 4);
                    if (cloaked != 0 || (GetWindowLong(h, -20) & 0x80) != 0) return true;
                    var t = Title(h);
                    if (t.Length == 0 || t == "Program Manager") return true;
                    var p = Proc(h);
                    if (p.Equals("ClickyLocal", StringComparison.OrdinalIgnoreCase) || p.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!ScreenPrivacy.MayRead(h, Scope())) return true;
                    var name = Friendly.TryGetValue(p, out var f) ? f : (t.Length <= 30 ? t : p);
                    if (IsIconic(h)) name += " (minimized)";
                    if (h == fg) active = name;
                    if (!names.Contains(name)) names.Add(name);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            if (names.Count == 0) return "I can't see any open windows right now.";
            var list = names.Count == 1 ? names[0] : string.Join(", ", names.GetRange(0, names.Count - 1)) + " and " + names[^1];
            return "You have " + list + " open." + (active.Length > 0 ? " You're in " + active + " right now." : "");
        }
        catch { return ""; }
    }

    public static string PromptPart()
    {
        try
        {
            var fg = GetForegroundWindow();
            string fgTitle = Title(fg), fgProc = Proc(fg);
            if (fgProc.Equals("ClickyLocal", StringComparison.OrdinalIgnoreCase) || !ScreenPrivacy.MayRead(fg, Scope())) fgTitle = "";
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            EnumWindows((h, _) =>
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    DwmGetWindowAttribute(h, 13, out int cloaked, 4);
                    if (cloaked != 0) return true;
                    if ((GetWindowLong(h, -20) & 0x80) != 0) return true; // tool windows
                    var t = Title(h);
                    if (t.Length == 0 || t == "Program Manager") return true;
                    var p = Proc(h);
                    if (p.Equals("ClickyLocal", StringComparison.OrdinalIgnoreCase) || p.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)) return true;
                    if (!ScreenPrivacy.MayRead(h, Scope())) return true;
                    var item = (t.Length > 60 ? t[..60] : t) + " [" + p + "]" + (IsIconic(h) ? " (minimized)" : "");
                    if (seen.Add(item) && list.Count < 14) list.Add(item);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            var sb = new StringBuilder(" Facts about the PC right now (trust these over guesses from the screenshot): ");
            sb.Append(fgTitle.Length > 0 ? "the active window is \"" + fgTitle + "\" [" + fgProc + "]. " : "");
            if (list.Count > 0) sb.Append("Open windows: " + string.Join("; ", list) + ". ");
            return sb.ToString();
        }
        catch { return ""; }
    }
}
