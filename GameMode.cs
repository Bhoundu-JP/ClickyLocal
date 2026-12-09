using System;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace ClickyLocal;

// Lets Clicky coexist with games: while a game (or any full-screen app) is running, Clicky frees the GPU memory,
// RAM and CPU it uses (the AI model and speech recognition) and wakes them again when the game closes.
public sealed class GameMode
{
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

    readonly Settings settings;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    bool manual, auto;

    public GameMode(Settings s)
    {
        settings = s;
        timer.Tick += (_, _) => Poll();
    }

    // True while Clicky is resting.
    public bool Active => manual || auto;
    public bool Manual => manual;
    public event Action<bool>? Changed;
    bool pending; int streak;

    public void Start() => timer.Start();

    public void SetManual(bool on)
    {
        bool was = Active;
        manual = on;
        Apply(was);
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    // Everyday apps that can go full-screen without being a game.
    static readonly string[] NotGames =
    {
        "claude", "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "explorer", "clickylocal", "code", "cursor",
        "windowsterminal", "powershell", "cmd", "devenv", "vlc", "mpv", "wmplayer", "powerpnt", "winword", "excel", "teams", "zoom",
        "obs64", "blender", "applicationframehost", "searchhost", "shellexperiencehost", "lockapp", "textinputhost"
    };

    // 3 = a Direct3D full-screen game. 2 = some full-screen app is in front, which counts only if it isn't an everyday app.
    static bool GameInFront()
    {
        try
        {
            if (SHQueryUserNotificationState(out int st) != 0) return false;
            if (st == 3) return true;
            if (st != 2) return false;
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return Array.IndexOf(NotGames, p.ProcessName.ToLowerInvariant()) < 0;
        }
        catch { return false; }
    }

    void Poll()
    {
        bool was = Active;
        if (!settings.AutoGameMode) { auto = false; pending = false; streak = 0; Apply(was); return; }
        bool seen = settings.AutoGameMode && GameInFront();
        // Debounce: a game must stay in front for ~6 s to start game mode, and be gone for ~15 s to end it (no flapping).
        streak = seen == pending ? streak + 1 : 1;
        pending = seen;
        if (pending != auto && streak >= (pending ? 2 : 5)) auto = pending;
        Apply(was);
    }

    void Apply(bool was)
    {
        if (Active == was) return;
        if (Active)
        {
            WhisperServer.Stop();
            _ = OllamaServer.UnloadAsync(settings);
        }
        else
        {
            WhisperServer.Start(settings.Language);
            _ = OllamaServer.EnsureAsync(settings, _ => { });
        }
        Changed?.Invoke(Active);
    }
}
