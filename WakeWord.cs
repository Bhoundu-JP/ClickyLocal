using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NAudio.Wave;

namespace ClickyLocal;

// "Hey Clicky": listens to the microphone on this PC only. Speech is cut into short phrases by loudness, each phrase is
// transcribed by the local Whisper engine, and nothing is acted on (or kept) unless it starts with the wake phrase.
public sealed class WakeWord : IDisposable
{
    readonly Settings settings;
    readonly Func<bool> blocked;              // true while Clicky is speaking, busy, resting for a game, or being held-to-talk
    readonly Func<string, Task> onCommand;    // a full request, wake phrase removed
    readonly Action<string> status;
    WaveInEvent? wave;
    readonly List<byte> phrase = new();
    readonly Queue<byte[]> preRoll = new();
    double noise = 0.006;
    int loudRun, quietRun;
    bool inSpeech;
    DateTime awaitUntil = DateTime.MinValue;   // after a bare "Hey Clicky", the next phrase is the request
    volatile bool working;
    double peak; int frames;
    static void Log(string s) { try { File.AppendAllText(Path.Combine(Settings.Folder, "wake.log"), $"{DateTime.Now:T} {s}" + Environment.NewLine); } catch { } }

    const int FrameMs = 50;
    const int BytesPerFrame = 16000 * 2 * FrameMs / 1000;

    static readonly Regex WakeRx = new(@"\b(?:hey|hay|hi|hello|okay|ok|a)[\s,.!?-]*(?:clicky|clickey|clicki|clickie|click\s?e+|clicks?\s?ee|cliqui|clinky|click\s?y|click)\b[\s,.!?:;-]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex BareRx = new(@"^\W*(?:clicky|clickey|clicki|clickie)\W*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public WakeWord(Settings s, Func<bool> blocked, Func<string, Task> onCommand, Action<string> status)
    {
        settings = s; this.blocked = blocked; this.onCommand = onCommand; this.status = status;
    }

    // True when Clicky has heard its name (show and sound the "I'm listening" cue); false when that moment is over.
    public Action<bool>? Awake;
    // Raised after a bare "Hey Clicky" so Clicky can say it is listening.
    public Action? Prompted;

    public bool Running => wave != null;

    public void Start()
    {
        if (wave != null || !settings.WakeWord) return;
        try
        {
            if (WaveInEvent.DeviceCount == 0) return;
            wave = new WaveInEvent
            {
                DeviceNumber = settings.MicDevice >= 0 && settings.MicDevice < WaveInEvent.DeviceCount ? settings.MicDevice : 0,
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = FrameMs
            };
            wave.DataAvailable += (_, e) => OnFrame(e.Buffer, e.BytesRecorded);
            wave.StartRecording();
            Log("listening on device " + wave.DeviceNumber + " of " + WaveInEvent.DeviceCount);
        }
        catch (Exception ex) { Log("start failed: " + ex.Message); wave?.Dispose(); wave = null; }
    }

    public void Stop()
    {
        try { wave?.StopRecording(); } catch { }
        wave?.Dispose(); wave = null;
        phrase.Clear(); preRoll.Clear(); inSpeech = false; loudRun = quietRun = 0;
    }

    public void Dispose() => Stop();

    static double Rms(byte[] b, int n)
    {
        double sum = 0; int count = n / 2;
        if (count == 0) return 0;
        for (int i = 0; i + 1 < n; i += 2) { short v = (short)(b[i] | (b[i + 1] << 8)); double f = v / 32768.0; sum += f * f; }
        return Math.Sqrt(sum / count);
    }

    void OnFrame(byte[] buf, int n)
    {
        if (n <= 0) return;
        var frame = new byte[n]; Array.Copy(buf, frame, n);
        double r0 = Rms(frame, n); peak = Math.Max(peak, r0);
        if (++frames >= 40) { Log($"level peak={peak:0.0000} noise={noise:0.0000} thr={Math.Max(0.005, noise * 5):0.0000} blocked={blocked()} working={working}"); peak = 0; frames = 0; }
        if (blocked() || working) { phrase.Clear(); preRoll.Clear(); inSpeech = false; loudRun = quietRun = 0; return; }

        double rms = Rms(frame, n);
        // Quiet voices must still count: the speech threshold stays low however the room noise estimate drifts.
        double threshold = Math.Clamp(noise * 4, 0.005, 0.010);
        bool loud = inSpeech ? rms > threshold * 0.6 : rms > threshold;
        if (!inSpeech && !loud) noise = Math.Min(0.004, noise * 0.97 + rms * 0.03); // follow the room's background level

        if (!inSpeech)
        {
            preRoll.Enqueue(frame);
            while (preRoll.Count > 6) preRoll.Dequeue();
            loudRun = loud ? loudRun + 1 : 0;
            if (loudRun >= 3)
            {
                inSpeech = true; quietRun = 0;
                foreach (var f in preRoll) phrase.AddRange(f);
                preRoll.Clear();
            }
            return;
        }

        phrase.AddRange(frame);
        quietRun = loud ? 0 : quietRun + 1;
        int maxBytes = 20 * 16000 * 2;
        if (quietRun >= 14 || phrase.Count > maxBytes) // ~0.7 s of quiet ends the phrase
        {
            var data = phrase.ToArray();
            phrase.Clear(); inSpeech = false; loudRun = quietRun = 0;
            Log($"phrase ended, {data.Length / 32000.0:0.0}s");
            if (data.Length >= 16000 * 2 * 6 / 10) { working = true; _ = Task.Run(() => Handle(data)); }
        }
    }

    async Task Handle(byte[] pcm)
    {
        try
        {
            bool waiting = DateTime.Now < awaitUntil;
            // A long phrase can't be just the wake phrase; a short one is checked cheaply first.
            // Short phrases are most likely just the name, so give Whisper the spelling; longer ones are transcribed plainly.
            string text = await WhisperServer.TranscribeAsync(pcm, !waiting && pcm.Length < 32000 * 22 / 10 ? "Hey Clicky." : null);
            Log($"heard ({pcm.Length / 32000.0:0.0}s): {text}");
            if (string.IsNullOrWhiteSpace(text)) return;
            text = text.Trim();
            var m = WakeRx.Match(text);
            if (!m.Success) m = BareRx.Match(text);
            if (m.Success && m.Index <= 12)
            {
                string rest = text[(m.Index + m.Length)..].Trim(' ', ',', '.', '!', '?');
                awaitUntil = DateTime.MinValue;
                Awake?.Invoke(true);
                if (rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2) { Awake?.Invoke(false); await onCommand(rest); return; }
                var until = DateTime.Now.AddSeconds(12);
                awaitUntil = until;
                Prompted?.Invoke();
                _ = Task.Delay(12200).ContinueWith(_ => { if (awaitUntil == until) { awaitUntil = DateTime.MinValue; Awake?.Invoke(false); } });
                return;
            }
            if (waiting)
            {
                awaitUntil = DateTime.MinValue;
                Awake?.Invoke(false);
                await onCommand(text);
            }
        }
        catch (Exception ex) { Log("error: " + ex.Message); }
        finally { working = false; }
    }
}
