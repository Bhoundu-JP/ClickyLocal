using System.Collections.Generic;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ClickyLocal;

// A black pill at the top-centre of the screen that opens, on hover, into a small resizable dashboard.
// The window itself never changes size; only the pill/panel inside it animates, which keeps the motion smooth.
public sealed class NotchWindow : Window
{
    const double WinW = 1100, WinH = 700;
    const double DefaultW = 640, MinW = 420, MaxW = 1040, MinH = 130, MaxH = 650;
    const double PillW = 84, PillH = 12, AnimMs = 360, SettingsH = 560;

    static readonly FontFamily UiFont = new("Segoe UI Variable Display, Segoe UI");
    static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    readonly Companion companion;
    Border pauseButton = null!;
    Border gameButton = null!;
    Ellipse glowEllipse = null!;
    StackPanel waveRow = null!;
    readonly List<Border> waveDots = new();
    readonly double[] waveLevels = new double[32];
    bool sessionOn;

    // A conversation with Clicky is open ("Hey Clicky" was said). Only the notch reacts: a bright purple studio-light glow that pulses with your voice.
    DropShadowEffect? studioLight;
    System.Windows.Media.Effects.Effect? normalShellEffect;
    public void SetSession(bool on) => Dispatcher.Invoke(() =>
    {
        sessionOn = on;
        if (on)
        {
            glowEllipse.Width = 300; glowEllipse.Height = 100;
            glowEllipse.Margin = new Thickness(0, -52, 0, 0);
            glowEllipse.Fill = new RadialGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Color.FromArgb(0xFF, 0xD8, 0xA8, 0xFF), 0.0),
                    new GradientStop(Color.FromArgb(0xC0, 0xA8, 0x55, 0xF7), 0.35),
                    new GradientStop(Color.FromArgb(0x00, 0x7C, 0x3A, 0xED), 1.0)
                });
            glowEllipse.RenderTransformOrigin = new Point(0.5, 0.5);
            glowEllipse.RenderTransform = new ScaleTransform(1, 1);
            normalShellEffect ??= shell.Effect;
            studioLight = new DropShadowEffect { Color = Color.FromRgb(0xB8, 0x6B, 0xFF), BlurRadius = 20, ShadowDepth = 0, Opacity = 0.85 };
            shell.Effect = studioLight;
        }
        else
        {
            glowEllipse.Width = 260; glowEllipse.Height = 80;
            glowEllipse.Margin = new Thickness(0, -46, 0, 0);
            glowEllipse.Fill = new RadialGradientBrush(Color.FromArgb(0x90, 0x7C, 0x3A, 0xED), Color.FromArgb(0x00, 0x7C, 0x3A, 0xED));
            glowEllipse.Opacity = 1;
            glowEllipse.RenderTransform = Transform.Identity;
            shell.Effect = normalShellEffect;
            studioLight = null;
        }
    });

    // Called about 20 times a second with the microphone loudness while a conversation is open.
    public void PushLevel(double rms) => Dispatcher.BeginInvoke(() =>
    {
        if (!sessionOn || studioLight == null) return;
        double v = Math.Clamp(Math.Sqrt(rms / 0.04), 0, 1);
        double breathe = 0.5 + 0.5 * Math.Sin(DateTime.UtcNow.TimeOfDay.TotalSeconds * 2.2); // slow idle pulse, like a studio light
        double level = Math.Max(v, 0.25 * breathe);
        glowEllipse.Opacity = 0.5 + 0.4 * level;
        if (glowEllipse.RenderTransform is ScaleTransform st) { st.ScaleX = 1 + 0.08 * level; st.ScaleY = 1 + 0.12 * level; }
        studioLight.BlurRadius = 16 + 18 * level;
        studioLight.Opacity = 0.65 + 0.3 * level;
    }, System.Windows.Threading.DispatcherPriority.Background);

    void PaintWave()
    {
        for (int i = 0; i < waveDots.Count; i++)
        {
            double v = waveLevels[i];
            waveDots[i].Height = 5 + v * 30;
            waveDots[i].Background = v > 0.12 ? B("#46F0C4") : B("#5E7378");
        }
    }
    public Action<bool>? GameToggle;
    bool gameOn;
    // Called when game mode changes (by the button, the tray menu or auto-detection) so the button shows the truth.
    public void SetGameIndicator(bool on) => Dispatcher.BeginInvoke(() =>
    {
        gameOn = on;
        if (gameButton != null) gameButton.Background = on ? B("#2E8B57") : B("#1C2A2D");
        if (gameButton != null) gameButton.ToolTip = on ? "Game mode is ON (Clicky is resting). Click to turn off." : "Game mode is OFF. Click to turn on.";
    });
    readonly Settings settings;
    readonly Border shell;
    readonly Border texture;
    readonly Border wash;
    readonly Grid content;
    readonly TextBlock title;
    readonly TextBlock body;
    readonly ScrollViewer bodyScroll;
    readonly StackPanel voiceView;
    readonly Grid chatView;
    readonly Grid bottomBar;
    readonly StackPanel chatLog = new();
    readonly ScrollViewer chatScroll;
    readonly TextBox input;
    readonly TextBlock placeholder;
    readonly Border voiceTab;
    readonly Border chatTab;
    readonly Ellipse ring;
    readonly FrameworkElement[] grips;
    readonly Grid topBar;
    readonly Grid settingsView;
    readonly TextBlock settingsTitle;
    readonly ScrollViewer settingsHost = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly SettingsPages pages;
    readonly Grid confirmView;
    readonly TextBlock confirmDetail;
    TaskCompletionSource<bool>? confirmTcs;
    readonly DispatcherTimer collapseTimer;
    bool settingsMode;
    TextBlock pillText = null!;
    Border engineMenu = null!;
    // True while an answer is on screen: the panel then stays open until the user clicks somewhere else.
    bool pinned;
    Native.HookProc? mouseProc;
    IntPtr mouseHook = IntPtr.Zero;
    int currentPage = -1;
    bool listening, chatMode, expanded, resizing, animating, animExpanding;
    double customW, customH;
    double animFromW, animFromH, animFromR, animFromOpacity, animToW, animToH, animToR;
    DateTime animStart;

    public event Action? TalkStart;
    public event Action? TalkStop;

    static SolidColorBrush B(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
    static double CenterLeft(double width) => (SystemParameters.PrimaryScreenWidth - width) / 2;

    static LinearGradientBrush Gradient(string from, string to, double angle = 0) =>
        new(((SolidColorBrush)new BrushConverter().ConvertFromString(from)!).Color, ((SolidColorBrush)new BrushConverter().ConvertFromString(to)!).Color, angle);

    // 8x8 weave tile: alternating squares lit from the top or from the left, like twill carbon fibre.
    static Brush CarbonFiber()
    {
        static Brush Lit(double angle) => new LinearGradientBrush(Color.FromRgb(0x2B, 0x34, 0x37), Color.FromRgb(0x0A, 0x0E, 0x0F), angle);
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(B("#0A0E0F"), null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        g.Children.Add(new GeometryDrawing(Lit(90), null, new RectangleGeometry(new Rect(0, 0, 4, 4))));
        g.Children.Add(new GeometryDrawing(Lit(0), null, new RectangleGeometry(new Rect(4, 0, 4, 4))));
        g.Children.Add(new GeometryDrawing(Lit(0), null, new RectangleGeometry(new Rect(0, 4, 4, 4))));
        g.Children.Add(new GeometryDrawing(Lit(90), null, new RectangleGeometry(new Rect(4, 4, 4, 4))));
        var brush = new DrawingBrush(g)
        {
            TileMode = TileMode.Tile,
            Viewbox = new Rect(0, 0, 8, 8), ViewboxUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, 8, 8), ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    static Border Pill(string text, string glyph, Brush bg, Brush fg, Color? glow, Action click)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 14, Foreground = fg, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = text, FontFamily = UiFont, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
        var b = new Border { Background = bg, CornerRadius = new CornerRadius(18), Padding = new Thickness(16, 8, 16, 8), Child = row, Cursor = Cursors.Hand };
        if (glow is Color g) b.Effect = new DropShadowEffect { Color = g, BlurRadius = 18, ShadowDepth = 0, Opacity = 0.65 };
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    static Border Circle(UIElement child, Brush bg, double size, Action click)
    {
        var b = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = bg, Cursor = Cursors.Hand, Child = child };
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    static TextBlock Glyph(string g, Brush fg, double size = 15) =>
        new() { Text = g, FontFamily = IconFont, FontSize = size, Foreground = fg, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public NotchWindow(Companion c, Settings s, SettingsPages settingsPages)
    {
        companion = c; settings = s; pages = settingsPages;
        customW = s.PanelWidth; customH = s.PanelHeight;
        ThemeMode = ThemeMode.Dark;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        Width = WinW; Height = WinH; Top = 0; Left = CenterLeft(WinW);

        var white = B("#F4F8F9");
        var dim = B("#9FB2B6");
        var darkCircle = B("#1D292C");

        var glow = glowEllipse = new Ellipse
        {
            Width = 260, Height = 80,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -46, 0, 0), IsHitTestVisible = false,
            Fill = new RadialGradientBrush(Color.FromArgb(0x90, 0x7C, 0x3A, 0xED), Color.FromArgb(0x00, 0x7C, 0x3A, 0xED))
        };
        // Almost-invisible strip that makes the area around the pill hoverable.
        var hoverZone = new Border
        {
            Width = 260, Height = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
        };

        // Top bar: mode tabs on the left, model pill and settings on the right.
        voiceTab = Circle(Glyph("", white), Brushes.Transparent, 36, () => SetMode(false));
        chatTab = Circle(Glyph("", white), Brushes.Transparent, 36, () => SetMode(true));
        var tabs = new Border
        {
            Background = darkCircle, CornerRadius = new CornerRadius(22), Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { voiceTab, chatTab } }
        };
        var modelPill = Pill(settings.EngineLabel, "", Gradient("#E6F2FF", "#8EC2FF"), B("#0B3A78"), Color.FromRgb(0x6B, 0xB6, 0xFF), ToggleEngineMenu);
        pillText = (TextBlock)((StackPanel)modelPill.Child).Children[1];
        OllamaServer.EngineChanged += () => Dispatcher.BeginInvoke(() => pillText.Text = settings.EngineLabel);
        modelPill.Margin = new Thickness(0, 0, 10, 0);
        modelPill.VerticalAlignment = VerticalAlignment.Center;
        var gear = Circle(Glyph("", white), darkCircle, 38, ShowSettings);
        var topRight = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        topRight.Children.Add(modelPill);
        topRight.Children.Add(gear);
        topBar = new Grid();
        topBar.Children.Add(tabs);
        topBar.Children.Add(topRight);

        // Voice view: greeting and the latest status or answer.
        title = new TextBlock { FontFamily = UiFont, FontSize = 27, FontWeight = FontWeights.Bold, Foreground = white, HorizontalAlignment = HorizontalAlignment.Center };
        body = new TextBlock
        {
            FontFamily = UiFont, FontSize = 14.5, Foreground = B("#DCE7E9"), TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, MaxWidth = 540, Margin = new Thickness(0, 6, 0, 0),
            Text = $"Hold {s.HotkeyLabel} and ask about your screen."
        };
        // The panel grows to fit the whole answer; only an answer taller than the biggest panel scrolls.
        bodyScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = MaxH - 215, Content = body
        };
        voiceView = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10, 0, 10) };
        waveRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 38, Margin = new Thickness(0, 0, 0, 8), Visibility = Visibility.Collapsed };
        for (int i = 0; i < waveLevels.Length; i++)
        {
            var dot = new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(2.5), Background = B("#5E7378"), Margin = new Thickness(2, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
            waveDots.Add(dot); waveRow.Children.Add(dot);
        }
        voiceView.Children.Add(waveRow);
        voiceView.Children.Add(title);
        voiceView.Children.Add(bodyScroll);

        // Chat view: running conversation plus a typing box.
        chatScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = chatLog };
        input = new TextBox
        {
            Template = PlainTextBox(), Background = Brushes.Transparent, Foreground = white, CaretBrush = white, BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 10, 14, 10), FontSize = 14, FontFamily = UiFont
        };
        placeholder = new TextBlock
        {
            Text = "Ask about your screen...", Foreground = B("#6F8387"), FontSize = 14, FontFamily = UiFont,
            IsHitTestVisible = false, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
        };
        var inputHost = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        inputHost.Children.Add(new Border { CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x1D, 0x29, 0x2C)), Child = input });
        inputHost.Children.Add(placeholder);
        chatView = new Grid { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
        chatView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        chatView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(chatScroll, 0); Grid.SetRow(inputHost, 1);
        chatView.Children.Add(chatScroll);
        chatView.Children.Add(inputHost);

        // Bottom bar: speak toggle and tap-to-talk ring on the left, chat shortcut on the right.
        var speakPill = Pill(settings.Speak ? "Speak: on" : "Speak: off", "", Gradient("#E9FBEF", "#B8EFCD"), B("#14442C"), Color.FromRgb(0x8A, 0xE8, 0xB0), () => { });
        var speakLabel = (TextBlock)((StackPanel)speakPill.Child).Children[1];
        speakPill.MouseLeftButtonUp += (_, _) =>
        {
            settings.Speak = !settings.Speak;
            settings.Save();
            speakLabel.Text = settings.Speak ? "Speak: on" : "Speak: off";
        };
        ring = new Ellipse { Width = 16, Height = 16, Stroke = white, StrokeThickness = 3.5 };
        var ringButton = Circle(ring, darkCircle, 38, () => { if (listening) TalkStop?.Invoke(); else TalkStart?.Invoke(); });
        ringButton.Margin = new Thickness(10, 0, 0, 0);
        var chatPill = Pill("Chat", "", B("#1C3A3D"), white, null, () => SetMode(true));
        chatPill.HorizontalAlignment = HorizontalAlignment.Right;
        var bottomLeft = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        bottomLeft.Children.Add(speakPill);
        bottomLeft.Children.Add(ringButton);
        var pauseGlyph = Glyph("", white, 14);
        pauseButton = Circle(pauseGlyph, darkCircle, 38, () =>
        {
            bool nowPaused = companion.TogglePause();
            pauseGlyph.Text = nowPaused ? "" : "";
        });
        pauseButton.Margin = new Thickness(8, 0, 0, 0);
        pauseButton.ToolTip = "Pause / resume Clicky's voice";
        pauseButton.Tag = pauseGlyph;
        pauseButton.Visibility = Visibility.Collapsed;
        var pauseTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        pauseTimer.Tick += (_, _) =>
        {
            bool show = companion.IsSpeaking || companion.IsPaused;
            pauseButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            pauseGlyph.Text = companion.IsPaused ? "" : "";
        };
        pauseTimer.Start();
        bottomLeft.Children.Add(pauseButton);
        gameButton = Circle(Glyph("", white, 16), darkCircle, 38, () => { gameOn = !gameOn; GameToggle?.Invoke(gameOn); SetGameIndicator(gameOn); });
        gameButton.Margin = new Thickness(8, 0, 0, 0);
        gameButton.ToolTip = "Game mode is OFF. Click to turn on.";
        bottomLeft.Children.Add(gameButton);
        bottomBar = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        bottomBar.Children.Add(bottomLeft);
        bottomBar.Children.Add(chatPill);

        // Settings view: a back button and title, then the section list or one settings page, all inside the notch.
        settingsTitle = new TextBlock
        {
            Text = "Settings", FontFamily = UiFont, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = white,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0)
        };
        var backButton = Circle(Glyph("", white, 13), darkCircle, 34, SettingsBack);
        var settingsHeader = new StackPanel { Orientation = Orientation.Horizontal };
        settingsHeader.Children.Add(backButton);
        settingsHeader.Children.Add(settingsTitle);
        settingsHost.Margin = new Thickness(0, 12, 0, 0);
        settingsView = new Grid { Visibility = Visibility.Collapsed };
        settingsView.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        settingsView.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(settingsHost, 1);
        settingsView.Children.Add(settingsHeader);
        settingsView.Children.Add(settingsHost);

        // Confirm view: asks before a risky action and waits for Allow or Deny.
        var confirmTitle = new TextBlock
        {
            Text = "Clicky wants to do this", FontFamily = UiFont, FontSize = 18, FontWeight = FontWeights.SemiBold,
            Foreground = white, HorizontalAlignment = HorizontalAlignment.Center
        };
        confirmDetail = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, Foreground = B("#DCE7E9"),
            TextWrapping = TextWrapping.Wrap, MaxHeight = 140, Margin = new Thickness(0, 12, 0, 18)
        };
        var allow = Pill("Allow", "", Gradient("#E9FBEF", "#B8EFCD"), B("#14442C"), Color.FromRgb(0x8A, 0xE8, 0xB0), () => ResolveConfirm(true));
        var deny = Pill("Deny", "", B("#3A1F22"), B("#FFB4B4"), null, () => ResolveConfirm(false));
        deny.Margin = new Thickness(12, 0, 0, 0);
        var confirmButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        confirmButtons.Children.Add(allow);
        confirmButtons.Children.Add(deny);
        var confirmStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        confirmStack.Children.Add(confirmTitle);
        confirmStack.Children.Add(confirmDetail);
        confirmStack.Children.Add(confirmButtons);
        confirmView = new Grid { Visibility = Visibility.Collapsed };
        confirmView.Children.Add(confirmStack);

        content = new Grid { Margin = new Thickness(22, 18, 22, 20), Opacity = 0, IsHitTestVisible = false };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(topBar, 0);
        Grid.SetRow(voiceView, 1); Grid.SetRow(chatView, 1);
        Grid.SetRow(bottomBar, 2);
        content.Children.Add(topBar);
        content.Children.Add(voiceView);
        content.Children.Add(chatView);
        content.Children.Add(bottomBar);
        Grid.SetRow(settingsView, 0);
        Grid.SetRowSpan(settingsView, 3);
        content.Children.Add(settingsView);
        Grid.SetRow(confirmView, 0);
        Grid.SetRowSpan(confirmView, 3);
        content.Children.Add(confirmView);

        // Quick switcher that drops down from the AI pill: Local or API in one or two clicks.
        engineMenu = new Border
        {
            Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 50, 0, 0), MinWidth = 300, Padding = new Thickness(6), CornerRadius = new CornerRadius(14),
            Background = B("#F2101619"), BorderBrush = B("#2E3C3F"), BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 4, Opacity = 0.6 }
        };
        Panel.SetZIndex(engineMenu, 20);
        Grid.SetRowSpan(engineMenu, 3);
        content.Children.Add(engineMenu);

        // Carbon-fibre texture with a soft dark wash so the text stays readable.
        var pillRadius = new CornerRadius(3.2, 3.2, 8, 8);
        texture = new Border { Background = CarbonFiber(), CornerRadius = pillRadius, IsHitTestVisible = false };
        wash = new Border { Background = Gradient("#B0080E10", "#D8070B0C", 90), CornerRadius = pillRadius, IsHitTestVisible = false };

        // Resize handles: the sides resize symmetrically (both edges move together), the bottom grows downward.
        var gLeft = Grip(HorizontalAlignment.Left, VerticalAlignment.Stretch, 9, double.NaN, Cursors.SizeWE, -1, 0);
        var gRight = Grip(HorizontalAlignment.Right, VerticalAlignment.Stretch, 9, double.NaN, Cursors.SizeWE, 1, 0);
        var gBottom = Grip(HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 9, Cursors.SizeNS, 0, 1);
        var gBL = Grip(HorizontalAlignment.Left, VerticalAlignment.Bottom, 16, 16, Cursors.SizeNESW, -1, 1);
        var gBR = Grip(HorizontalAlignment.Right, VerticalAlignment.Bottom, 16, 16, Cursors.SizeNWSE, 1, 1);
        grips = new FrameworkElement[] { gLeft, gRight, gBottom, gBL, gBR };

        var inner = new Grid { ClipToBounds = true };
        inner.Children.Add(texture);
        inner.Children.Add(wash);
        inner.Children.Add(content);
        foreach (var g in grips) inner.Children.Add(g);

        shell = new Border
        {
            Width = PillW, Height = PillH,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            BorderBrush = B("#26302F"), BorderThickness = new Thickness(1, 0, 1, 1),
            CornerRadius = pillRadius,
            Child = inner
        };

        var root = new Grid();
        root.Children.Add(hoverZone);
        root.Children.Add(glow);
        root.Children.Add(shell);
        Content = root;

        SetTabState();

        input.TextChanged += (_, _) => placeholder.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        input.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape) { pinned = false; Keyboard.ClearFocus(); SetExpanded(false); return; }
            if (e.Key != Key.Enter) return;
            var q = input.Text.Trim();
            if (q.Length == 0) return;
            input.Clear();
            await companion.AskAsync(q);
        };
        companion.Exchange += (q, a) => Dispatcher.Invoke(() =>
        {
            AddChat("You", q, dim); AddChat("Clicky", a, white);
            pinned = true;
            collapseTimer?.Stop();
            SetExpanded(true);
        });

        MouseEnter += (_, _) => Expand();
        MouseLeave += (_, _) => ScheduleCollapse(1.2);

        collapseTimer = new DispatcherTimer();
        collapseTimer.Tick += (_, _) =>
        {
            collapseTimer.Stop();
            if (pinned) return;
            if (engineMenu.Visibility == Visibility.Visible) { ScheduleCollapse(3); return; }
            if (IsMouseOver || input.IsKeyboardFocused || listening || resizing || settingsMode || confirmTcs != null) { ScheduleCollapse(1.5); return; }
            SetExpanded(false);
        };

        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
            Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | Native.WS_EX_TOOLWINDOW);

            // Watches clicks anywhere on the PC so a pinned answer can close when the user clicks elsewhere.
            mouseProc = MouseCallback;
            mouseHook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, mouseProc, Native.GetModuleHandle(null), 0);
        };
        Closed += (_, _) => { if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook); };
    }

    IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && pinned)
        {
            int msg = wParam.ToInt32();
            if (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_RBUTTONDOWN || msg == Native.WM_MBUTTONDOWN)
            {
                int x = System.Runtime.InteropServices.Marshal.ReadInt32(lParam);
                int y = System.Runtime.InteropServices.Marshal.ReadInt32(lParam, 4);
                Dispatcher.BeginInvoke(() => OnOutsideClick(x, y));
            }
        }
        return Native.CallNextHookEx(mouseHook, nCode, wParam, lParam);
    }

    void OnOutsideClick(int x, int y)
    {
        if (!pinned) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var topLeft = shell.PointToScreen(new Point(0, 0));
        var rect = new Rect(topLeft.X, topLeft.Y, shell.ActualWidth * dpi.DpiScaleX, shell.ActualHeight * dpi.DpiScaleY);
        if (rect.Contains(x, y)) return;
        pinned = false;
        if (settingsMode || confirmTcs != null) return;
        Keyboard.ClearFocus();
        SetExpanded(false);
    }

    FrameworkElement Grip(HorizontalAlignment ha, VerticalAlignment va, double w, double h, Cursor cursor, int dirX, int dirY)
    {
        var grip = new Border { HorizontalAlignment = ha, VerticalAlignment = va, Background = Brushes.Transparent, Cursor = cursor, Visibility = Visibility.Collapsed };
        if (!double.IsNaN(w)) grip.Width = w;
        if (!double.IsNaN(h)) grip.Height = h;
        Point start = default;
        double w0 = 0, h0 = 0;
        grip.MouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(this);
            w0 = shell.Width; h0 = shell.Height;
            resizing = true;
            StopAnimation();
            grip.CaptureMouse();
            e.Handled = true;
        };
        grip.MouseMove += (_, e) =>
        {
            if (!grip.IsMouseCaptured) return;
            var p = e.GetPosition(this);
            if (dirX != 0) { customW = Math.Clamp(w0 + 2 * dirX * (p.X - start.X), MinW, MaxW); shell.Width = customW; }
            if (dirY != 0) { customH = Math.Clamp(h0 + (p.Y - start.Y), MinH, MaxH); shell.Height = customH; }
        };
        grip.MouseLeftButtonUp += (_, _) =>
        {
            if (!grip.IsMouseCaptured) return;
            grip.ReleaseMouseCapture();
            resizing = false;
            settings.PanelWidth = customW;
            settings.PanelHeight = customH;
            settings.Save();
            // Re-fit after resizing, so a smaller or bigger panel still shows every line of the answer.
            SetExpanded(true);
        };
        return grip;
    }

    // A bare text box template so the chat box keeps this panel's look instead of the theme's.
    static ControlTemplate PlainTextBox() =>
        new(typeof(TextBox)) { VisualTree = new FrameworkElementFactory(typeof(ScrollViewer)) { Name = "PART_ContentHost" } };

    void ToggleEngineMenu()
    {
        if (engineMenu.Visibility == Visibility.Visible) { CloseEngineMenu(); return; }

        var white = B("#F4F8F9");
        var muted = B("#8FA3A7");
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "AI ENGINE", FontFamily = UiFont, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = muted, Margin = new Thickness(10, 6, 10, 4) });

        UIElement Item(string name, string sub, bool active, Action click)
        {
            var dot = new Ellipse { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
                Fill = active ? B("#6BB6FF") : Brushes.Transparent, Stroke = active ? B("#6BB6FF") : B("#5A6B6F"), StrokeThickness = 1.5 };
            var texts = new StackPanel();
            texts.Children.Add(new TextBlock { Text = name, FontFamily = UiFont, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = white });
            texts.Children.Add(new TextBlock { Text = sub, FontFamily = UiFont, FontSize = 11.5, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 250 });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(dot); row.Children.Add(texts);
            var b = new Border { Child = row, Padding = new Thickness(10, 9, 10, 9), CornerRadius = new CornerRadius(10), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            b.MouseEnter += (_, _) => b.Background = new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255));
            b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
            b.MouseLeftButtonUp += (_, _) => click();
            return b;
        }

        stack.Children.Add(Item("Built-in AI", "Qwen2.5-VL · inside Clicky, offline", settings.IsBuiltin, () => PickEngine("builtin")));
        stack.Children.Add(Item("Ollama", $"{settings.Model} · needs Ollama installed", settings.Provider == "local", () => PickEngine("local")));
        stack.Children.Add(Item("API", settings.ApiKey.Length == 0 ? "Tap to add your key" : $"{settings.ApiModel} · online", settings.Provider == "api", () => PickEngine("api")));
        stack.Children.Add(new Border { Height = 1, Background = B("#26343A"), Margin = new Thickness(8, 4, 8, 4) });
        var more = new TextBlock { Text = "More options…", FontFamily = UiFont, FontSize = 12.5, Foreground = muted, Margin = new Thickness(10, 6, 10, 8), Cursor = Cursors.Hand };
        more.MouseLeftButtonUp += (_, _) => { CloseEngineMenu(); OpenEngineSettings(); };
        stack.Children.Add(more);

        engineMenu.Child = stack;
        engineMenu.Visibility = Visibility.Visible;
        SetExpanded(true);
    }

    // Opens the typing box and puts the cursor in it (double-tap Ctrl).
    public void ShowChatInput() => Dispatcher.Invoke(() =>
    {
        if (settingsMode) ExitSettings();
        SetMode(true);
        Activate();
        input.Focus();
        Keyboard.Focus(input);
    });

    void CloseEngineMenu()
    {
        engineMenu.Visibility = Visibility.Collapsed;
        if (expanded) SetExpanded(true);
    }

    void OpenEngineSettings()
    {
        EnterSettings();
        ShowSettingsPage(2);
    }

    async void PickEngine(string provider)
    {
        CloseEngineMenu();
        if (provider == "api" && settings.ApiKey.Length == 0) { OpenEngineSettings(); return; }
        if (settings.Provider == provider) return;
        SetStatus("Switching engine...");
        await OllamaServer.SetProviderAsync(settings, provider, t => Dispatcher.BeginInvoke(() => SetStatus(t)));
        SetStatus("Now using " + settings.EngineLabel + ".");
    }

    UIElement BuildHome()
    {
        var white = B("#F4F8F9");
        var muted = B("#6F8387");
        var list = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        for (int i = 0; i < SettingsPages.Pages.Length; i++)
        {
            int index = i;
            var (name, glyph, blurb) = SettingsPages.Pages[i];
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = Glyph(glyph, B("#9FB2B6"), 17);
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(new TextBlock { Text = name, FontFamily = UiFont, FontSize = 15, FontWeight = FontWeights.Medium, Foreground = white });
            texts.Children.Add(new TextBlock { Text = blurb, FontFamily = UiFont, FontSize = 12, Foreground = muted });
            var chevron = Glyph("", muted, 11);
            Grid.SetColumn(texts, 1); Grid.SetColumn(chevron, 2);
            grid.Children.Add(icon); grid.Children.Add(texts); grid.Children.Add(chevron);
            var row = new Border { Child = grid, Padding = new Thickness(12), CornerRadius = new CornerRadius(12), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            row.MouseEnter += (_, _) => row.Background = new SolidColorBrush(Color.FromArgb(0x14, 255, 255, 255));
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, _) => ShowSettingsPage(index);
            list.Children.Add(row);
        }
        return list;
    }

    void ShowSettingsHome()
    {
        currentPage = -1;
        settingsTitle.Text = "Settings";
        settingsHost.Content = BuildHome();
        settingsHost.ScrollToTop();
    }

    void ShowSettingsPage(int index)
    {
        currentPage = index;
        settingsTitle.Text = SettingsPages.Pages[index].name;
        settingsHost.Content = pages.Build(index);
        settingsHost.ScrollToTop();
    }

    void SettingsBack()
    {
        if (currentPage >= 0) ShowSettingsHome();
        else ExitSettings();
    }

    void EnterSettings()
    {
        settingsMode = true;
        topBar.Visibility = Visibility.Collapsed;
        voiceView.Visibility = Visibility.Collapsed;
        chatView.Visibility = Visibility.Collapsed;
        bottomBar.Visibility = Visibility.Collapsed;
        settingsView.Visibility = Visibility.Visible;
        ShowSettingsHome();
        SetExpanded(true);
    }

    void ExitSettings()
    {
        settingsMode = false;
        settingsView.Visibility = Visibility.Collapsed;
        topBar.Visibility = Visibility.Visible;
        SetMode(chatMode);
    }

    public void ShowSettings() => Dispatcher.Invoke(EnterSettings);

    // For voice approval: is the panel waiting, and answer it.
    public bool Confirming => confirmTcs != null;
    public void Answer(bool allowed) => Dispatcher.BeginInvoke(() => ResolveConfirm(allowed));

    // Shows an Allow / Deny panel in the notch and waits (up to a minute) for the answer.
    public Task<bool> ConfirmAsync(string what)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Invoke(() =>
        {
            confirmTcs?.TrySetResult(false);
            confirmTcs = tcs;
            confirmDetail.Text = what;
            settingsMode = false;
            settingsView.Visibility = Visibility.Collapsed;
            topBar.Visibility = Visibility.Collapsed;
            voiceView.Visibility = Visibility.Collapsed;
            chatView.Visibility = Visibility.Collapsed;
            bottomBar.Visibility = Visibility.Collapsed;
            confirmView.Visibility = Visibility.Visible;
            SetExpanded(true);
        });
        _ = Task.Delay(60000).ContinueWith(_ => Dispatcher.Invoke(() => { if (ReferenceEquals(confirmTcs, tcs)) ResolveConfirm(false); }));
        return tcs.Task;
    }

    void ResolveConfirm(bool allowed)
    {
        var tcs = confirmTcs;
        if (tcs == null) return;
        confirmTcs = null;
        confirmView.Visibility = Visibility.Collapsed;
        topBar.Visibility = Visibility.Visible;
        SetMode(chatMode);
        tcs.TrySetResult(allowed);
    }

    void AddChat(string who, string text, Brush fg)
    {
        chatLog.Children.Add(new TextBlock
        {
            Text = who + ": " + text, Foreground = fg, FontSize = 13.5, FontFamily = UiFont,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6)
        });
        chatScroll.ScrollToEnd();
    }

    void SetTabState()
    {
        var active = B("#CFD9DB");
        var dark = B("#0E1A1C");
        var light = B("#F4F8F9");
        voiceTab.Background = chatMode ? Brushes.Transparent : active;
        chatTab.Background = chatMode ? active : Brushes.Transparent;
        ((TextBlock)voiceTab.Child).Foreground = chatMode ? light : dark;
        ((TextBlock)chatTab.Child).Foreground = chatMode ? dark : light;
    }

    void SetMode(bool chat)
    {
        chatMode = chat;
        voiceView.Visibility = chat ? Visibility.Collapsed : Visibility.Visible;
        bottomBar.Visibility = chat ? Visibility.Collapsed : Visibility.Visible;
        chatView.Visibility = chat ? Visibility.Visible : Visibility.Collapsed;
        SetTabState();
        SetExpanded(true);
        if (chat) input.Focus();
        ScheduleCollapse(8);
    }

    // The time-of-day greeting was removed from the panel.
    void UpdateGreeting() { title.Text = ""; title.Visibility = Visibility.Collapsed; }

    (double w, double h) TargetSize()
    {
        double w = customW > 0 ? Math.Clamp(customW, MinW, MaxW) : DefaultW;
        if (confirmTcs != null) return (Math.Max(w, 500), 300);
        if (settingsMode) return (w, customH > 0 ? Math.Clamp(customH, MinH, MaxH) : SettingsH);
        // Let the text use the full width of the panel the user chose, then fit the height to every line.
        body.MaxWidth = Math.Max(300, w - 90);
        content.Measure(new Size(w - 2, double.PositiveInfinity));
        double auto = Math.Min(MaxH, Math.Max(120, Math.Ceiling(content.DesiredSize.Height) + 2));
        // A size the user dragged to is kept, but never smaller than what the answer needs.
        double h = customH > 0 ? Math.Max(Math.Clamp(customH, MinH, MaxH), auto) : auto;
        return (w, h);
    }

    void BringToTop()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero) Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    void SetExpanded(bool on)
    {
        if (resizing) return;
        expanded = on;
        content.IsHitTestVisible = on;
        foreach (var g in grips) g.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            UpdateGreeting();
            BringToTop();
            var (w, h) = TargetSize();
            AnimateTo(w, h, 40, true);
        }
        else
        {
            engineMenu.Visibility = Visibility.Collapsed;
            AnimateTo(PillW, PillH, 8, false);
        }
    }

    // One eased animation drives width, height, corner radius and fade together, frame by frame.
    void AnimateTo(double w, double h, double r, bool expanding)
    {
        animFromW = double.IsNaN(shell.Width) ? PillW : shell.Width;
        animFromH = double.IsNaN(shell.Height) ? PillH : shell.Height;
        animFromR = shell.CornerRadius.BottomLeft;
        animFromOpacity = content.Opacity;
        animToW = w; animToH = h; animToR = r;
        animExpanding = expanding;
        animStart = DateTime.UtcNow;
        if (!animating) { animating = true; CompositionTarget.Rendering += OnRender; }
    }

    void StopAnimation()
    {
        if (!animating) return;
        CompositionTarget.Rendering -= OnRender;
        animating = false;
    }

    void OnRender(object? sender, EventArgs e)
    {
        double t = Math.Min(1, (DateTime.UtcNow - animStart).TotalMilliseconds / AnimMs);
        double k = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
        shell.Width = animFromW + (animToW - animFromW) * k;
        shell.Height = animFromH + (animToH - animFromH) * k;
        double r = animFromR + (animToR - animFromR) * k;
        var corners = new CornerRadius(r * 0.4, r * 0.4, r, r);
        shell.CornerRadius = corners;
        texture.CornerRadius = corners;
        wash.CornerRadius = corners;
        content.Opacity = animExpanding
            ? animFromOpacity + (1 - animFromOpacity) * Math.Clamp((t - 0.25) / 0.75, 0, 1)
            : animFromOpacity * (1 - Math.Clamp(t / 0.4, 0, 1));
        if (t < 1) return;
        StopAnimation();
        content.Opacity = animExpanding ? 1 : 0;
        if (animExpanding) BringToTop();
    }

    void ScheduleCollapse(double seconds)
    {
        collapseTimer.Stop();
        collapseTimer.Interval = TimeSpan.FromSeconds(seconds);
        collapseTimer.Start();
    }

    public void Expand() => Dispatcher.Invoke(() => { SetExpanded(true); ScheduleCollapse(6); });

    public void ResetSize() => Dispatcher.Invoke(() =>
    {
        customW = 0; customH = 0;
        settings.PanelWidth = 0; settings.PanelHeight = 0;
        settings.Save();
        if (expanded) SetExpanded(true);
    });

    public void SetStatus(string text) => Dispatcher.Invoke(() =>
    {
        body.Text = text;
        ((TextBlock)pauseButton.Tag).Text = companion.IsPaused ? "" : "";
        bodyScroll.ScrollToTop();
        // During a Hey Clicky conversation the panel stays closed: only the notch glows and Clicky answers aloud.
        if (sessionOn) return;
        pinned = false;
        SetExpanded(true);
        ScheduleCollapse(Math.Min(20, 4 + text.Length * 0.06));
    });

    public void SetListening(bool on) => Dispatcher.Invoke(() =>
    {
        listening = on;
        ring.Stroke = on ? B("#FF5A5A") : B("#F4F8F9");
        if (on) SetExpanded(true); else ScheduleCollapse(4);
    });
}
