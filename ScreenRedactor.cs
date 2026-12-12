using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.Ocr;
using BitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;

namespace ClickyLocal;

// Screenshots are pictures, so text redaction alone would miss what is on screen. This reads the screen with the
// text recognition built into Windows (on this PC) and blacks out the words that look like secrets.
public static class ScreenRedactor
{
    // Returns false when the screen could not be read, so the caller can decide not to send the picture.
    public static bool Cover(Bitmap screen, Settings s)
    {
        try
        {
            var count = Task.Run(() => CoverAsync(screen)).GetAwaiter().GetResult();
            if (count > 0) Log.Write(s, $"blacked out {count} secret(s) in a screenshot");
            return count >= 0;
        }
        catch (Exception ex) { Log.Write(s, "screen text check failed: " + ex.Message); return false; }
    }

    // The text on the screen, one entry per line, for the developer check.
    internal static string ReadLines(Bitmap screen) => Task.Run(async () =>
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        return engine == null ? "" : string.Join(" / ", (await ReadAsync(screen, engine, 1.0)).Lines.Select(l => l.Text));
    }).GetAwaiter().GetResult();

    static async Task<OcrResult> ReadAsync(Bitmap screen, OcrEngine engine, double scale)
    {
        using var sized = scale < 1.0 ? new Bitmap(screen, (int)(screen.Width * scale), (int)(screen.Height * scale)) : null;
        using var ms = new MemoryStream();
        (sized ?? screen).Save(ms, ImageFormat.Bmp);
        ms.Position = 0;
        var decoder = await BitmapDecoder.CreateAsync(ms.AsRandomAccessStream());
        using var bitmap = await decoder.GetSoftwareBitmapAsync();
        return await engine.RecognizeAsync(bitmap);
    }

    static async Task<int> CoverAsync(Bitmap screen)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine == null) return -1;

        double scale = Math.Min(1.0, (double)OcrEngine.MaxImageDimension / Math.Max(screen.Width, screen.Height));
        var result = await ReadAsync(screen, engine, scale);

        var boxes = new List<RectangleF>();
        int secrets = 0;
        foreach (var line in result.Lines)
        {
            var words = line.Words.ToList();
            var text = string.Join(" ", words.Select(w => w.Text));
            var spans = Redactor.Find(text);
            if (spans.Count == 0) continue;
            secrets += spans.Count;
            int at = 0;
            foreach (var w in words)
            {
                int end = at + w.Text.Length;
                if (spans.Any(sp => at < sp.Start + sp.Length && sp.Start < end))
                {
                    var r = w.BoundingRect;
                    boxes.Add(new RectangleF((float)(r.X / scale) - 3, (float)(r.Y / scale) - 3, (float)(r.Width / scale) + 6, (float)(r.Height / scale) + 6));
                }
                at = end + 1;
            }
        }
        if (boxes.Count > 0)
        {
            using var g = Graphics.FromImage(screen);
            foreach (var box in boxes) g.FillRectangle(Brushes.Black, box);
        }
        return secrets;
    }
}
