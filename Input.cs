using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace ClickyLocal;

// Real mouse and keyboard input. Adapted from Freefall (MIT), clients/windows/src/win/input.rs and keys.rs:
// every event carries our own tag (so the stop key ignores it), and anything held is let go when stopped.
public static class Input
{
    public const int Tag = 0x434C4B59;

    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit)] struct Union { [FieldOffset(0)] public MOUSEINPUT mouse; [FieldOffset(0)] public KEYBDINPUT key; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public Union data; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

    const uint KeyUp = 2, Unicode = 4, Extended = 1;
    static readonly HashSet<ushort> heldKeys = new();
    static readonly HashSet<uint> heldButtons = new(); // the "up" flag of each button that is down

    static bool Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;

    static INPUT Mouse(uint flags, int data = 0) => new() { type = 0, data = new Union { mouse = new MOUSEINPUT { flags = flags, mouseData = unchecked((uint)data), extra = Tag } } };

    static INPUT Key(ushort vk, uint flags, ushort scan = 0) => new() { type = 1, data = new Union { key = new KEYBDINPUT { vk = vk, scan = scan, flags = flags, extra = Tag } } };

    public static Point Pointer() { GetCursorPos(out var p); return p; }

    static (uint down, uint up) Button(string button) => button switch { "right" => (0x8u, 0x10u), "middle" => (0x20u, 0x40u), _ => (0x2u, 0x4u) };

    public static bool Click(int x, int y, string button = "left", int count = 1)
    {
        SetCursorPos(x, y);
        Thread.Sleep(60);
        var (down, up) = Button(button);
        for (int i = 0; i < Math.Clamp(count, 1, 3); i++)
            if (!Send(Mouse(down), Mouse(up))) return false;
        return true;
    }

    // notches > 0 scrolls down. horizontal scrolls right.
    public static bool Scroll(int x, int y, int notches, bool horizontal = false)
    {
        SetCursorPos(x, y);
        int step = Math.Sign(notches) * 120;
        for (int i = 0; i < Math.Min(Math.Abs(notches), 50); i++)
        {
            if (!Send(Mouse(horizontal ? 0x1000u : 0x800u, horizontal ? step : -step))) return false;
            Thread.Sleep(15);
        }
        return true;
    }

    public static bool Drag(Point from, Point to, CancellationToken stop)
    {
        SetCursorPos(from.X, from.Y);
        Thread.Sleep(80);
        if (!Send(Mouse(0x2))) return false;
        lock (heldButtons) heldButtons.Add(0x4);
        try
        {
            for (int i = 1; i <= 20; i++)
            {
                if (stop.IsCancellationRequested) return false;
                SetCursorPos(from.X + (to.X - from.X) * i / 20, from.Y + (to.Y - from.Y) * i / 20);
                Send(Mouse(0x1)); // a real move event, or many apps don't notice the drag
                Thread.Sleep(20);
            }
            return true;
        }
        finally { ReleaseAll(); }
    }

    // Types one character at a time, and stops if another window comes to the front or the stop key is pressed.
    public static string Type(string text, CancellationToken stop)
    {
        var window = GetForegroundWindow();
        int typed = 0;
        foreach (var c in text.Replace("\r\n", "\n"))
        {
            if (stop.IsCancellationRequested) return $"Stopped after {typed} characters.";
            if (GetForegroundWindow() != window) return $"Another window came to the front, so I stopped after {typed} characters.";
            bool ok = c == '\n' ? Send(Key(0x0D, 0), Key(0x0D, KeyUp))
                : c == '\t' ? Send(Key(0x09, 0), Key(0x09, KeyUp))
                : Send(Key(0, Unicode, c), Key(0, Unicode | KeyUp, c));
            if (!ok) return "Windows blocked the typing. The app may be running as administrator.";
            typed++;
            Thread.Sleep(8);
        }
        return "Typed the text.";
    }

    static readonly Dictionary<string, ushort> Named = new()
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10, ["win"] = 0x5B, ["windows"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["backspace"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["space"] = 0x20,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["page up"] = 0x21, ["pagedown"] = 0x22, ["page down"] = 0x22,
        ["plus"] = 0xBB, ["="] = 0xBB, ["minus"] = 0xBD, ["-"] = 0xBD, [","] = 0xBC, ["."] = 0xBE, ["/"] = 0xBF
    };

    static ushort? Vk(string name)
    {
        if (Named.TryGetValue(name, out var vk)) return vk;
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return char.ToUpperInvariant(name[0]);
        if (name.Length is 2 or 3 && name[0] == 'f' && int.TryParse(name[1..], out var f) && f is >= 1 and <= 24) return (ushort)(0x6F + f);
        return null;
    }

    // "ctrl+shift+t" gives the key codes in press order, or null when any part is not a key.
    public static ushort[]? ParseChord(string keys)
    {
        var parts = (keys ?? "").ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var codes = parts.Select(Vk).ToArray();
        return codes.Length is 0 or > 4 || codes.Any(c => c == null) ? null : codes.Select(c => c!.Value).ToArray();
    }

    public static bool Press(string keys)
    {
        var chord = ParseChord(keys);
        if (chord == null) return false;
        static uint Flags(ushort vk) => vk is >= 0x21 and <= 0x2E or 0x5B ? Extended : 0;
        bool ok = true;
        foreach (var vk in chord)
        {
            ok &= Send(Key(vk, Flags(vk)));
            lock (heldKeys) heldKeys.Add(vk);
        }
        ReleaseAll();
        return ok;
    }

    public static void ReleaseAll()
    {
        lock (heldKeys) { foreach (var vk in heldKeys.Reverse()) Send(Key(vk, KeyUp)); heldKeys.Clear(); }
        lock (heldButtons) { foreach (var up in heldButtons) Send(Mouse(up)); heldButtons.Clear(); }
    }
}
