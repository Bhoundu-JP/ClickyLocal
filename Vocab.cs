using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Collections.Generic;

namespace ClickyLocal;

// vocab.txt: fixes for words the speech engine often hears wrong. One rule per line: wrong => right. Lines with # are notes.
// Rules apply to whole words, ignore case, and take effect at once when you save the file.
public static class Vocab
{
    public static string PathFile => Path.Combine(Settings.Folder, "vocab.txt");

    public static void Seed()
    {
        try
        {
            if (File.Exists(PathFile)) return;
            File.WriteAllText(PathFile,
                "# Words Whisper often hears wrong. Format: what it heard => what you said. Edit freely; no restart needed.\r\n" +
                "# Clicky's own name\r\n" +
                "clinky => Clicky\r\n" +
                "cliqui => Clicky\r\n" +
                "clickie => Clicky\r\n" +
                "click e => Clicky\r\n" +
                "# Names from your logs\r\n" +
                "GTS6 => GTA 6\r\n" +
                "GTS 6 => GTA 6\r\n" +
                "JTS6 => GTA 6\r\n" +
                "JTS 6 => GTA 6\r\n" +
                "GTA6 => GTA 6\r\n" +
                "olama => Ollama\r\n" +
                "oh llama => Ollama\r\n" +
                "valerant => Valorant\r\n" +
                "crosser => cursor\r\n" +
                "that is battery => where is the battery\r\n" +
                "bear is battery => what is my battery\r\n" +
                "that's my battery => what is my battery\r\n" +
                "cursor buddy => cursor buddy\r\n" +
                "zampp => XAMPP\r\n" +
                "exampp => XAMPP\r\n");
        }
        catch { }
    }

    static DateTime stamp; static List<(Regex rx, string to)> rules = new();

    static void Load()
    {
        try
        {
            if (!File.Exists(PathFile)) { rules = new(); return; }
            var t = File.GetLastWriteTimeUtc(PathFile);
            if (t == stamp) return;
            stamp = t;
            var list = new List<(Regex, string)>();
            foreach (var raw in File.ReadAllLines(PathFile))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                int i = line.IndexOf("=>", StringComparison.Ordinal);
                if (i < 1) continue;
                var from = line[..i].Trim(); var to = line[(i + 2)..].Trim();
                if (from.Length == 0) continue;
                list.Add((new Regex(@"(?<![A-Za-z0-9])" + Regex.Escape(from) + @"(?![A-Za-z0-9])", RegexOptions.IgnoreCase), to));
            }
            rules = list;
        }
        catch { }
    }

    public static string Apply(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        Load();
        foreach (var (rx, to) in rules) text = rx.Replace(text, to);
        return text;
    }
}
