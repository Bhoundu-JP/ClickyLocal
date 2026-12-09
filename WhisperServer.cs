using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ClickyLocal;

// Runs the whisper.cpp server that ships with OpenWhispr, fully offline, using a model OpenWhispr downloaded.
public static class WhisperServer
{
    const int Port = 8178;
    // Clicky's own copy lives next to its Piper voice; OpenWhispr's install is only a fallback.
    static readonly string OwnDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "whisper");
    const string OpenWhisprExe = @"C:\Program Files\OpenWhispr\resources\bin\whisper-server-win32-x64.exe";
    static string Exe => File.Exists(Path.Combine(OwnDir, "whisper-server-win32-x64.exe"))
        ? Path.Combine(OwnDir, "whisper-server-win32-x64.exe") : OpenWhisprExe;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    static Process? proc;

    public static string? ModelPath { get; private set; }
    public static bool Available => ModelPath != null && proc is { HasExited: false };

    static string? FindModel()
    {
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "openwhispr");
        var files = new[] { Path.Combine(OwnDir, "models"), Path.Combine(cache, "whisper-models"), Path.Combine(cache, "models") }
            .Where(Directory.Exists)
            .SelectMany(d => Directory.GetFiles(d, "ggml-*.bin", SearchOption.AllDirectories))
            .Where(f => !f.Contains("silero", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var pref in new[] { "small.en", "base.en", "small", "base", "tiny.en", "tiny" })
        {
            var m = files.FirstOrDefault(f => Path.GetFileName(f).Contains(pref, StringComparison.OrdinalIgnoreCase));
            if (m != null) return m;
        }
        return files.FirstOrDefault();
    }

    public static void Restart(string language)
    {
        Stop();
        Start(language);
    }

    public static void Start(string language = "en")
    {
        if (!File.Exists(Exe)) return;
        ModelPath = FindModel();
        if (ModelPath == null) return;
        var psi = new ProcessStartInfo(Exe, $"-m \"{ModelPath}\" --host 127.0.0.1 --port {Port} -t 8 -l {language}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(Exe)!
        };
        proc = Process.Start(psi);
    }

    public static void Stop()
    {
        try { proc?.Kill(true); } catch { }
    }

    // A quiet microphone makes Whisper drop words. Raise the volume so the loudest part reaches about 70% (never more than 25 times).
    static byte[] Normalize(byte[] pcm)
    {
        int n = pcm.Length / 2;
        if (n == 0) return pcm;
        int peak = 1;
        for (int i = 0; i < n; i++) { int v = Math.Abs((short)(pcm[2 * i] | (pcm[2 * i + 1] << 8))); if (v > peak) peak = v; }
        double gain = Math.Min(25.0, 0.7 * 32767 / peak);
        if (gain < 1.2) return pcm;
        var o = new byte[pcm.Length];
        for (int i = 0; i < n; i++)
        {
            int v = (int)Math.Clamp((short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) * gain, -32768, 32767);
            o[2 * i] = (byte)(v & 0xFF); o[2 * i + 1] = (byte)((v >> 8) & 0xFF);
        }
        return o;
    }

    public static async Task<string> TranscribeAsync(byte[] pcm16kMono, string? prompt = null)
    {
        var wav = ToWav(Normalize(pcm16kMono));
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                using var form = new MultipartFormDataContent();
                var file = new ByteArrayContent(wav);
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                form.Add(file, "file", "audio.wav");
                form.Add(new StringContent("json"), "response_format");
                form.Add(new StringContent("0.0"), "temperature");
                if (prompt != null) form.Add(new StringContent(prompt), "prompt");
                using var resp = await Http.PostAsync($"http://127.0.0.1:{Port}/inference", form);
                var json = await resp.Content.ReadAsStringAsync();
                if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Whisper error {(int)resp.StatusCode}: {json}");
                var text = JsonNode.Parse(json)?["text"]?.GetValue<string>() ?? "";
                return Vocab.Apply(Regex.Replace(text, @"\[[^\]]*\]|\([^)]*\)", "").Trim());
            }
            catch (HttpRequestException) when (attempt < 39) { await Task.Delay(500); }
        }
        return "";
    }

    static byte[] ToWav(byte[] pcm)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8.ToArray()); w.Write(36 + pcm.Length); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(16000); w.Write(16000 * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(pcm.Length); w.Write(pcm);
        return ms.ToArray();
    }
}
