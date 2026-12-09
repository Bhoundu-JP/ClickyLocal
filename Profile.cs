using System;
using System.IO;

namespace ClickyLocal;

// profile.md: plain facts about the user. Clicky reads it on every request, so editing the file changes Clicky at once.
public static class Profile
{
    public static string PathFile => System.IO.Path.Combine(Settings.Folder, "profile.md");

    public static void Seed(Settings s)
    {
        try
        {
            if (File.Exists(PathFile)) return;
            File.WriteAllText(PathFile,
                "# About me (Clicky reads this before every answer. Edit it any time.)\n" +
                "- Language: I speak English only. Answer in English.\n" +
                "- Answer length: medium. Three to five spoken sentences with the key details. Go longer only when I ask for detail.\n" +
                "- Tone: friendly and casual, like a helpful friend. Simple words.\n" +
                "- I use Clicky as a personal assistant: reminders, to-dos, questions about my screen, web search and research.\n" +
                "- If my request is unclear, ask one short question instead of guessing.\n" +
                "- Never answer with an empty reply. If something fails, say what failed in one sentence.\n");
        }
        catch { }
    }

    // One line for the system prompt; empty when there is no profile.
    public static string PromptPart()
    {
        var t = Text();
        if (t.Length == 0) return "";
        var flat = string.Join(" ", t.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries));
        return " The user's own profile (follow it over your defaults): " + flat + " ";
    }

    static DateTime stamp; static string cached = "";

    public static string Text()
    {
        try
        {
            if (!File.Exists(PathFile)) return "";
            var t = File.GetLastWriteTimeUtc(PathFile);
            if (t != stamp) { cached = File.ReadAllText(PathFile).Trim(); stamp = t; }
            return cached.Length > 3000 ? cached[..3000] : cached;
        }
        catch { return ""; }
    }
}
