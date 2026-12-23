using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ClickyLocal;

public sealed record Shot(int Index, byte[] Jpeg, Rectangle Bounds, int ImgW, int ImgH, bool HasCursor);

public static class ScreenGrab
{
    const int MaxWidth = 1024;

    // With redaction on, secrets are blacked out before the picture is made. If the screen text can't be read
    // and the AI is online, that screen is not captured at all.
    public static List<Shot> CaptureAll(bool allScreens = true, Settings? redact = null)
    {
        var shots = new List<Shot>();
        var cursor = Cursor.Position;
        var screens = Screen.AllScreens;
        for (int i = 0; i < screens.Length; i++)
        {
            var b = screens[i].Bounds;
            if (!allScreens && !b.Contains(cursor)) continue;
            using var full = new Bitmap(b.Width, b.Height);
            // Password managers and, in one-app mode, everything outside that app are painted black.
            // The window list is read before and after the grab, so a window that just moved is still covered.
            var s = redact;
            using var before = s == null ? null : ScreenPrivacy.Hidden(b, s.HidePasswordWindows, s.PrivateApp);
            using (var g = Graphics.FromImage(full)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
            if (s != null)
            {
                using var after = ScreenPrivacy.Hidden(b, s.HidePasswordWindows, s.PrivateApp);
                after.Union(before!);
                after.Translate(-b.X, -b.Y);
                using var g = Graphics.FromImage(full);
                g.FillRegion(Brushes.Black, after);
            }
            if (redact is { RedactSecrets: true } && !ScreenRedactor.Cover(full, redact) && redact.IsOnline) continue;

            double scale = Math.Min(1.0, (double)MaxWidth / b.Width);
            int w = (int)(b.Width * scale), h = (int)(b.Height * scale);
            using var small = new Bitmap(w, h);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(full, 0, 0, w, h);
            }
            using var ms = new MemoryStream();
            var enc = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
            small.Save(ms, enc, ep);
            shots.Add(new Shot(i + 1, ms.ToArray(), b, w, h, b.Contains(cursor)));
        }
        return shots.Count > 0 || allScreens ? shots : CaptureAll(true, redact);
    }
}
