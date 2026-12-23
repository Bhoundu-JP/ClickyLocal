using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace ClickyLocal;

// Finds on-screen controls by name through Windows UI Automation, which gives exact screen rectangles.
public static class UiLocator
{
    public sealed record Item(string Name, Rect R);
    public sealed record Hit(string Name, double X, double Y);

    static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "where","is","the","a","an","button","icon","tab","click","show","me","find","my","on","in","of","to","please",
        "can","you","how","do","i","open","at","located","location","menu","item","option","that","this","for","it",
        "and","what","which","are","sidebar","bar","taskbar","screen","there","here","tell","told","written","write",
        "writing","point","pointing","need","want","much","many","used","use","using","chat","about","also","new","one",
        "other","thing","things","display","text","word","words","name","named","called","label","labeled","put","get",
        "see","look","looking","give","let","know","with","from","into","just","like","could","would","should","will",
        "does","did","was","were","been","any","all","some","your","our","we","us","them","they","he","she","his","her",
        "its","page","window","app","application","logo","symbol","indicator","picture","image","section","area","part",
        "right","left","top","bottom","corner","number","percentage","exactly","actually","really","now","then","so"
    };
    static readonly Regex Intent = new(@"\b(where|find|locate|show|point|pointing|which|click|open|written|located)\b", RegexOptions.IgnoreCase);

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? title);

    // Questions about the whole screen or the list of open apps are not "find this button" requests.
    static readonly Regex Overview = new("(what|which).*(are open|is open|open on|open in|running|on (my|the) (screen|desktop))|what.?s? (is )?on (my|the) (screen|desktop)", RegexOptions.IgnoreCase);
    public static bool HasIntent(string question) => Intent.IsMatch(question) && !Overview.IsMatch(question);

    static readonly Regex Landmark = new(@"\b(?:near|next to|beside|close to|around|like|such as)\b.*?(?=\b(?:locate|find|show|point|click|open|where)\b)", RegexOptions.IgnoreCase | RegexOptions.Singleline);

    // Drops clauses that only describe a place ("near the menu options like new and search, locate the start button").
    public static string StripLandmarks(string question)
    {
        var cleaned = Landmark.Replace(question, "").Trim();
        return Regex.IsMatch(cleaned, @"[A-Za-z]{3}") ? cleaned : question;
    }

    // Set once at startup to the "one app only" setting.
    public static Func<string> Scope { get; set; } = () => "";

    static List<IntPtr> Windows()
    {
        var list = new List<IntPtr>();
        var scope = Scope();
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray != IntPtr.Zero) list.Add(tray);
        var sec = IntPtr.Zero;
        while ((sec = FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) list.Add(sec);

        uint me = (uint)Environment.ProcessId;
        int top = 0;
        EnumWindows((h, _) =>
        {
            if (top >= 3) return false;
            if (!IsWindowVisible(h) || IsIconic(h) || GetWindowTextLength(h) == 0) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == me || !ScreenPrivacy.MayRead(h, scope)) return true;
            list.Add(h);
            top++;
            return true;
        }, IntPtr.Zero);
        // In one-app mode the taskbar is not part of that app.
        if (scope.Trim().Length > 0) list.RemoveAll(h => !ScreenPrivacy.MayRead(h, scope));
        return list;
    }

    static void CollectFrom(IntPtr hwnd, List<Item> items)
    {
        var cr = new CacheRequest { TreeScope = TreeScope.Element };
        cr.Add(AutomationElement.NameProperty);
        cr.Add(AutomationElement.BoundingRectangleProperty);
        using (cr.Activate())
        {
            var root = AutomationElement.FromHandle(hwnd);
            var all = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
            var batch = new List<Item>();
            foreach (AutomationElement e in all)
            {
                var n = Regex.Replace(e.Cached.Name ?? "", @"\s+", " ").Trim();
                if (n.Length == 0 || n.Length > 80 || !n.Any(char.IsLetterOrDigit)) continue;
                var r = e.Cached.BoundingRectangle;
                if (r.IsEmpty || r.Width < 2 || r.Height < 2) continue;
                batch.Add(new Item(n, r));
            }
            lock (items) items.AddRange(batch);
        }
    }

    // Visible, named controls from the taskbars and the top three windows. Slow apps are cut off after budgetMs.
    public static List<Item> Collect(int budgetMs = 3000)
    {
        var items = new List<Item>();
        var task = Task.Run(() =>
        {
            foreach (var h in Windows())
            {
                try { CollectFrom(h, items); } catch { }
            }
        });
        task.Wait(budgetMs);
        lock (items) return items.ToList();
    }

    public static List<Item> Candidates(List<Item> items) =>
        items.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).Take(150).ToList();

    static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wifi"] = new[] { "network", "internet" }, ["wi"] = new[] { "network", "internet" }, ["fi"] = new[] { "network", "internet" },
        ["internet"] = new[] { "network" }, ["sound"] = new[] { "volume" }, ["audio"] = new[] { "volume" },
        ["speaker"] = new[] { "volume" }, ["speakers"] = new[] { "volume" }, ["charge"] = new[] { "battery", "power" },
        ["charging"] = new[] { "battery", "power" }, ["power"] = new[] { "battery" }, ["time"] = new[] { "clock" }, ["date"] = new[] { "clock" }
    };

    // Guards against the model picking an unrelated control: the pick must share a word (or a synonym) with the request.
    public static bool Plausible(string phrase, string name)
    {
        var tokens = Regex.Matches(phrase.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value).Where(t => !Stop.Contains(t) && t.Length >= 2).ToList();
        var expanded = tokens.Concat(tokens.SelectMany(t => Synonyms.TryGetValue(t, out var s) ? s : Array.Empty<string>())).ToList();
        var words = Regex.Matches(name.ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value).ToList();
        return expanded.Any(t => words.Any(w => t.Length <= 3 ? w == t : w.StartsWith(t)));
    }

    public static Hit ToHit(Item i) => new(i.Name, i.R.X + i.R.Width / 2, i.R.Y + i.R.Height / 2);

    // Exact word matching: every meaningful word of the question must appear as a word (or word start) in the control's name.
    public static Hit? Lexical(string question, List<Item> items)
    {
        var tokens = Regex.Matches(question.ToLowerInvariant(), @"[a-z0-9]+")
            .Select(m => m.Value).Where(t => !Stop.Contains(t) && t.Length >= 2).Distinct().ToList();
        if (tokens.Count == 0) return null;

        Item? best = null;
        double bestScore = double.MinValue;
        foreach (var it in items)
        {
            var words = Regex.Matches(it.Name.ToLowerInvariant(), @"[a-z0-9]+").Select(m => m.Value).ToList();
            if (!tokens.All(t => words.Any(w => t.Length <= 3 ? w == t : w.StartsWith(t)))) continue;
            if (it.Name.Length > 30 && words.Count - tokens.Count > 2 && !(it.R.Width <= 140 && it.R.Height <= 60)) continue; // long names are chat text, unless the control is a small button
            double score = 100
                - Math.Max(0, it.Name.Length - tokens.Sum(t => t.Length)) * 0.8
                - Math.Min(10, it.R.Width * it.R.Height / 100000.0)
                + (it.R.Width <= 140 && it.R.Height <= 60 ? 40 : 0)   // small buttons and icons are what people point at
                - (it.R.Width > 300 || it.R.Height > 60 ? 40 : 0);   // wide text is chat or document text
            if (score > bestScore) { bestScore = score; best = it; }
        }
        return best == null ? null : ToHit(best);
    }
}
