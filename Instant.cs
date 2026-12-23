using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NAudio.CoreAudioApi;

namespace ClickyLocal;

// Simple one-step commands skip the model. The approach, the filler stripping and the rule that patterns must match
// the whole sentence are adapted from Open Ultron, src/ultron/server/ultron_brain.py (_INSTANT) and
// server/assistant_tools.py (media keys), Apache 2.0. Anything unclear falls through to the model.
public static class Instant
{
    public sealed record Command(string Action, int Number = 0, string Name = "");

    const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    static readonly Regex Lead = new(@"^(?:\s*(?:(?:hey|ok|okay)\s+clicky|clicky|hey|please|can you|could you|would you|will you)\b[\s,]*)+", O);
    static readonly Regex Tail = new(@"(?:[\s,]+(?:please|for me|now|thanks|thank you))*[\s.!?]*$", O);

    static readonly Regex Tasky = new(@"^(?:a|an|the|my|some|this|that|new)\b|\b(?:to|into|in|for|about|saying|and then)\b", O);

    // The last scroll, so "again" and "a little more" know what to repeat for a short while.
    static (string action, int notches, DateTime at) lastScroll;

    public static bool Usable(Command c) => c.Action is not ("again" or "little_more") || (DateTime.UtcNow - lastScroll.at).TotalSeconds < 15;

    // The question to ask before a command that may send, delete or close something, or null.
    public static string? RiskQuestion(Command c)
    {
        if (c.Action == "keys" && Risk.Keys(c.Name, Desktop.WindowTitleBehind())) return $"Press {c.Name}?";
        if (c.Action is "click" or "double_click")
        {
            var p = Input.Pointer();
            var name = Desktop.NameAt(p.X, p.Y);
            if (Risk.Name(name) && name.Length < 60) return $"Click \"{name}\"?";
        }
        return null;
    }

    static Regex R(string p) => new("^(?:" + p + ")$", O);

    static readonly (Regex rx, string action)[] Patterns =
    {
        (R(@"what(?:'s| is)? (?:the )?time(?: is it)?(?: right now)?|what time is it|tell me the time|time"), "time"),
        (R(@"what(?:'s| is) (?:the |today'?s )date(?: today)?|what day is (?:it|today)|what(?:'s| is) the day today|today'?s date"), "date"),
        (R(@"(?:turn (?:the )?volume up|turn up (?:the )?volume|volume up|increase (?:the )?volume|louder)"), "volume_up"),
        (R(@"(?:turn (?:the )?volume down|turn down (?:the )?volume|volume down|decrease (?:the )?volume|lower (?:the )?volume|quieter)"), "volume_down"),
        (R(@"(?:set |change |put )?(?:the )?volume (?:to |at )?(\d{1,3})(?: ?%| percent)?"), "volume_set"),
        (R(@"mute(?: (?:the )?(?:sound|audio|volume|pc))?"), "mute"),
        (R(@"unmute(?: (?:the )?(?:sound|audio|volume|pc))?"), "unmute"),
        (R(@"(?:pause|play|resume)(?: (?:the )?(?:music|song|video|media|playback))?"), "play_pause"),
        (R(@"(?:next|skip)(?: (?:the |this )?(?:song|track|video))?|play (?:the )?next (?:song|track)"), "next"),
        (R(@"(?:previous|last) (?:song|track|video)|play (?:the )?previous (?:song|track)"), "previous"),
        (R(@"(?:set |change )?(?:the )?(?:screen )?brightness (?:to |at )?(\d{1,3})(?: ?%| percent)?"), "brightness_set"),
        (R(@"brightness up|increase (?:the )?brightness|brighter"), "brightness_up"),
        (R(@"brightness down|decrease (?:the )?brightness|dimmer|dim the screen"), "brightness_down"),
        (R(@"lock (?:my |the )?(?:pc|computer|laptop|screen|system)"), "lock"),
        (R(@"scroll (up|down|left|right)(?: (\d{1,2})(?: (?:times|notches|steps|lines))?| (a little(?: bit)?|a lot|more))?"), "scroll"),
        (R(@"page (up|down)"), "page"),
        (R(@"(?:(?:go|switch) to )?(?:the )?next tab"), "tab_next"),
        (R(@"(?:(?:go|switch) to )?(?:the )?(?:previous|prev) tab"), "tab_previous"),
        (R(@"zoom (in|out)"), "zoom"),
        (R(@"(?:(double|right)[ -])?click(?: (?:here|there|it|that))?"), "click"),
        (R(@"(?:again|once more|one more time|keep going|keep scrolling|scroll more)"), "again"),
        (R(@"(?:a )?(?:little|tiny|bit) (?:bit )?more"), "little_more"),
        (R(@"press ([a-z0-9+ =.,/-]{1,25})"), "keys"),
        (R(@"type (.{1,50})"), "type"),
        (R(@"(circle|highlight|point at|point to) (?:the |my )?(.{2,40}?)(?: button| icon)?"), "mark"),
        (R(@"(?:open|launch|start)(?: up)? (?:the )?([a-z0-9][a-z0-9 .+#-]{1,40}?)(?: app)?"), "open"),
    };

