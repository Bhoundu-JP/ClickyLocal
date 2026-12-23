using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using NAudio.Wave;
using Path = System.IO.Path;

namespace ClickyLocal;

public sealed class ToggleSwitch : Border
{
    readonly Ellipse knob = new() { Width = 18, Height = 18, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    public bool IsOn { get; private set; }
    public event Action<bool>? Changed;

    public ToggleSwitch(bool on)
    {
        Width = 44; Height = 24; CornerRadius = new CornerRadius(12); Cursor = Cursors.Hand; Child = knob;
        Apply(on);
        MouseLeftButtonUp += (_, _) => { Apply(!IsOn); Changed?.Invoke(IsOn); };
    }

    void Apply(bool on)
    {
        IsOn = on;
        Background = new SolidColorBrush(on ? Color.FromRgb(0x3B, 0x82, 0xF6) : Color.FromRgb(0x3A, 0x40, 0x3D));
        knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        knob.Margin = on ? new Thickness(0, 0, 3, 0) : new Thickness(3, 0, 0, 0);
    }
}

// The settings pages, built as plain UI so they can live inside the dropdown panel.
public sealed partial class SettingsPages
{
    static readonly FontFamily Ui = new("Segoe UI Variable Text, Segoe UI");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    static SolidColorBrush B(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    static SolidColorBrush Faint(byte alpha) => new(Color.FromArgb(alpha, 255, 255, 255));

    readonly Settings s;
    readonly Companion companion;
    readonly OverlayWindow overlay;
    readonly Action<string> setHotkey;
    public Action<bool>? wakeToggle;
    readonly Action<string> restartWhisper;
    readonly Action resetNotch;

    public static readonly (string name, string glyph, string blurb)[] Pages =
    {
        ("General", "", "Name, shortcut, startup"),
        ("PC Control", "", "What Clicky may do on this PC"),
        ("AI Model", "", "Model, creativity, personality"),
        ("Voice & Speech", "", "Voice, speed, microphone, language"),
        ("Appearance", "", "Cursor buddy and notch"),
        ("Privacy & Data", "", "Health, screens, logs, reset"),
        ("Memory & Skills", "", "Memory, skills and plugins"),
        ("Jobs & Routines", "", "Background jobs and repeating work"),
        ("Chrome", "", "Use Google and your browser"),
        ("About", "", "This build"),
        ("Features", "", "Instant commands, safety, extras"),
        ("Connections", "", "Router, Google, Telegram, Discord")
    };

    readonly SolidColorBrush primary = B("#F2F3F2");
    readonly SolidColorBrush secondary = B("#B9BDBA");
    readonly SolidColorBrush tertiary = B("#7E847F");

    public SettingsPages(Settings settings, Companion c, OverlayWindow o,
        Action<string> hotkey, Action<string> whisperRestart, Action notchReset)
    {
        s = settings; companion = c; overlay = o;
        setHotkey = hotkey; restartWhisper = whisperRestart; resetNotch = notchReset;
    }

    public UIElement Build(int index) => index switch
    {
        0 => GeneralPage(),
        1 => PcControlPage(),
        2 => ModelPage(),
        3 => VoicePage(),
        4 => AppearancePage(),
        5 => PrivacyPage(),
        6 => ExtrasPage(),
        7 => JobsPage(),
        8 => ChromePage(),
        10 => FeaturesPage(),
        11 => ConnectionsPage(),
        _ => AboutPage()
    };

    // ---------- memory, skills and plugins ----------

    static string? PickFolder(string description)
    {
        using var d = new System.Windows.Forms.FolderBrowserDialog { Description = description, UseDescriptionForTitle = true };
        return d.ShowDialog() == System.Windows.Forms.DialogResult.OK ? d.SelectedPath : null;
    }

    static string Short(string text, int max) => text.Length > max ? text[..max].TrimEnd() + "…" : text;

    static string? FindChrome()
    {
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe");
                if (k?.GetValue(null) is string path && File.Exists(path)) return path;
            }
            catch { }
        }
        foreach (var path in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        })
            if (File.Exists(path)) return path;
        return null;
    }

    UIElement ChromePage()
    {
        var page = NewPage("Let Clicky use Google and your own Chrome through a small extension. Everything stays on this PC.");
        var host = new StackPanel();
        page.Children.Add(host);

        void Render()
        {
            host.Children.Clear();
            host.Children.Add(Section("Connection"));
            var dot = new Ellipse { Width = 10, Height = 10, Fill = B(BrowserBridge.Connected ? "#34D399" : "#F87171"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var status = new StackPanel { Orientation = Orientation.Horizontal };
            status.Children.Add(dot);
            status.Children.Add(T(BrowserBridge.Connected ? "Connected" + (BrowserBridge.Version.Length > 0 ? " (extension " + BrowserBridge.Version + ")" : "") : s.BrowserEnabled ? "Waiting for the extension" : "Off", 12.5, secondary));
            host.Children.Add(Card(
                Row("Status", null, status),
                Row("Use Chrome", "Lets Clicky search Google and read or use pages in your Chrome.", Toggle(s.BrowserEnabled, on =>
                {
                    s.BrowserEnabled = on; Save();
                    if (on) BrowserBridge.Start(s); else BrowserBridge.Stop();
                    Render();
                }))));

            host.Children.Add(Section("Add the extension (once)"));
            var steps = T("1. Press \"Open Chrome extensions\" below.\n2. Switch on Developer mode (top right of that page).\n3. Press Load unpacked and choose the folder shown below.\n4. This page turns green. Clicky then searches with real Google.", 12.5, secondary);
            steps.Margin = new Thickness(4, 0, 4, 10);
            host.Children.Add(steps);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var errorText = T("", 11.5, B("#F87171"));
            buttons.Children.Add(Btn("Open Chrome extensions", () =>
            {
                BrowserBridge.PrepareExtension(s);
                var chrome = FindChrome();
                try
                {
                    if (chrome == null) throw new FileNotFoundException();
                    Process.Start(new ProcessStartInfo(chrome, "chrome://extensions") { UseShellExecute = false });
                    errorText.Text = "";
                }
                catch { errorText.Text = "Couldn't find Chrome. Open it yourself and go to chrome://extensions."; }
            }));
            var folderBtn = Btn("Open extension folder", () =>
            {
                BrowserBridge.PrepareExtension(s);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{BrowserBridge.ExtensionFolder}\"") { UseShellExecute = true });
            });
            folderBtn.Margin = new Thickness(8, 0, 0, 0);
            buttons.Children.Add(folderBtn);
            var refresh = Btn("Refresh", Render);
            refresh.Margin = new Thickness(8, 0, 0, 0);
            buttons.Children.Add(refresh);
            host.Children.Add(buttons);
            errorText.Margin = new Thickness(4, 6, 4, 0);
            host.Children.Add(errorText);
            var path = T(BrowserBridge.ExtensionFolder, 11.5, tertiary);
            path.Margin = new Thickness(4, 8, 4, 0);
            host.Children.Add(path);

            var note = T("Privacy: the extension only talks to Clicky on this PC, and both prove they share a secret before anything is allowed. It can read pages you open and click or type for you, but Clicky asks first before risky clicks, and never fills passwords or payment fields. With the online API selected, Clicky asks before sending a page's text online.", 11.5, tertiary);
            note.Margin = new Thickness(4, 14, 4, 0);
            host.Children.Add(note);
        }

        Action refreshUi = () => host.Dispatcher.BeginInvoke(Render);
        host.Loaded += (_, _) => BrowserBridge.StatusChanged += refreshUi;
        host.Unloaded += (_, _) => BrowserBridge.StatusChanged -= refreshUi;
        Render();
        return page;
    }

    UIElement JobsPage()
    {
        var page = NewPage("Work that runs in the background. Routines only run while Clicky is open and your PC is awake.");
        var host = new StackPanel();
        page.Children.Add(host);

        void Render()
        {
            host.Children.Clear();

            host.Children.Add(Section("To-do list"));
            var todoRows = new List<UIElement>();
            foreach (var item in Assistant.Todos())
            {
                var todo = item;
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                buttons.Children.Add(Toggle(todo.Done, on => Assistant.SetTodoDone(todo, on)));
                var del = Btn("Delete", () => { Assistant.RemoveTodo(todo.Text); Render(); });
                del.Margin = new Thickness(10, 0, 0, 0);
                buttons.Children.Add(del);
                todoRows.Add(Row(Short(todo.Text, 60), todo.Done ? "Done" : "To do", buttons));
            }
            if (todoRows.Count == 0) todoRows.Add(Row("Nothing here yet", "Say \"add buy milk to my to-do list\".", new TextBlock()));
            host.Children.Add(Card(todoRows.ToArray()));

            host.Children.Add(Section("Reminders"));
            var remRows = new List<UIElement>();
            foreach (var item in Assistant.Reminders())
            {
                var rem = item;
                remRows.Add(Row(Short(rem.Text, 60), rem.At.ToString("ddd d MMM, h:mm tt"), Btn("Cancel", () => { Assistant.CancelReminder(rem.Text); Render(); })));
            }
            if (remRows.Count == 0) remRows.Add(Row("No reminders", "Say \"remind me to call mom in 20 minutes\".", new TextBlock()));
            host.Children.Add(Card(remRows.ToArray()));

            host.Children.Add(Section("Jobs"));
            var rows = new List<UIElement>();
            foreach (var job in JobManager.AllJobs().Take(12))
            {
                var j = job;
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                if (j.Status == "running") buttons.Children.Add(Btn("Cancel", () => { JobManager.Cancel(j); Render(); }));
                else if (j.Status == "done" && File.Exists(j.ArtifactPath))
                    buttons.Children.Add(Btn("Open report", () => Process.Start(new ProcessStartInfo(j.ArtifactPath) { UseShellExecute = true })));
                var detail = $"{j.Status} · {j.Started:g}" + (j.Status == "running" && j.Progress.Length > 0 ? " · " + j.Progress : j.Status == "failed" ? " · " + j.Progress : "");
                rows.Add(Row(Short(j.Title, 55), detail + (j.Source != "you" ? $" · from {j.Source}" : ""), buttons));
            }
            if (rows.Count == 0) rows.Add(Row("No jobs yet", "Say \"research electric cars in the background\" and it shows up here.", new TextBlock()));
            host.Children.Add(Card(rows.ToArray()));

            host.Children.Add(Section("Routines"));
            var rrows = new List<UIElement>();
            foreach (var routine in JobManager.AllRoutines())
            {
                var r = routine;
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                buttons.Children.Add(Toggle(r.Enabled, on => JobManager.SetRoutineEnabled(r, on)));
                var del = Btn("Delete", () => { JobManager.RemoveRoutine(r); Render(); });
                del.Margin = new Thickness(10, 0, 0, 0);
                buttons.Children.Add(del);
                rrows.Add(Row(Short(r.Title, 55), $"{r.When}" + (r.LastRun is { } last ? $" · last ran {last:g}" : ""), buttons));
            }
            if (rrows.Count == 0) rrows.Add(Row("No routines yet", "Say \"every morning at 8, tell me the AI news\".", new TextBlock()));
            host.Children.Add(Card(rrows.ToArray()));

            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            tools.Children.Add(Btn("Refresh", Render));
            var folder = Btn("Open reports folder", () =>
            {
                var d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "jobs");
                Directory.CreateDirectory(d);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{d}\"") { UseShellExecute = true });
            });
            folder.Margin = new Thickness(8, 0, 0, 0);
            tools.Children.Add(folder);
            tools.Margin = new Thickness(0, 12, 0, 0);
            host.Children.Add(tools);
            var note = T("Background jobs only read and search; they never change files or apps, so they don't need your approval. Jobs use the AI model you have selected.", 11.5, tertiary);
            note.Margin = new Thickness(4, 10, 4, 0);
            host.Children.Add(note);
        }

        Action refresh = () => host.Dispatcher.BeginInvoke(Render);
        host.Loaded += (_, _) => { JobManager.Changed += refresh; Assistant.Changed += refresh; };
        host.Unloaded += (_, _) => { JobManager.Changed -= refresh; Assistant.Changed -= refresh; };
        Render();
        return page;
    }

    UIElement ExtrasPage()
    {
        var page = NewPage("Attach memory, skills and plugins, the way you do in Claude.");
        var host = new StackPanel();
        page.Children.Add(host);

        void Folders(string title, List<string> list, string? claudeQuick, string quickLabel, string pickText)
        {
            var rows = new List<UIElement>();
            foreach (var f in list.ToList())
            {
                var path = f;
                rows.Add(Row(path, "Attached folder", Btn("Remove", () => { list.Remove(path); Save(); Extras.Invalidate(); Render(); })));
            }
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(Btn("Attach a folder…", () =>
            {
                var p = PickFolder(pickText);
                if (p != null && !list.Contains(p, StringComparer.OrdinalIgnoreCase)) { list.Add(p); Save(); Extras.Invalidate(); Render(); }
            }));
            if (claudeQuick != null && Directory.Exists(claudeQuick) && !list.Contains(claudeQuick, StringComparer.OrdinalIgnoreCase))
            {
                var q = Btn(quickLabel, () => { list.Add(claudeQuick); Save(); Extras.Invalidate(); Render(); });
                q.Margin = new Thickness(8, 0, 0, 0);
                buttons.Children.Add(q);
            }
            rows.Add(Row(title, null, buttons));
            host.Children.Add(Card(rows.ToArray()));
        }

        void Render()
        {
            host.Children.Clear();

            // Memory
            host.Children.Add(Section("Memory"));
            var memRows = new List<UIElement>
            {
                Row("Use memory", "Say \"remember that ...\" or \"forget ...\". What you save is added to every answer.", Toggle(s.MemoryEnabled, on => { s.MemoryEnabled = on; Save(); }))
            };
            foreach (var mem in Extras.OwnMemories())
            {
                var m = mem;
                memRows.Add(Row(Short(m, 90), null, Btn("Remove", () => { Extras.ForgetExact(m); Render(); })));
            }
            var addBox = new TextBox { Width = 230, MinHeight = 32, Padding = new Thickness(8, 6, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
            var addRow = new StackPanel { Orientation = Orientation.Horizontal };
            addRow.Children.Add(addBox);
            var addBtn = Btn("Add", () => { if (addBox.Text.Trim().Length > 0) { Extras.Remember(addBox.Text); Render(); } });
            addBtn.Margin = new Thickness(8, 0, 0, 0);
            addRow.Children.Add(addBtn);
            memRows.Add(Row("Add a memory", null, addRow));
            host.Children.Add(Card(memRows.ToArray()));
            var uniBox = Box(s.UniversalMemoryPath, v => { s.UniversalMemoryPath = v.Trim(); Save(); }, 230);
            var uniNote = s.IsOnline
                ? "Paused while the online API is selected, so your old chats never leave this PC."
                : Extras.UniversalActive(s) ? "Found. Ask things like \"what did we do on Clicky last time?\"" : "Not found at this path.";
            host.Children.Add(Card(
                Row("Universal memory", "Lets Clicky look up your saved conversations from Claude and other AI apps.", Toggle(s.UniversalMemoryEnabled, on => { s.UniversalMemoryEnabled = on; Save(); Render(); })),
                Row("Memory folder", uniNote, uniBox)));
            Folders("Attach memory", s.MemoryFolders, null, "", "Pick a folder of notes (.md files) for Clicky to read");

            // Skills
            host.Children.Add(Section("Skills"));
            var skillRows = new List<UIElement>
            {
                Row("Use skills", "A skill is a folder with a SKILL.md. Clicky uses one when your request matches it, or when you say its name.", Toggle(s.SkillsEnabled, on => { s.SkillsEnabled = on; Save(); }))
            };
            foreach (var k in Extras.AllSkills(s).Where(k => k.Plugin == null))
            {
                var skill = k;
                skillRows.Add(Row(skill.Name, Short(skill.Description, 110), Toggle(Extras.IsOn(s, skill.Id), on => Extras.SetOn(s, skill.Id, on))));
            }
            if (!Extras.AllSkills(s).Any(k => k.Plugin == null))
                skillRows.Add(Row("No skills yet", "Attach a folder of skills below, or drop skill folders into Clicky's skills folder.", Btn("Open Clicky's folder", () =>
                {
                    Directory.CreateDirectory(Extras.OwnSkillsFolder);
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Extras.OwnSkillsFolder}\"") { UseShellExecute = true });
                })));
            host.Children.Add(Card(skillRows.ToArray()));
            Folders("Attach skills", s.SkillFolders, Extras.ClaudeSkillsFolder, "Add Claude's skills", "Pick a folder that contains skills");

            // Plugins
            host.Children.Add(Section("Plugins"));
            var plugRows = new List<UIElement>
            {
                Row("Use plugins", "Plugins bring skills, commands and tools. Their tools need Clicky's PC control, and ask before running.", Toggle(s.PluginsEnabled, on => { s.PluginsEnabled = on; Save(); }))
            };
            foreach (var p in Extras.AllPlugins(s))
            {
                var plugin = p;
                var parts = new List<string>();
                if (plugin.Skills > 0) parts.Add($"{plugin.Skills} skill(s)");
                if (plugin.Commands > 0) parts.Add($"{plugin.Commands} command(s)");
                if (plugin.Mcp.Count > 0) parts.Add($"{plugin.Mcp.Count} tool server(s)");
                plugRows.Add(Row(plugin.Name, parts.Count > 0 ? string.Join(", ", parts) : "Nothing Clicky can use", Toggle(Extras.IsOn(s, plugin.Id), on => Extras.SetOn(s, plugin.Id, on))));
                foreach (var d in plugin.Mcp)
                {
                    var def = d;
                    plugRows.Add(Row("   " + def.Name, Extras.McpStatus(def), def.Supported ? Toggle(Extras.IsOn(s, def.Id), on => Extras.SetOn(s, def.Id, on)) : new TextBlock()));
                }
            }
            if (Extras.AllPlugins(s).Count == 0)
                plugRows.Add(Row("No plugins yet", "Attach a plugin folder below. Plugins made for Claude work here.", new TextBlock()));
            host.Children.Add(Card(plugRows.ToArray()));
            Folders("Attach plugins", s.PluginFolders, Extras.ClaudePluginsFolder, "Add Claude's plugins", "Pick a plugin folder, or a folder that contains plugins");

            var note = T("Plugin tools that connect to online services aren't supported yet. Small local models can handle only a few tools at a time, so switch off plugins you don't need.", 11.5, tertiary);
            note.Margin = new Thickness(4, 10, 4, 0);
            host.Children.Add(note);
        }

        Render();
        return page;
    }

    // ---------- building blocks ----------

    TextBlock T(string text, double size, Brush fg, FontWeight? weight = null) =>
        new() { Text = text, FontFamily = Ui, FontSize = size, Foreground = fg, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap };

    void Save() => s.Save();

    StackPanel NewPage(string subtitle)
    {
        var page = new StackPanel { Margin = new Thickness(16, 12, 16, 18) };
        var sub = T(subtitle, 12, tertiary);
        sub.Margin = new Thickness(4, 0, 0, 4);
        page.Children.Add(sub);
        return page;
    }

    UIElement Section(string title)
    {
        var t = T(title.ToUpperInvariant(), 10.5, tertiary, FontWeights.SemiBold);
        t.Margin = new Thickness(4, 16, 0, 8);
        return t;
    }

    Border Card(params UIElement[] rows)
    {
        var stack = new StackPanel();
        for (int i = 0; i < rows.Length; i++)
        {
            if (i > 0) stack.Children.Add(new Border { Height = 1, Background = Faint(0x10), Margin = new Thickness(14, 0, 14, 0) });
            stack.Children.Add(rows[i]);
        }
        return new Border { Background = B("#181B1A"), CornerRadius = new CornerRadius(10), BorderBrush = Faint(0x14), BorderThickness = new Thickness(1), Child = stack };
    }

    UIElement Row(string label, string? desc, UIElement control)
    {
        var grid = new Grid { Margin = new Thickness(14, 11, 14, 11) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(T(label, 13.5, primary, FontWeights.Medium));
        if (desc != null) left.Children.Add(T(desc, 11.5, tertiary));
        Grid.SetColumn(control, 1);
        if (control is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left);
        grid.Children.Add(control);
        return grid;
    }

    UIElement Stacked(string label, string? desc, UIElement control)
    {
        var stack = new StackPanel { Margin = new Thickness(14, 11, 14, 13) };
        stack.Children.Add(T(label, 13.5, primary, FontWeights.Medium));
        if (desc != null) stack.Children.Add(T(desc, 11.5, tertiary));
        if (control is FrameworkElement fe) fe.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(control);
        return stack;
    }

    TextBox Box(string text, Action<string> changed, double width = 200)
    {
        var box = new TextBox { Text = text, Width = width, MinHeight = 32, Padding = new Thickness(8, 6, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
        box.TextChanged += (_, _) => changed(box.Text);
        return box;
    }

    ComboBox Combo(IEnumerable<string> items, string? selected, Action<string> changed, double width = 200)
    {
        var combo = new ComboBox { Width = width, MinHeight = 32 };
        foreach (var item in items) combo.Items.Add(item);
        combo.SelectedItem = selected;
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is string v) changed(v); };
        return combo;
    }

    Button Btn(string text, Action click)
    {
        var b = new Button { Content = text, Padding = new Thickness(12, 5, 12, 5), MinHeight = 32 };
        b.Click += (_, _) => click();
        return b;
    }

    ToggleSwitch Toggle(bool on, Action<bool> changed)
    {
        var t = new ToggleSwitch(on);
        t.Changed += changed;
        return t;
    }

    UIElement SliderRow(double min, double max, double value, double step, string unit, Action<double> changed)
    {
        string Fmt(double v) => v.ToString(step < 0.1 ? "0.00" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + unit;
        var label = T(Fmt(value), 12, secondary);
        label.Width = 50; label.TextAlignment = TextAlignment.Right; label.VerticalAlignment = VerticalAlignment.Center;
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, Width = 140, TickFrequency = step, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        slider.ValueChanged += (_, e) => { label.Text = Fmt(e.NewValue); changed(e.NewValue); };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(slider);
        row.Children.Add(label);
        return row;
    }

    UIElement StatusDot(bool ok, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = B(ok ? "#34D399" : "#F87171"), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(T(text, 12, ok ? B("#34D399") : B("#F87171"), FontWeights.Medium));
        return row;
    }

    // ---------- pages ----------

    UIElement GeneralPage()
    {
        var page = NewPage("How Clicky greets you, looks and listens.");
        page.Children.Add(Section("Profile"));
        page.Children.Add(Card(
            Row("Your name", "Used in the greeting and now and then in conversation.", Box(s.UserName, v => { s.UserName = v; Save(); }))));

        page.Children.Add(Section("Hey Clicky"));
        page.Children.Add(Card(
            Row("Wake word", "Say \"Hey Clicky\" followed by your request, or say it alone and then ask. Clicky ignores everything else. Your microphone is checked on this PC only; nothing is recorded or sent.",
                Toggle(s.WakeWord, on => { s.WakeWord = on; Save(); wakeToggle?.Invoke(on); }))));

        page.Children.Add(Section("Shortcut"));
        page.Children.Add(Card(
            Row("Talk shortcut", "Hold these two keys while you speak.",
                Combo(new[] { "Ctrl+Alt", "Ctrl+Shift", "Alt+Shift" }, s.Hotkey, v => { s.Hotkey = v; Save(); setHotkey(v); }, 130))));

        page.Children.Add(Section("Games"));
        page.Children.Add(Card(
            Row("Pause for games", "When a game or full-screen app is running, Clicky frees its memory and processor so the game runs smoothly, then wakes up when you leave it.",
                Toggle(s.AutoGameMode, on => { s.AutoGameMode = on; Save(); }))));

        page.Children.Add(Section("Startup"));
        page.Children.Add(Card(
            Row("Start with Windows", "Launch Clicky when you sign in. Ollama must be running for answers.",
                Toggle(StartupEnabled(), SetStartup))));
        return page;
    }

    UIElement PcControlPage()
    {
        var page = NewPage("Let Clicky act on this PC when you ask. Everything stays on this PC.");
        page.Children.Add(Section("Control"));
        page.Children.Add(Card(
            Row("Control this PC", "Open apps, run commands, work with files, type and click when you ask.",
                Toggle(s.PcControl, on => { s.PcControl = on; Save(); })),
            Row("Ask before risky actions", "Commands that change things, moving or overwriting files, deleting, force-closing apps.",
                Toggle(s.AskBeforeRisky, on => { s.AskBeforeRisky = on; Save(); }))));

        page.Children.Add(Section("What it can do"));
        page.Children.Add(Card(Stacked("Actions", null, T(
            "• Open apps, websites and folders\n" +
            "• Run PowerShell or command-line commands\n" +
            "• Find, read, create, copy, move and delete files (deletes go to the Recycle Bin)\n" +
            "• Close apps, set the volume, mute\n" +
            "• Type text, press keys, and click things on the screen", 12, secondary))));

        page.Children.Add(Section("Try saying"));
        page.Children.Add(Card(Stacked("Examples", null, T(
            "\"Open Chrome\"   \"Run ipconfig\"   \"Create a folder called Projects on my desktop\"\n" +
            "\"Find my resume file\"   \"Set the volume to 30\"   \"Close Notepad\"   \"Search for Blender tutorials\"", 12, secondary))));

        var note = T("Clicky acts with your normal Windows rights. If something needs administrator approval, Windows will ask you as usual, and Clicky won't try to get around it.", 12, tertiary);
        note.Margin = new Thickness(4, 14, 0, 0);
        page.Children.Add(note);
        return page;
    }

    UIElement ModelPage()
    {
        var page = NewPage("Run the AI on this PC, or switch to an online API.");

        // Engine: local (Ollama) or an OpenAI-compatible API.
        var engineCombo = Combo(new[] { "Built-in AI", "Ollama", "API" }, s.IsBuiltin ? "Built-in AI" : s.Provider == "api" ? "API" : "Ollama",
            v => { var p = v == "API" ? "api" : v == "Ollama" ? "local" : "builtin"; if (p != s.Provider) _ = OllamaServer.SetProviderAsync(s, p, _ => { }); }, 150);
        var keyBox = new PasswordBox { Width = 200, MinHeight = 32, Padding = new Thickness(8, 6, 8, 6), VerticalContentAlignment = VerticalAlignment.Center, Password = s.ApiKey };
        keyBox.PasswordChanged += (_, _) => { s.ApiKey = keyBox.Password; Save(); };
        var apiResult = T("", 11.5, tertiary);
        apiResult.Margin = new Thickness(10, 0, 0, 0);
        apiResult.VerticalAlignment = VerticalAlignment.Center;
        var apiTest = new StackPanel { Orientation = Orientation.Horizontal };
        apiTest.Children.Add(Btn("Test API", async () =>
        {
            apiResult.Foreground = tertiary; apiResult.Text = "Testing...";
            try
            {
                var probe = new System.Text.Json.Nodes.JsonObject
                {
                    ["messages"] = new System.Text.Json.Nodes.JsonArray { new System.Text.Json.Nodes.JsonObject { ["role"] = "user", ["content"] = "Reply with the single word: ok" } },
                    ["options"] = new System.Text.Json.Nodes.JsonObject { ["num_predict"] = 8 }
                };
                using var req = ApiChat.BuildRequest(s, probe, false);
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                using var resp = await http.SendAsync(req);
                var json = await resp.Content.ReadAsStringAsync();
                if (resp.IsSuccessStatusCode) { apiResult.Text = "Works"; apiResult.Foreground = B("#34D399"); }
                else { apiResult.Text = ApiChat.ErrorText((int)resp.StatusCode, json); apiResult.Foreground = B("#F87171"); }
            }
            catch (Exception ex) { apiResult.Text = ex.Message; apiResult.Foreground = B("#F87171"); }
        }));
        apiTest.Children.Add(apiResult);

        page.Children.Add(Section("AI engine"));
        page.Children.Add(Card(Row("Use", "Local AI runs on this PC. API sends your questions to an online service.", engineCombo)));
        page.Children.Add(Section("API"));
        page.Children.Add(Card(
            Row("API address", "Any OpenAI-compatible service. NVIDIA by default.", Box(s.ApiBaseUrl, v => { s.ApiBaseUrl = v.Trim(); Save(); }, 230)),
            Row("Model name", "For example deepseek-ai/deepseek-v4.1-flash.", Box(s.ApiModel, v => { s.ApiModel = v.Trim(); Save(); }, 230)),
            Row("API key", "Stored encrypted on this PC, only readable by your Windows account.", keyBox),
            Row("Model can see images", "Turn on only for vision models, so Clicky can send screenshots.", Toggle(s.ApiVision, on => { s.ApiVision = on; Save(); })),
            Row("Connection", null, apiTest)));

        var modelCombo = Combo(new[] { s.Model }, s.Model, v => { s.Model = v; Save(); }, 200);
        var testResult = T("", 11.5, tertiary);
        testResult.Margin = new Thickness(10, 0, 0, 0);
        testResult.VerticalAlignment = VerticalAlignment.Center;

        async Task LoadModels()
        {
            try
            {
                var json = await Http.GetStringAsync(s.OllamaUrl.TrimEnd('/') + "/api/tags");
                using var doc = JsonDocument.Parse(json);
                var names = doc.RootElement.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("name").GetString() ?? "").Where(n => n.Length > 0).ToList();
                modelCombo.Items.Clear();
                foreach (var n in names) modelCombo.Items.Add(n);
                if (!names.Contains(s.Model)) modelCombo.Items.Insert(0, s.Model);
                modelCombo.SelectedItem = s.Model;
                testResult.Text = $"Connected, {names.Count} model(s)";
                testResult.Foreground = B("#34D399");
            }
            catch
            {
                testResult.Text = "Can't reach Ollama";
                testResult.Foreground = B("#F87171");
            }
        }
        _ = LoadModels();

        var testRow = new StackPanel { Orientation = Orientation.Horizontal };
        testRow.Children.Add(Btn("Test connection", () => _ = LoadModels()));
        testRow.Children.Add(testResult);

        page.Children.Add(Section("Local AI model"));
        page.Children.Add(Card(
            Row("Model", "Pick any vision model you have in Ollama.", modelCombo),
            Row("Ollama address", "Where Ollama is listening.", Box(s.OllamaUrl, v => { s.OllamaUrl = v.Trim(); Save(); }, 200)),
            Row("Connection", null, testRow)));

        page.Children.Add(Section("Behavior"));
        page.Children.Add(Card(
            Row("Creativity", "Lower is steadier, higher is more playful.", SliderRow(0, 1.2, s.Temperature, 0.05, "", v => { s.Temperature = v; Save(); })),
            Row("Answer length", "How much Clicky says before stopping.",
                Combo(new[] { "Short", "Normal", "Long" }, s.MaxTokens <= 140 ? "Short" : s.MaxTokens >= 350 ? "Long" : "Normal",
                    v => { s.MaxTokens = v == "Short" ? 120 : v == "Long" ? 400 : 220; Save(); }, 130)),
            Row("Deep thinking", "Reasons before answering. Smarter but slower.", Toggle(s.Thinking, on => { s.Thinking = on; Save(); }))));

        var personality = new TextBox
        {
            Text = s.ExtraInstructions, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80, MaxHeight = 150,
            Padding = new Thickness(8, 6, 8, 6), VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        personality.TextChanged += (_, _) => { s.ExtraInstructions = personality.Text; Save(); };
        var clear = Btn("Clear", () => personality.Text = "");
        clear.HorizontalAlignment = HorizontalAlignment.Left;
        clear.Margin = new Thickness(0, 8, 0, 0);
        var host = new StackPanel();
        host.Children.Add(personality);
        host.Children.Add(clear);

        page.Children.Add(Section("Personality"));
        page.Children.Add(Card(
            Stacked("Extra instructions", "Added to Clicky's personality. For example: \"Explain things like I'm a beginner\".", host)));
        return page;
    }

    UIElement VoicePage()
    {
        var page = NewPage("How Clicky sounds and how it hears you.");

        page.Children.Add(Section("Clicky's voice"));
        var voiceRow = new StackPanel { Orientation = Orientation.Horizontal };
        voiceRow.Children.Add(Combo(PiperTts.Voices(), s.Voice, v => { s.Voice = v; Save(); companion.SetVoice(v); }, 160));
        var preview = Btn("Preview", () => companion.Preview("Hey, it's me, Clicky. How does this voice sound to you?"));
        preview.Margin = new Thickness(8, 0, 0, 0);
        voiceRow.Children.Add(preview);
        page.Children.Add(Card(
            Row("Speak answers", "Turn off to read answers instead.", Toggle(s.Speak, on => { s.Speak = on; Save(); })),
            Row("Voice", "Neural voices that run on your PC.", voiceRow),
            Row("Speed", "How fast Clicky talks.", SliderRow(0.7, 1.5, s.SpeechSpeed, 0.05, "x", v => { s.SpeechSpeed = v; Save(); })),
            Row("Volume", null, SliderRow(0, 1, s.Volume, 0.05, "", v => { s.Volume = v; Save(); }))));

        page.Children.Add(Section("More voices"));
        page.Children.Add(Card(
            Row("Voices folder", "Drop another Piper voice (.onnx and .json) here, then reopen this page.",
                Btn("Open folder", () => OpenFolder(Path.Combine(Settings.Folder, "piper", "voices"))))));

        page.Children.Add(Section("Listening"));
        var mics = new List<string>();
        for (int i = 0; i < WaveInEvent.DeviceCount; i++) mics.Add($"{i}: {WaveInEvent.GetCapabilities(i).ProductName}");
        string? currentMic = mics.FirstOrDefault(m => m.StartsWith(s.MicDevice + ":")) ?? mics.FirstOrDefault();
        var languages = new Dictionary<string, string> { ["English"] = "en", ["Hindi"] = "hi", ["Auto-detect"] = "auto" };
        string currentLang = languages.FirstOrDefault(l => l.Value == s.Language).Key ?? "English";
        page.Children.Add(Card(
            Row("Microphone", "Which microphone to listen with.", Combo(mics, currentMic, v => { s.MicDevice = int.Parse(v.Split(':')[0]); Save(); }, 200)),
            Row("Language", "The language you speak to Clicky.", Combo(languages.Keys, currentLang, v => { s.Language = languages[v]; Save(); restartWhisper(s.Language); }, 130)),
            Row("Speech model", "Offline, through OpenWhispr's Whisper.", T(WhisperServer.ModelPath != null ? Path.GetFileName(WhisperServer.ModelPath) : "Windows speech", 12, secondary))));
        return page;
    }

    UIElement AppearancePage()
    {
        var page = NewPage("The look of the cursor buddy and the notch.");
        void Apply() { Save(); overlay.ApplySettings(s); }

        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var hex in new[] { "#FF3B3B", "#3B82F6", "#34D399", "#A78BFA", "#F59E0B", "#F4F8F9" })
        {
            var dot = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = B(hex), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand,
                BorderThickness = new Thickness(2), BorderBrush = string.Equals(s.BuddyColor, hex, StringComparison.OrdinalIgnoreCase) ? Brushes.White : Brushes.Transparent
            };
            var chosen = hex;
            dot.MouseLeftButtonUp += (_, _) =>
            {
                s.BuddyColor = chosen;
                foreach (Border d in swatches.Children) d.BorderBrush = ReferenceEquals(d, dot) ? Brushes.White : Brushes.Transparent;
                Apply();
            };
            swatches.Children.Add(dot);
        }

        page.Children.Add(Section("Cursor buddy"));
        page.Children.Add(Card(
            Row("Show the buddy", "The little shape that follows your cursor and points at things.", Toggle(s.BuddyVisible, on => { s.BuddyVisible = on; Apply(); })),
            Row("Size", null, SliderRow(0.5, 2.0, s.BuddySize, 0.1, "x", v => { s.BuddySize = v; Apply(); })),
            Row("Color", null, swatches),
            Row("Stay on a target", "How long it hovers on something it points at.", SliderRow(1, 8, s.PointerSeconds, 0.5, " s", v => { s.PointerSeconds = v; Apply(); }))));

        page.Children.Add(Section("Notch"));
        page.Children.Add(Card(
            Row("Panel size", "Back to the automatic size after you've resized it.", Btn("Reset size", resetNotch))));
        return page;
    }

    UIElement PrivacyPage()
    {
        var page = NewPage("Everything runs on this PC. Nothing is sent to the internet.");

        var ollamaHost = new ContentControl { Content = StatusDot(false, "Checking...") };
        _ = Task.Run(async () =>
        {
            bool ok;
            try { await Http.GetStringAsync(s.OllamaUrl.TrimEnd('/') + "/api/tags"); ok = true; } catch { ok = false; }
            await ollamaHost.Dispatcher.InvokeAsync(() => ollamaHost.Content = StatusDot(ok, ok ? "Running" : "Not reachable"));
        });

        bool piperOk = PiperTts.Voices().Length > 0;
        page.Children.Add(Section("Health"));
        page.Children.Add(Card(
            Row("Microphone", null, StatusDot(WaveInEvent.DeviceCount > 0, WaveInEvent.DeviceCount > 0 ? "Found" : "None found")),
            Row("Speech recognition", null, StatusDot(WhisperServer.Available, WhisperServer.Available ? "Whisper running" : "Whisper not running")),
            Row("Voice", null, StatusDot(piperOk, piperOk ? "Piper ready" : "No Piper voice")),
            Row("AI model (Ollama)", null, ollamaHost)));

        page.Children.Add(Section("Screen"));
        page.Children.Add(Card(
            Row("Look at all screens", "Turn off to see only the screen your cursor is on. Screenshots are only taken when you ask.",
                Toggle(s.AllScreens, on => { s.AllScreens = on; Save(); }))));

        page.Children.Add(Section("Logs and data"));
        page.Children.Add(Card(
            Row("Keep a debug log", "Recent questions and what Clicky did, stored only on this PC.", Toggle(s.DebugLog, on => { s.DebugLog = on; Save(); })),
            Row("Log file", null, new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    Btn("Open folder", () => OpenFolder(Settings.Folder)),
                    new Border { Width = 6 },
                    Btn("Clear", () => { try { File.WriteAllText(Companion.LogFile, ""); } catch { } })
                }
            }),
            Row("Reset everything", "Puts all settings back to their defaults. Restart Clicky afterwards.",
                Btn("Reset", () =>
                {
                    if (MessageBox.Show("Reset all Clicky settings to their defaults?", "Reset settings", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                    try { File.Delete(Path.Combine(Settings.Folder, "settings.json")); } catch { }
                    MessageBox.Show("Settings were reset. Please restart Clicky.", "Reset settings");
                }))));
        return page;
    }

    UIElement AboutPage()
    {
        var page = NewPage("Clicky Local, a private AI buddy that lives on your PC.");
        page.Children.Add(Section("This build"));
        page.Children.Add(Card(
            Row("Version", null, T("1.0 (local build)", 12.5, secondary)),
            Row("AI model", null, T(s.Model, 12.5, secondary)),
            Row("Voice", null, T(s.Voice, 12.5, secondary)),
            Row("Speech recognition", null, T(WhisperServer.ModelPath != null ? Path.GetFileName(WhisperServer.ModelPath) : "Windows speech", 12.5, secondary)),
            Row("Settings folder", null, Btn("Open", () => OpenFolder(Settings.Folder)))));
        var note = T("Clicky Local runs entirely on this PC: Ollama for thinking, Whisper for listening and Piper for speaking. No accounts, no servers, no uploads.", 12, tertiary);
        note.Margin = new Thickness(4, 14, 0, 0);
        page.Children.Add(note);
        return page;
    }

    // ---------- helpers ----------

    static void OpenFolder(string path)
    {
        try { Directory.CreateDirectory(path); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch { }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static bool StartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("ClickyLocal") != null;
    }

    static void SetStartup(bool on)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, true);
        if (key == null) return;
        if (on) key.SetValue("ClickyLocal", "\"" + Environment.ProcessPath + "\"");
        else key.DeleteValue("ClickyLocal", false);
    }
}
