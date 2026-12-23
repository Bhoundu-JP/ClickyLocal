using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ClickyLocal;

// Full-screen, click-through, always-on-top layer holding the cursor buddy.
public sealed class OverlayWindow : Window
{
    readonly Canvas canvas = new();
    const double TipX = 14.5, TipY = 9.6;
    double baseScale = 0.75;
    Settings? config;
    readonly Canvas buddy = new() { Width = 20, Height = 20, RenderTransformOrigin = new Point(0.5, 0.5) };
    readonly Polygon buddyBody;
    readonly Border bubble;
    readonly TextBlock bubbleText;
    readonly DispatcherTimer timer;
    readonly System.Drawing.Rectangle virt = System.Windows.Forms.SystemInformation.VirtualScreen;
    Brush Blue = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x3B));
    Brush Orange = new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x59));
    double curX, curY;
    bool flying;

    public OverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;

        // A thick same-colour stroke with round joins gives the triangle soft, rounded corners.
        buddyBody = new Polygon
        {
            Points = new PointCollection { new(2.5, 2.5), new(2.5, 16.5), new(13.5, 9.5) },
            Fill = Blue,
            Stroke = Blue,
            StrokeThickness = 5,
            StrokeLineJoin = PenLineJoin.Round
        };
        buddy.Children.Add(buddyBody);
        buddy.Effect = new DropShadowEffect { Color = Color.FromRgb(0xFF, 0x3B, 0x3B), BlurRadius = 20, ShadowDepth = 0, Opacity = 0.9 };
        buddy.RenderTransform = new ScaleTransform(baseScale, baseScale);
        bubbleText = new TextBlock { Foreground = Brushes.White, FontSize = 14, TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };
        bubble = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1E, 0x1E, 0x22)),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 6, 10, 6),
            Child = bubbleText,
            Visibility = Visibility.Collapsed
        };
        canvas.Children.Add(buddy);
        canvas.Children.Add(bubble);
        Content = canvas;

        SourceInitialized += (_, _) =>
        {
            double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Left = virt.X / s; Top = virt.Y / s; Width = virt.Width / s; Height = virt.Height / s;
            var h = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
            Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
        };

        timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            if (flying) return;
            Native.GetCursorPos(out var p);
            curX += (p.X + 32 - curX) * 0.35;
            curY += (p.Y + 14 - curY) * 0.35;
            Place(curX, curY);
        };
        timer.Start();
    }

    double Scale => VisualTreeHelper.GetDpi(this).DpiScaleX;

    void Place(double px, double py)
    {
        double s = Scale;
        Canvas.SetLeft(buddy, (px - virt.X) / s);
        Canvas.SetTop(buddy, (py - virt.Y) / s);
    }

    public void SetListening(bool on)
    {
        var brush = on ? Orange : Blue;
        buddyBody.Fill = brush;
        buddyBody.Stroke = brush;
        var scale = on ? baseScale * 1.3 : baseScale;
        var t = (ScaleTransform)buddy.RenderTransform;
        t.ScaleX = scale; t.ScaleY = scale;
    }

    // Applies the Appearance settings (visibility, size, colour, how long it stays on a target).
    public void ApplySettings(Settings s) => Dispatcher.Invoke(() =>
    {
        config = s;
        buddy.Visibility = s.BuddyVisible ? Visibility.Visible : Visibility.Collapsed;
        baseScale = 0.75 * s.BuddySize;
        Color c;
        try { c = (Color)ColorConverter.ConvertFromString(s.BuddyColor); }
        catch { c = Color.FromRgb(0xFF, 0x3B, 0x3B); }
        Blue = new SolidColorBrush(c);
        Orange = new SolidColorBrush(Color.FromRgb((byte)Math.Min(255, c.R + 40), (byte)Math.Min(255, c.G + 60), (byte)Math.Min(255, c.B + 60)));
        buddyBody.Fill = Blue;
        buddyBody.Stroke = Blue;
        buddy.Effect = new DropShadowEffect { Color = c, BlurRadius = 20, ShadowDepth = 0, Opacity = 0.9 };
        var t = (ScaleTransform)buddy.RenderTransform;
        t.ScaleX = baseScale; t.ScaleY = baseScale;
    });

    // A circle, highlight or arrow over part of the screen (screen pixels). It fades after a few seconds.
    public async void Draw(string shape, Rect area)
    {
        double s = Scale;
        var r = new Rect((area.X - virt.X) / s, (area.Y - virt.Y) / s, Math.Max(12, area.Width / s), Math.Max(12, area.Height / s));
        r.Inflate(8, 8);
        Shape mark;
        if (shape == "arrow")
        {
            var tip = new Point(r.Left, r.Top + r.Height / 2);
            double from = tip.X > 140 ? tip.X - 120 : tip.X + r.Width + 120;
            if (from > tip.X) tip.X = r.Right;
            double back = from < tip.X ? -18 : 18;
            mark = new Polyline { Points = new PointCollection { new(from, tip.Y - 60), tip, new(tip.X + back, tip.Y - 2), tip, new(tip.X + back / 3, tip.Y - 18) } };
        }
        else
        {
            mark = shape == "highlight"
                ? new Rectangle { Width = r.Width, Height = r.Height, RadiusX = 6, RadiusY = 6, Fill = new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xD6, 0x0A)) }
                : new Ellipse { Width = r.Width, Height = r.Height };
            Canvas.SetLeft(mark, r.X);
            Canvas.SetTop(mark, r.Y);
        }
        mark.Stroke = Blue;
        mark.StrokeThickness = 3;
        canvas.Children.Add(mark);
        await Task.Delay((int)((config?.PointerSeconds ?? 3.5) * 1000));
        canvas.Children.Remove(mark);
    }

    public async Task FlyToAsync(List<(double x, double y, string label)> targets)
    {
        flying = true;
        try
        {
            foreach (var (tx, ty, label) in targets)
            {
                double sx = curX, sy = curY;
                double gx = tx - TipX, gy = ty - TipY;
                const int steps = 40;
                for (int i = 1; i <= steps; i++)
                {
                    double t = i / (double)steps;
                    double e = t < 0.5 ? 2 * t * t : 1 - Math.Pow(-2 * t + 2, 2) / 2;
                    curX = sx + (gx - sx) * e;
                    curY = sy + (gy - sy) * e;
                    Place(curX, curY);
                    await Task.Delay(16);
                }
                if (!string.IsNullOrWhiteSpace(label))
                {
                    bubbleText.Text = label;
                    double s = Scale;
                    Canvas.SetLeft(bubble, (tx - virt.X) / s + 22);
                    Canvas.SetTop(bubble, (ty - virt.Y) / s + 22);
                    bubble.Visibility = Visibility.Visible;
                }
                await Task.Delay((int)((config?.PointerSeconds ?? 3.5) * 1000));
                bubble.Visibility = Visibility.Collapsed;
            }
        }
        finally { flying = false; }
    }
}