    // Pure text matching, so it can be tested without touching the PC. findApp returns the installed app's name, or null.
    public static Command? Match(string text, Func<string, string?> findApp)
    {
        var t = Tail.Replace(Lead.Replace(Vocab.Apply(text ?? "").Trim(), ""), "").Trim();
        if (t.Length == 0 || t.Length > 60) return null;
        foreach (var (rx, action) in Patterns)
        {
            var m = rx.Match(t);
            if (!m.Success) continue;
            switch (action)
            {
                case "scroll":
                {
                    int notches = m.Groups[2].Success ? int.Parse(m.Groups[2].Value)
                        : m.Groups[3].Value.ToLowerInvariant() is var how && how.StartsWith("a little") ? 1 : how == "a lot" ? 10 : 3;
                    return notches is 0 or > 30 ? null : new Command("scroll_" + m.Groups[1].Value.ToLowerInvariant(), notches);
                }
                case "page": return new Command("keys", 0, "page" + m.Groups[1].Value.ToLowerInvariant());
                case "tab_next": return new Command("keys", 0, "ctrl+tab");
                case "tab_previous": return new Command("keys", 0, "ctrl+shift+tab");
                case "zoom": return new Command("keys", 0, m.Groups[1].Value.Equals("in", StringComparison.OrdinalIgnoreCase) ? "ctrl+plus" : "ctrl+minus");
                case "click": return new Command(m.Groups[1].Success ? m.Groups[1].Value.ToLowerInvariant() + "_click" : "click");
                case "keys":
                {
                    var chord = Regex.Replace(m.Groups[1].Value.ToLowerInvariant().Trim(), @"^(?:the )?|(?: key)$", "");
                    chord = Regex.Replace(chord, @"\b(control|ctrl|alt|shift|windows|win) ", "$1+").Replace("control", "ctrl");
                    return Input.ParseChord(chord) == null ? null : new Command("keys", 0, chord);
                }
                case "type":
                {
                    var words = m.Groups[1].Value.Trim();
                    // "type a message to Sam saying..." is a task for the model, not words to type.
                    return Tasky.IsMatch(words) ? null : new Command("type", 0, words.Trim('"'));
                }
                case "mark":
                {
                    var verb = m.Groups[1].Value.ToLowerInvariant();
                    return new Command(verb.StartsWith("point") ? "point" : verb, 0, m.Groups[2].Value.Trim());
                }
            }
            if (action == "open")
            {
                var app = findApp(m.Groups[1].Value.Trim());
                return app == null ? null : new Command("open", 0, app);
            }
            int n = m.Groups.Count > 1 && int.TryParse(m.Groups[1].Value, out var v) ? v : 0;
            return n > 100 ? null : new Command(action, n);
        }
        return null;
    }

    public static string Run(Command c, Settings s)
    {
        if (c.Action is "keys" or "type" or "click" or "double_click" or "right_click" or "again" or "little_more" || c.Action.StartsWith("scroll_"))
        {
            if (Desktop.Focus(s) is { } no) return no;
            var p = Input.Pointer();
            switch (c.Action)
            {
                case "keys": return Input.Press(c.Name) ? $"Pressed {c.Name}." : "Windows blocked the key press.";
                case "type": return Desktop.Type(c.Name, Panic.Token);
                case "click": return Input.Click(p.X, p.Y) ? "Clicked." : "Windows blocked the click.";
                case "double_click": return Input.Click(p.X, p.Y, "left", 2) ? "Double clicked." : "Windows blocked the click.";
                case "right_click": return Input.Click(p.X, p.Y, "right") ? "Right clicked." : "Windows blocked the click.";
                case "again": return Desktop.Scroll(lastScroll.action, lastScroll.notches);
                case "little_more": return Desktop.Scroll(lastScroll.action, Math.Max(1, lastScroll.notches / 2));
                default:
                    lastScroll = (c.Action[7..], c.Number, DateTime.UtcNow);
                    return Desktop.Scroll(lastScroll.action, c.Number);
            }
        }
        switch (c.Action)
        {
            case "time": return $"It's {DateTime.Now:h:mm tt}.";
            case "date": return $"It's {DateTime.Now:dddd, d MMMM yyyy}.";
            case "volume_up": return SystemActions.ChangeVolume(10);
            case "volume_down": return SystemActions.ChangeVolume(-10);
            case "volume_set": return SystemActions.SetVolume(c.Number);
            case "mute": return SystemActions.Mute(true);
            case "unmute": return SystemActions.Mute(false);
            case "play_pause": case "next": case "previous": SystemTools.Media(c.Action); return "Done.";
            case "brightness_set": return SystemActions.SetBrightness(c.Number);
            case "brightness_up": return SystemActions.SetBrightness(SystemActions.Brightness() + 10);
            case "brightness_down": return SystemActions.SetBrightness(SystemActions.Brightness() - 10);
            case "lock": return SystemActions.Lock();
            case "open": return PcAgent.OpenInstalled(c.Name);
            default: return "I can't do that.";
        }
    }
}

public static class SystemActions
{
    [DllImport("user32.dll")] static extern bool LockWorkStation();

    public static string Lock() => LockWorkStation() ? "Locking your PC." : "Windows didn't let me lock the PC.";

    static T Speakers<T>(Func<AudioEndpointVolume, T> use)
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return use(device.AudioEndpointVolume);
    }

    public static string SetVolume(int percent) => Speakers(v =>
    {
        v.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
        return $"Volume set to {Math.Clamp(percent, 0, 100)} percent.";
    });

    public static string ChangeVolume(int by) => SetVolume(Speakers(v => (int)Math.Round(v.MasterVolumeLevelScalar * 100)) + by);

    public static string Mute(bool muted) => Speakers(v => { v.Mute = muted; return muted ? "Muted." : "Unmuted."; });

    public static int Brightness()
    {
        try
        {
            using var search = new System.Management.ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (var o in search.Get()) return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch (System.Management.ManagementException) { }
        return 50;
    }

    // Laptop screens answer to this. Most external monitors don't, and then Clicky says so.
    public static string SetBrightness(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        try
        {
            using var search = new System.Management.ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (System.Management.ManagementObject o in search.Get())
            {
                o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)percent });
                return $"Brightness set to {percent} percent.";
            }
        }
        catch (System.Management.ManagementException) { }
        return "This screen doesn't let Windows change its brightness.";
    }
}
