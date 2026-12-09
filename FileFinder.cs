using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ClickyLocal;

// Finds a file or folder by name across the user's folders and drives, then shows it in File Explorer (opening Explorer if it is closed).
public static class FileFinder
{
    static readonly string[] SkipNames = { "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "AppData", "node_modules", ".git", "Recovery" };

    static IEnumerable<string> Roots(string? folder, Func<string, string> resolve)
    {
        if (!string.IsNullOrWhiteSpace(folder)) { yield return resolve(folder); yield break; }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Path.Combine(profile, "OneDrive")
        })
            if (r.Length > 0 && Directory.Exists(r) && seen.Add(r)) yield return r;
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            if (seen.Add(d.RootDirectory.FullName)) yield return d.RootDirectory.FullName;
    }

    static bool Skip(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        return SkipNames.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    // Looks through each place for names that contain every word of the query. Stops after about 9 seconds.
    public static List<string> Search(string query, string? folder, Func<string, string> resolve)
    {
        var words = query.Split(new[] { ' ', '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToLowerInvariant()).ToArray();
        var hits = new List<string>();
        if (words.Length == 0) return hits;
        var sw = Stopwatch.StartNew();
        var opts = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden };
        foreach (var root in Roots(folder, resolve))
        {
            var queue = new Queue<(string dir, int depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0 && sw.ElapsedMilliseconds < 9000 && hits.Count < 300)
            {
                var (dir, depth) = queue.Dequeue();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir, "*", opts).ToList(); } catch { continue; }
                foreach (var e in entries)
                {
                    var name = Path.GetFileName(e).ToLowerInvariant();
                    if (words.All(name.Contains)) hits.Add(e);
                    if (depth < 7 && Directory.Exists(e) && !Skip(e)) queue.Enqueue((e, depth + 1));
                }
            }
            if (hits.Count > 0 && string.IsNullOrWhiteSpace(folder) && sw.ElapsedMilliseconds > 3000) break;
        }
        // Best first: exact name, then names that start with the query, then the most recently changed.
        string q = string.Join(" ", words);
        int Score(string p)
        {
            var n = Path.GetFileNameWithoutExtension(p).ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
            return n == q ? 0 : n.StartsWith(q) ? 1 : 2;
        }
        return hits.OrderBy(Score).ThenByDescending(p => { try { return File.GetLastWriteTimeUtc(p); } catch { return DateTime.MinValue; } }).Take(8).ToList();
    }

    public static string ShowInExplorer(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true });
            else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            else return "That path doesn't exist: " + path;
            return "Opened File Explorer at " + path;
        }
        catch (Exception ex) { return "Couldn't open File Explorer: " + ex.Message; }
    }

    public static string FindAndShow(string query, string? folder, bool openIt, Func<string, string> resolve)
    {
        var hits = Search(query, folder, resolve);
        if (hits.Count == 0) return "I searched your folders and drives and found nothing named like \"" + query + "\".";
        var best = hits[0];
        var shown = ShowInExplorer(best);
        string opened = "";
        if (openIt && File.Exists(best))
        {
            try { Process.Start(new ProcessStartInfo(best) { UseShellExecute = true }); opened = " I also opened the file."; } catch { }
        }
        var others = hits.Skip(1).Take(3).Select(Path.GetFileName).ToList();
        return "Found " + best + ". " + shown + "." + opened + (others.Count > 0 ? " Other matches: " + string.Join(", ", others) + "." : "");
    }
}
