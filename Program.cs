using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ClickyLocal;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        var cli = Environment.GetCommandLineArgs();

        // CLI mode: run a single command and exit
        int cliIndex = Array.IndexOf(cli, "--cli");
        if (cliIndex > 0 && cliIndex + 1 < cli.Length)
        {
            RunCli(cli[cliIndex + 1]);
            return;
        }

        // MCP server mode: run as stdio MCP server
        int mcpIndex = Array.IndexOf(cli, "--mcp");
        if (mcpIndex > 0)
        {
            RunMcpServer();
            return;
        }

        int selfTest = Array.IndexOf(cli, "--selftest-job");
        if (selfTest > 0 && selfTest + 1 < cli.Length) { SelfTestJob(cli[selfTest + 1]); return; }

        using var mutex = new Mutex(true, "ClickyLocal.SingleInstance", out bool created);
        if (!created) return;

        if (!Bundle.EnsureUnpacked()) return;
        Extras.SeedBuiltIns();
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        var settings = Settings.Load();
        Profile.Seed(settings);
        Vocab.Seed();
        var overlay = new OverlayWindow();
        overlay.ApplySettings(settings);
        NotchWindow notch = null!;
        using var hook = new KeyboardHook { Mode = settings.Hotkey };
        UiLocator.Scope = () => settings.PrivateApp;
        Desktop.Draw = (shape, area) => app.Dispatcher.BeginInvoke(() => overlay.Draw(shape, area));
        var recorder = new Recorder();

        void Say(string t) => notch?.SetStatus(t);

        var companion = new Companion(settings, overlay, Say);
        var settingsPages = new SettingsPages(settings, companion, overlay,
            mode => hook.Mode = mode, lang => WhisperServer.Restart(lang), () => notch.ResetSize());
        notch = new NotchWindow(companion, settings, settingsPages);
        companion.Confirm = notch.ConfirmAsync;
        ForegroundTracker.Start();
        PcAgent.Preload();

        WhisperServer.Start(settings.Language);
        _ = OllamaServer.EnsureAsync(settings, t => app.Dispatcher.BeginInvoke(() => Say(t)));

        var game = new GameMode(settings);
        game.Changed += on => Say(on
            ? "Game mode: Clicky is resting so your game runs smoothly."
            : "Game mode off: Clicky is waking up (give it a few seconds).");
        game.Start();
        // Panel button: ON forces game mode; OFF turns it off and stops automatic detection, so it can't flip by itself.
        notch.GameToggle = on => { if (!on) { settings.AutoGameMode = false; settings.Save(); } game.SetManual(on); };
        game.Changed += on => notch.SetGameIndicator(on);
        notch.SetGameIndicator(game.Active);

        bool talking = false;
        var lastSpoke = DateTime.MinValue;
        var wake = new WakeWord(settings,
            () =>
            {
                // Don't listen while Clicky talks or for a moment afterwards, or it hears its own voice from the speakers.
                if (companion.IsSpeaking) lastSpoke = DateTime.UtcNow;
                return game.Active || talking || companion.IsBusy || (DateTime.UtcNow - lastSpoke).TotalMilliseconds < 500;
            },
            cmd => app.Dispatcher.InvokeAsync(() => companion.AskAsync(cmd)).Task.Unwrap(),
            t => Say(t));
        wake.Awake = on => notch.SetSession(on);
        wake.Level = v => notch.PushLevel(v);
        wake.Speak = t => app.Dispatcher.BeginInvoke(() => companion.SpeakOnly(t));
        wake.Confirming = () => notch.Confirming;
        wake.Approval = allowed => notch.Answer(allowed);
        wake.Speaking = () => companion.IsSpeaking;
        wake.StopRequested = () => app.Dispatcher.BeginInvoke(() => companion.StopSpeaking());
        settingsPages.wakeToggle = on => { if (on) wake.Start(); else wake.Stop(); };

        TelegramBot.Init(settings,
            (text, confirm) => app.Dispatcher.InvokeAsync(() => companion.AskRemoteAsync(text, confirm)).Task.Unwrap(),
            companion.Confirm);
        TelegramBot.Restart();
        DiscordBot.Init(settings,
            (text, confirm) => app.Dispatcher.InvokeAsync(() => companion.AskRemoteAsync(text, confirm, "Discord")).Task.Unwrap(),
            companion.Confirm);
        DiscordBot.Restart();
        if (settings.AppUsageEnabled) AppUsage.Start();

        // The morning brief: once a day, at or after the set time and before noon (the PC may start late).
        var briefTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        briefTimer.Tick += async (_, _) =>
        {
            var now = DateTime.Now;
            var today = now.ToString("yyyy-MM-dd");
            if (!settings.MorningBrief || settings.BriefSentOn == today || game.Active || companion.IsBusy || now.Hour >= 12) return;
            if (!TimeSpan.TryParse(settings.BriefTime, out var at) || now.TimeOfDay < at) return;
            settings.BriefSentOn = today;
            settings.Save();
            string brief = "";
            void Keep(string who, string text) => brief = text;
            companion.Exchange += Keep;
            await companion.AskAsync("give me my daily briefing");
            companion.Exchange -= Keep;
            await TelegramBot.Send(brief);
            await DiscordBot.Send(brief);
        };
        briefTimer.Start();
        game.Changed += on => { if (on) wake.Stop(); else wake.Start(); };

        void StartTalk()
        {
            if (game.Active) { Say("Clicky is resting for your game. Right-click the tray icon > Game mode to wake it."); return; }
            companion.StopSpeaking();
            recorder.Device = settings.MicDevice;
            if (recorder.Start())
            {
                talking = true;
                overlay.SetListening(true);
                notch.SetListening(true);
                Say("Listening...");
            }
            else Say("No microphone found.");
        }

        async void StopTalk()
        {
            overlay.SetListening(false);
            notch.SetListening(false);
            talking = false;
            bool dictate = hook.Dictating;
            var pcm = recorder.Stop();
            if (game.Active) return;
            Say(dictate ? "Transcribing to type..." : "Transcribing...");
            string text;
            try { text = await Transcriber.TranscribeAsync(pcm); }
            catch (Exception ex) { Say("Speech error: " + ex.Message); return; }
            if (string.IsNullOrWhiteSpace(text)) { Say("Didn't catch that."); return; }
            if (dictate)
            {
                // Dictation: the words go straight into whatever field you were typing in.
                await Task.Run(() => SystemTools.PasteText(text.Trim()));
                Say("Typed: " + text.Trim());
                return;
            }
            await companion.AskAsync(text);
        }

        // Esc twice stops the agent, background jobs, speech and any open question.
        hook.EscTwice += () => { if (settings.EscStop) Panic.Trigger(); };
        Panic.Stopped += () => app.Dispatcher.BeginInvoke(() =>
        {
            companion.StopSpeaking();
            notch.Answer(false);
            Say("Stopped.");
        });

        hook.PttDown += StartTalk;
        hook.PttUp += StopTalk;
        hook.DoubleTapCtrl += () => app.Dispatcher.BeginInvoke(() => notch.ShowChatInput());
        JobManager.StartScheduler(settings);
        Assistant.StartTimer();
        BrowserBridge.Start(settings);
        notch.TalkStart += StartTalk;
        notch.TalkStop += StopTalk;
        hook.Start();
        if (!game.Active) wake.Start();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Settings", null, (_, _) => notch.ShowSettings());
        var gameItem = new ToolStripMenuItem("Game mode (pause Clicky)") { CheckOnClick = true };
        gameItem.Click += (_, _) => game.SetManual(gameItem.Checked);
        menu.Items.Add(gameItem);
        menu.Items.Add("Quit", null, (_, _) => app.Shutdown());
        Icon trayIcon;
        try { trayIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Information; }
        catch { trayIcon = SystemIcons.Information; }
        using var tray = new NotifyIcon { Icon = trayIcon, Text = "Clicky Local", Visible = true, ContextMenuStrip = menu };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) notch.Expand(); };

        overlay.Show();
        notch.Show();
        Say(settings.WakeWord ? "Say \"Hey Clicky\" and ask me anything." : WhisperServer.ModelPath != null
            ? $"Hold {settings.HotkeyLabel} and ask about your screen."
            : $"Hold {settings.HotkeyLabel} and ask about your screen (Windows speech).");
        app.Run();
        tray.Visible = false;
        briefTimer.Stop();
        TelegramBot.Stop();
        DiscordBot.Stop();
        AppUsage.Stop();
        wake.Stop();
        WhisperServer.Stop();
        OllamaServer.Stop();
        LlamaServer.Stop();
        Extras.Shutdown();
        JobManager.StopAll();
        Assistant.StopTimer();
        BrowserBridge.Stop();
    }

    // Developer check: "ClickyLocal.exe --selftest-job <topic>" runs one research job without the interface and writes the outcome to selftest.txt.
    static void SelfTestJob(string topic)
    {
        var settings = Settings.Load();
        settings.Provider = "local"; // for this check only; nothing is saved
        var outFile = System.IO.Path.Combine(Settings.Folder, "selftest.txt");
        try
        {
            if (topic.StartsWith("find:"))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var res = FileFinder.Search(topic[5..], null, s => s);
                System.IO.File.WriteAllText(outFile, $"{sw.ElapsedMilliseconds} ms\n" + string.Join("\n", res));
                return;
            }
            if (topic.StartsWith("point:"))
            {
                var items = UiLocator.Collect();
                var hit = UiLocator.Lexical(UiLocator.StripLandmarks(topic[6..]), items);
                System.IO.File.WriteAllText(outFile, $"items={items.Count} hit={(hit == null ? "none" : hit.Name + " at " + (int)hit.X + "," + (int)hit.Y)}");
                return;
            }
            if (topic.StartsWith("eval:"))
            {
                System.IO.File.WriteAllText(outFile, EvalChecks.Run(topic[5..]));
                return;
            }
            if (topic == "windows")
            {
                System.IO.File.WriteAllText(outFile, WindowInfo.SpokenOpenApps());
                return;
            }
            if (topic.StartsWith("vocab:"))
            {
                Vocab.Seed();
                System.IO.File.WriteAllText(outFile, Vocab.Apply(topic[6..]));
                return;
            }
            if (topic.StartsWith("chat:"))
            {
                // Plain chat through the configured engine (online or local), no screen, no tools. Questions are split by |.
                var live = Settings.Load();
                var sbc = new System.Text.StringBuilder();
                foreach (var q in topic[5..].Split('|'))
                {
                    var client = new LocalVisionClient(live);
                    if (Companion.Noise(q)) { sbc.AppendLine("Q: " + q + " -> (ignored as noise)"); continue; }
                    var r = client.AskAsync(q, new List<Shot>(), null, null).GetAwaiter().GetResult();
                    sbc.AppendLine("Q: " + q + " -> " + r);
                }
                System.IO.File.WriteAllText(outFile, sbc.ToString());
                return;
            }
            if (topic.StartsWith("ask:"))
            {
                // Runs one request through the normal tool-using agent (foreground settings) and records the answer.
                var agent = new PcAgent(settings, new LocalVisionClient(settings));
                var reply = agent.RunAsync(topic[4..], Consent.AskAsync, _ => { }).GetAwaiter().GetResult();
                System.IO.File.WriteAllText(outFile, reply);
                return;
            }
            if (topic == "bridge-live")
            {
                // Against the real Chrome extension: only harmless actions (tab count, a Google search, reading example.com).
                BrowserBridge.Start(settings);
                var sbl = new System.Text.StringBuilder();
                var waitLive = DateTime.Now.AddSeconds(40);
                while (!BrowserBridge.Connected && DateTime.Now < waitLive) Thread.Sleep(300);
                sbl.AppendLine("connected: " + BrowserBridge.Connected + " version=" + BrowserBridge.Version);
                if (BrowserBridge.Connected)
                {
                    var tabs = BrowserBridge.CallAsync("tabs").GetAwaiter().GetResult() as System.Text.Json.Nodes.JsonArray;
                    sbl.AppendLine("open tabs: " + tabs?.Count);
                    sbl.AppendLine("SEARCH: " + BrowserTools.SearchAsync("capital of France").GetAwaiter().GetResult());
                    sbl.AppendLine("READ: " + BrowserTools.ReadAsync("https://example.com", settings, _ => Task.FromResult(false)).GetAwaiter().GetResult());
                }
                System.IO.File.WriteAllText(outFile, sbl.ToString());
                BrowserBridge.Stop();
                return;
            }
            if (topic == "bridge-hold")
            {
                // Keeps the bridge open for a while and reports whether anything ever got through.
                BrowserBridge.AllowMissingOriginForTest = true;
                bool everConnected = false;
                BrowserBridge.StatusChanged += () => { if (BrowserBridge.Connected) everConnected = true; };
                BrowserBridge.Start(settings);
                Thread.Sleep(14000);
                System.IO.File.WriteAllText(outFile, "ever connected: " + everConnected);
                BrowserBridge.Stop();
                return;
            }
            if (topic == "bridge")
            {
                // Waits for a test client to connect as the extension, then runs every browser tool once.
                BrowserBridge.AllowMissingOriginForTest = true;
                BrowserBridge.Start(settings);
                var sb = new System.Text.StringBuilder();
                var waitUntil = DateTime.Now.AddSeconds(45);
                while (!BrowserBridge.Connected && DateTime.Now < waitUntil) Thread.Sleep(200);
                sb.AppendLine("connected: " + BrowserBridge.Connected + " version=" + BrowserBridge.Version);
                if (BrowserBridge.Connected)
                {
                    Func<string, Task<bool>> yes = what => { sb.AppendLine("  [asked] " + what); return Task.FromResult(true); };
                    sb.AppendLine("TABS: " + BrowserTools.TabsAsync().GetAwaiter().GetResult());
                    sb.AppendLine("SEARCH: " + BrowserTools.SearchAsync("capital of France").GetAwaiter().GetResult());
                    sb.AppendLine("READ: " + BrowserTools.ReadAsync(null, settings, yes).GetAwaiter().GetResult());
                    sb.AppendLine("CLICK safe: " + BrowserTools.ClickAsync("More information", yes).GetAwaiter().GetResult());
                    sb.AppendLine("CLICK risky: " + BrowserTools.ClickAsync("Send", yes).GetAwaiter().GetResult());
                    sb.AppendLine("TYPE search: " + BrowserTools.TypeAsync("search", "hello", true, yes).GetAwaiter().GetResult());
                    sb.AppendLine("TYPE other: " + BrowserTools.TypeAsync("name", "Sam", false, yes).GetAwaiter().GetResult());
                    sb.AppendLine("TYPE password: " + BrowserTools.TypeAsync("password", "hunter2", false, yes).GetAwaiter().GetResult());
                    sb.AppendLine("OPEN long: " + BrowserTools.OpenAsync("https://example.com/?" + new string('a', 300), yes).GetAwaiter().GetResult());
                }
                System.IO.File.WriteAllText(outFile, sb.ToString());
                BrowserBridge.Stop();
                return;
            }
            if (topic == "--sched")
            {
                var sb = new System.Text.StringBuilder();
                foreach (var phrase in new[] { "day at 8am", "morning", "evening", "weekday at 9:30", "monday at 7 pm", "2 hours", "30 minutes", "hour", "night", "friday", "banana" })
                {
                    var r = new Routine();
                    bool ok = JobManager.TryParseWhen(phrase, r);
                    sb.AppendLine($"{phrase,-18} -> {(ok ? r.When : "NOT PARSED")}");
                }
                System.IO.File.WriteAllText(outFile, sb.ToString());
                return;
            }
            OllamaServer.EnsureAsync(settings, _ => { }).GetAwaiter().GetResult();
            var job = JobManager.Start(settings, "Research: " + topic, "Research this topic and write a report: " + topic);
            var until = DateTime.Now.AddMinutes(8);
            while (job.Status == "running" && DateTime.Now < until) Thread.Sleep(1000);
            System.IO.File.WriteAllText(outFile, $"status: {job.Status}\nprogress: {job.Progress}\nfile: {job.ArtifactPath}\n\n{job.Result}");
        }
        catch (Exception ex) { System.IO.File.WriteAllText(outFile, "error: " + ex); }
        }

    // "ClickyLocal.exe --cli <command>" runs one request and prints the answer.
    // Risky actions open an Allow / Deny window; they are never approved automatically.
    static void RunCli(string command)
    {
        var settings = Headless();
        settings.AskBeforeRisky = true;
        var agent = new PcAgent(settings, new LocalVisionClient(settings));
        Console.WriteLine(WithStopKey(settings, () => agent.RunAsync(command, Consent.AskAsync, _ => { })));
    }

    // "ClickyLocal.exe --mcp" lets another AI program connect. Off unless switched on in Settings.
    static void RunMcpServer()
    {
        if (!Settings.Load().McpEnabled)
        {
            Console.Error.WriteLine("Clicky's MCP server is off. Switch it on in Settings > Features.");
            Environment.ExitCode = 1;
            return;
        }
        var settings = Headless();
        WithStopKey(settings, async () =>
        {
            var utf8 = new System.Text.UTF8Encoding(false);
            using var input = new System.IO.StreamReader(Console.OpenStandardInput(), utf8);
            using var output = new System.IO.StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
            await new ClickyMcpServer(settings, input, output, Consent.AskAsync).RunAsync();
            return "";
        });
    }

    static Settings Headless()
    {
        var settings = Settings.Load();
        Bundle.EnsureUnpacked();
        Extras.SeedBuiltIns();
        Profile.Seed(settings);
        Vocab.Seed();
        UiLocator.Scope = () => settings.PrivateApp;
        ForegroundTracker.Start();
        OllamaServer.EnsureAsync(settings, _ => { }).GetAwaiter().GetResult();
        return settings;
    }

    // Runs work on a background thread while this one answers the keyboard hook, so Esc twice works.
    static string WithStopKey(Settings settings, Func<Task<string>> work)
    {
        var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        using var hook = new KeyboardHook { Mode = "" };
        hook.EscTwice += () => { if (settings.EscStop) Panic.Trigger(); };
        var result = "";
        app.Startup += async (_, _) =>
        {
            hook.Start();
            try { result = await Task.Run(work); }
            catch (OperationCanceledException) { result = "Stopped."; }
            catch (Exception ex) { result = "Error: " + ex.Message; Console.Error.WriteLine(result); }
            app.Shutdown();
        };
        app.Run();
        return result;
    }
}
