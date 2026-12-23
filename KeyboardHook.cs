using System;
using System.Runtime.InteropServices;

namespace ClickyLocal;

// Push-to-talk: hold Ctrl+Alt. Fires PttDown when both are held, PttUp when either is released.
public sealed class KeyboardHook : IDisposable
{
    readonly Native.HookProc proc;
    IntPtr hook = IntPtr.Zero;
    bool ctrl, alt, shift, active;

    // Which pair of modifier keys must be held for push-to-talk: "Ctrl+Alt", "Ctrl+Shift" or "Alt+Shift".
    public string Mode { get; set; } = "Ctrl+Alt";

    public event Action? PttDown;
    public event Action? PttUp;
    public event Action? DoubleTapCtrl;
    public event Action? EscTwice;

    bool escHeld;
    DateTime lastEsc = DateTime.MinValue;

    bool extraSeen, otherKey;
    DateTime ctrlDownAt, lastTap = DateTime.MinValue;

    // True when the third modifier key was held during the push-to-talk hold: the speech is then typed instead of answered.
    public bool Dictating => extraSeen;

    public KeyboardHook() { proc = Callback; }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    static bool Held(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    System.Threading.SynchronizationContext? ui;
    System.Windows.Threading.DispatcherTimer? watchdog;

    void Install()
    {
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
    }

    public void Start()
    {
        ui = System.Threading.SynchronizationContext.Current;
        Install();
        // Windows silently drops a keyboard hook if the app is ever slow to answer it, and a missed key-up leaves a key "stuck"
        // (which made Clicky open or listen on its own). Every few seconds: reinstall the hook and trust the real key state.
        watchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        watchdog.Tick += (_, _) =>
        {
            ctrl = Held(0x11); alt = Held(0x12); shift = Held(0x10);
            if (active && !BothHeld()) { active = false; Raise(PttUp); }
            Install();
        };
        watchdog.Start();
    }

    // Handlers run later on the interface thread, so this callback returns at once and Windows never times it out.
    void Raise(Action? a) { if (a == null) return; if (ui != null) ui.Post(_ => a(), null); else a(); }

    // An empty mode turns push-to-talk off; only the stop key is watched then.
    bool BothHeld() => Mode switch { "" => false, "Ctrl+Shift" => ctrl && shift, "Alt+Shift" => alt && shift, _ => ctrl && alt };

    IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            int vk = Marshal.ReadInt32(lParam);
            bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            bool up = msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP;
            // Esc twice within a second. Keys that Clicky sends itself carry our tag and don't count.
            if (vk == 0x1B && (down || up) && Marshal.ReadIntPtr(lParam, 16) != Input.Tag)
            {
                if (down && !escHeld)
                {
                    var at = DateTime.UtcNow;
                    if ((at - lastEsc).TotalMilliseconds < 1000) { lastEsc = DateTime.MinValue; Raise(EscTwice); }
                    else lastEsc = at;
                }
                escHeld = down;
            }
            if (down || up)
            {
                if (!(vk is 0xA0 or 0xA1 or 0x10 or 0xA2 or 0xA3 or 0x11 or 0xA4 or 0xA5 or 0x12)) { if (ctrl && !Held(0x11)) ctrl = false; if (alt && !Held(0x12)) alt = false; if (shift && !Held(0x10)) shift = false; }
                bool wasCtrl = ctrl;
                bool isCtrlKey = vk == 0xA2 || vk == 0xA3 || vk == 0x11;
                if (isCtrlKey) ctrl = down;
                else if (vk == 0xA4 || vk == 0xA5 || vk == 0x12) alt = down;
                else if (vk == 0xA0 || vk == 0xA1 || vk == 0x10) shift = down;

                // Double-tap Ctrl: two quick presses of Ctrl alone, with no other key in between.
                var now = DateTime.UtcNow;
                if (isCtrlKey && down && !wasCtrl) { ctrlDownAt = now; otherKey = false; }
                else if (!isCtrlKey && down) { otherKey = true; lastTap = DateTime.MinValue; }
                else if (isCtrlKey && up && !otherKey && (now - ctrlDownAt).TotalMilliseconds < 300)
                {
                    if ((now - lastTap).TotalMilliseconds < 450) { lastTap = DateTime.MinValue; Raise(DoubleTapCtrl); }
                    else lastTap = now;
                }

                bool both = BothHeld();
                // Holding the third modifier key during the push-to-talk hold switches it to dictation.
                bool third = Mode switch { "Ctrl+Shift" => alt, "Alt+Shift" => ctrl, _ => shift };
                if (both && !active) { active = true; extraSeen = third; Raise(PttDown); }
                else if (both && active && third) extraSeen = true;
                else if (!both && active) { active = false; Raise(PttUp); }
            }
        }
        return Native.CallNextHookEx(hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        watchdog?.Stop();
        if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
    }
}
