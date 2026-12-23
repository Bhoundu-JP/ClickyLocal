using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace ClickyLocal;

// Offline neural voice: runs Piper and streams its audio to the speakers while it is still being generated.
public sealed class PiperTts
{
    readonly string exe;
    readonly string model;
    readonly int sampleRate;
    readonly object gate = new();
    CancellationTokenSource? cts;
    Process? proc;
    WaveOutEvent? output;

    // LengthScale below 1 speaks faster, above 1 slower. Volume is 0 to 1.
    public double LengthScale { get; set; } = 1.0;
    public double Volume { get; set; } = 1.0;

    PiperTts(string exe, string model, int sampleRate)
    {
        this.exe = exe; this.model = model; this.sampleRate = sampleRate;
    }

    static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "piper");

    // Newer voices list phonemes made of several characters (for example "aɪ"), which this Piper build rejects
    // without producing any audio. Only voices whose phonemes are single characters are usable.
    static bool Compatible(string modelPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(modelPath + ".json"));
            foreach (var key in doc.RootElement.GetProperty("phoneme_id_map").EnumerateObject())
                if (key.Name.EnumerateRunes().Count() > 1) return false;
            return true;
        }
        catch { return false; }
    }

    public static string[] Voices()
    {
        var dir = Path.Combine(Root, "voices");
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.onnx").Where(Compatible).Select(f => Path.GetFileNameWithoutExtension(f)).OrderBy(n => n).ToArray()
            : Array.Empty<string>();
    }

    // Raised when Piper finished without producing any audio, so the caller can speak with another voice.
    public event Action<string>? NoAudio;

    public static PiperTts? TryCreate(string? voice = null)
    {
        var exe = Path.Combine(Root, "engine", "piper", "piper.exe");
        var voices = Path.Combine(Root, "voices");
        if (!File.Exists(exe) || !Directory.Exists(voices)) return null;
        var all = Directory.GetFiles(voices, "*.onnx").Where(Compatible).ToArray();
        var model = all.FirstOrDefault(f => Path.GetFileNameWithoutExtension(f).Equals(voice, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
        if (model == null) return null;
        int rate = 22050;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(model + ".json"));
            rate = doc.RootElement.GetProperty("audio").GetProperty("sample_rate").GetInt32();
        }
        catch { }
        return new PiperTts(exe, model, rate);
    }

    // The speech as raw 16-bit mono samples, without playing it (used for Telegram voice notes).
    public async Task<(byte[] Pcm, int Rate)> RenderAsync(string text)
    {
        var psi = new ProcessStartInfo(exe, $"--model \"{model}\" --output_raw")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        using var p = Process.Start(psi)!;
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();
        await p.StandardInput.WriteLineAsync(text.Replace('\n', ' '));
        p.StandardInput.Close();
        using var ms = new MemoryStream();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await p.StandardOutput.BaseStream.CopyToAsync(ms, limit.Token); }
        catch (OperationCanceledException) { p.Kill(true); }
        return (ms.ToArray(), sampleRate);
    }

    public void Speak(string text)
    {
        Stop();
        var token = new CancellationTokenSource();
        lock (gate) cts = token;
        Interlocked.Increment(ref active);
        Task.Run(() => Track(text, token.Token));
    }

    Task chain = Task.CompletedTask;
    int active;
    public bool Speaking => Volatile.Read(ref active) > 0;
    void Track(string text, CancellationToken t) { try { Run(text, t); } finally { Interlocked.Decrement(ref active); } }
    volatile bool paused;
    public bool Paused => paused;

    // Freezes the voice where it is; Resume continues from the same spot (also for sentences still queued).
    public void Pause() { paused = true; try { lock (gate) output?.Pause(); } catch { } }
    public void Resume() { paused = false; try { lock (gate) output?.Play(); } catch { } }


    // Adds a sentence to the end of what is already being spoken instead of replacing it.
    public void SpeakQueued(string text)
    {
        CancellationToken token;
        lock (gate)
        {
            cts ??= new CancellationTokenSource();
            token = cts.Token;
            Interlocked.Increment(ref active);
            chain = chain.ContinueWith(_ => Track(text, token), TaskScheduler.Default);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? oldCts;
        Process? p;
        WaveOutEvent? o;
        paused = false;
        lock (gate) { oldCts = cts; p = proc; o = output; cts = null; proc = null; output = null; }
        oldCts?.Cancel();
        try { if (p is { HasExited: false }) p.Kill(true); } catch { }
        try { o?.Stop(); o?.Dispose(); } catch { }
    }

    void Run(string text, CancellationToken ct)
    {
        Process? p = null;
        WaveOutEvent? o = null;
        if (ct.IsCancellationRequested) return;
        try
        {
            var scale = Math.Clamp(LengthScale, 0.5, 2.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            var psi = new ProcessStartInfo(exe, $"--model \"{model}\" --output_raw --length_scale {scale}")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            p = Process.Start(psi)!;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            lock (gate)
            {
                if (ct.IsCancellationRequested) { p.Kill(true); return; }
                proc = p;
            }
            p.StandardInput.WriteLine(text.Replace('\n', ' '));
            p.StandardInput.Close();

            var buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, 1)) { BufferDuration = TimeSpan.FromSeconds(90) };
            o = new WaveOutEvent { DesiredLatency = 120, Volume = (float)Math.Clamp(Volume, 0, 1) };
            o.Init(buffer);
            lock (gate)
            {
                if (ct.IsCancellationRequested) return;
                output = o;
            }

            var chunk = new byte[4096];
            var stdout = p.StandardOutput.BaseStream;
            bool started = false;
            long total = 0;
            int n;
            while (!ct.IsCancellationRequested && (n = stdout.Read(chunk, 0, chunk.Length)) > 0)
            {
                total += n;
                buffer.AddSamples(chunk, 0, n);
                if (!started && buffer.BufferedBytes >= sampleRate / 5 * 2) { if (!paused) o.Play(); started = true; }
            }
            if (ct.IsCancellationRequested) return;
            if (total == 0)
            {
                try { File.AppendAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "debug.log"), $"{DateTime.Now:T} voice error: Piper produced no audio\n"); } catch { }
                NoAudio?.Invoke(text);
                return;
            }
            if (!started && !paused) o.Play();
            while (!ct.IsCancellationRequested && buffer.BufferedBytes > 0) Thread.Sleep(50);
            Thread.Sleep(200);
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "debug.log"), $"{DateTime.Now:T} voice error: {ex.GetType().Name}: {ex.Message}\n"); } catch { }
        }
        finally
        {
            try { if (p is { HasExited: false }) p.Kill(true); } catch { }
            lock (gate)
            {
                if (ReferenceEquals(proc, p)) proc = null;
                if (ReferenceEquals(output, o)) output = null;
            }
            try { o?.Stop(); o?.Dispose(); } catch { }
        }
    }
}
