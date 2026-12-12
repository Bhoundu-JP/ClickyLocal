using System;
using System.IO;
using System.Text.Json;

namespace ClickyLocal;

// Learning loop, step 1: remember real exchanges so the model can be fine-tuned on the good ones later.
// The idea (record each exchange with a quality score, keep the good ones) is borrowed from how research projects
// such as OpenJarvis learn from local traces; this code is written for Clicky and shares none of theirs.
//
// Everything stays on this PC in %APPDATA%\ClickyLocal\traces\traces.jsonl. One JSON object per line:
//   {"type":"trace","id":"...","ts":"...","query":"...","result":"...","source":"screen|agent","model":"...","engine":"local|api","outcome":"success"}
//   {"type":"feedback","id":"...","feedback":1.0}      (1.0 = good answer, 0.0 = bad answer)
public static class TraceLog
{
    static readonly object gate = new();

    public static string Folder => Path.Combine(Settings.Folder, "traces");
    public static string FilePath => Path.Combine(Folder, "traces.jsonl");

    // The newest recorded exchange: "that was a good answer" rates this one.
    public static string? LastId { get; private set; }

    // Saves one exchange. Returns its id, or null when learning is off or there is nothing worth keeping.
    public static string? Record(Settings s, string question, string answer, string source)
    {
        if (!s.LearnFromChats || string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(answer)) return null;
        var id = Guid.NewGuid().ToString("N")[..12];
        var line = JsonSerializer.Serialize(new
        {
            type = "trace",
            id,
            ts = DateTime.UtcNow.ToString("o"),
            query = Redactor.Clean(question.Trim()),
            result = Redactor.Clean(answer.Trim()),
            source,
            model = s.UseApi ? s.ApiModel : s.Model,
            engine = s.Provider,
            outcome = "success",
        });
        if (!Append(line)) return null;
        LastId = id;
        return id;
    }

    // Rates the newest exchange. Returns false when there is nothing to rate.
    public static bool Rate(double feedback)
    {
        var id = LastId;
        if (id == null) return false;
        return Append(JsonSerializer.Serialize(new { type = "feedback", id, feedback }));
    }

    static bool Append(string line)
    {
        try
        {
            lock (gate)
            {
                Directory.CreateDirectory(Folder);
                File.AppendAllText(FilePath, line + "\n");
            }
            return true;
        }
        catch { return false; }
    }
}
