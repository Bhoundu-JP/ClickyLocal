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
    long lastFrameTicks = Environment.TickCount64; int zeroWindows; double windowPeak;
    System.Threading.Timer? health;
    static void Log(string s) { try { File.AppendAllText(Path.Combine(Settings.Folder, "wake.log"), $"{DateTime.Now:T} {Redactor.Clean(s)}" + Environment.NewLine); } catch { } }

    const int FrameMs = 50;
    const int BytesPerFrame = 16000 * 2 * FrameMs / 1000;

    static readonly Regex WakeRx = new(@"\b(?:hey|hay|hi|hello|okay|ok|a)[\s,.!?-]*(?:clicky|clickey|clicki|clickie|click\s?e+|clicks?\s?ee|cliqui|clinky|click\s?y|click)\b[\s,.!?:;-]*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex BareRx = new(@"^\W*(?:clicky|clickey|clicki|clickie)\W*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex Junk = new("watching|subscribe|next video|next time|like and share|^thank you[.! ]*$|^thanks[.! ]*$|^you[.! ]*$|^bye[.! ]*$|^okay[.! ]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public WakeWord(Settings s, Func<bool> blocked, Func<string, Task> onCommand, Action<string> status)
    {
        settings = s; this.blocked = blocked; this.onCommand = onCommand; this.status = status;
    }

    // True when Clicky has heard its name (show and sound the "I'm listening" cue); false when that moment is over.
    public Action<bool>? Awake;
    // Raised after a bare "Hey Clicky" so Clicky can say it is listening.
    public Action<string>? Speak;

    public bool Running => wave != null;

    // Voice approval: true while the Allow / Deny panel waits, and how to answer it.
    public Func<bool>? Confirming;
    public Action<bool>? Approval;
    // Voice stop: true while Clicky is talking, and how to make it stop.
    public Func<bool>? Speaking;
    public Action? StopRequested;

    // The yes and no phrases follow Open Ultron, src/ultron/server/ultron_brain.py (_YES, _NO), Apache 2.0.
    static readonly Regex YesRx = new(@"^\W*(yes|yeah|yep|allow( it)?|ok(ay)?|sure|go ahead|confirm(ed)?|do it)\b[\s.!,]*(please|clicky)?[\s.!]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex NoRx = new(@"^\W*(no|nope|nah|deny|cancel|stop|don'?t)\b[\s\w]{0,12}[\s.!]*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // "Clicky, stop": both words are needed, so Clicky's own voice from the speakers doesn't stop it.
    static readonly Regex StopRx = new(@"\bclick(y|ie|ey)\b.{0,12}\b(stop|quiet|enough)\b|\b(stop|quiet|enough)\b.{0,12}\bclick(y|ie|ey)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
            health ??= new System.Threading.Timer(_ => CheckHealth(), null, 6000, 6000);
            Log("listening on device " + wave.DeviceNumber + " of " + WaveInEvent.DeviceCount);
        }
        catch (Exception ex) { Log("start failed: " + ex.Message); wave?.Dispose(); wave = null; }
    }

    // After sleep, a device change or another app taking the microphone, Windows can leave the stream dead (no data, or only digital silence).
    // If that lasts a few seconds, open the microphone again.
    void CheckHealth()
    {
        try
        {
            if (wave == null) return;
            bool stalled = Environment.TickCount64 - lastFrameTicks > 4000;
            bool silent = windowPeak == 0;
            windowPeak = 0;
            zeroWindows = silent ? zeroWindows + 1 : 0;
            if (stalled || zeroWindows >= 2)
            {
                Log(stalled ? "microphone stream stalled: reopening" : "microphone gave only silence: reopening");
                zeroWindows = 0;
                Stop(false); Start();
            }
        }
        catch { }
    }

    public void Stop(bool endSession = true)
    {
        if (endSession) EndSession();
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
        double r0 = Rms(frame, n);
        if (sessionActive) Level?.Invoke(blocked() || working ? 0 : r0); peak = Math.Max(peak, r0); windowPeak = Math.Max(windowPeak, r0); lastFrameTicks = Environment.TickCount64;
        if (++frames >= 40) { Log($"level peak={peak:0.0000} noise={noise:0.0000} thr={Math.Max(0.005, noise * 5):0.0000} blocked={blocked()} working={working}"); peak = 0; frames = 0; }
        bool talking = Speaking?.Invoke() == true;
        bool approving = settings.VoiceApproval && Confirming?.Invoke() == true && !talking;
        bool stopping = settings.VoiceStop && talking;
        if (stopping) { ListenForStop(frame, r0); return; }
        if (!approving && (blocked() || working)) { phrase.Clear(); preRoll.Clear(); inSpeech = false; loudRun = quietRun = 0; return; }

        double rms = Rms(frame, n);
        // Quiet voices must still count: the speech threshold stays low however the room noise estimate drifts.
        double threshold = Math.Clamp(noise * 4, 0.005, 0.010);
        bool loud = inSpeech ? rms > threshold * 0.6 : rms > threshold;
        if (!inSpeech && !loud) noise = Math.Min(0.004, noise * 0.97 + rms * 0.03); // follow the room's background level

        if (!inSpeech)
        {
            preRoll.Enqueue(frame);
            while (preRoll.Count > 10) preRoll.Dequeue();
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
        // About 1 s of quiet ends a phrase (1.4 s while waiting for your request, so a thinking pause does not cut the sentence).
        int endFrames = sessionActive ? 28 : 20;
        if (quietRun >= endFrames || phrase.Count > maxBytes)
        {
            var data = phrase.ToArray();
            phrase.Clear(); inSpeech = false; loudRun = quietRun = 0;
            Log($"phrase ended, {data.Length / 32000.0:0.0}s");
            if (approving) _ = Task.Run(() => HandleApproval(data));
            else if (data.Length >= 16000 * 2 * 6 / 10) { working = true; _ = Task.Run(() => Handle(data)); }
        }
    }

    async Task HandleApproval(byte[] pcm)
    {
        try
        {
            var text = (await WhisperServer.TranscribeAsync(pcm, "Yes. No.")).Trim();
            if (Confirming?.Invoke() != true) return;
            if (YesRx.IsMatch(text)) Approval?.Invoke(true);
            else if (NoRx.IsMatch(text)) Approval?.Invoke(false);
        }
        catch (Exception ex) { Log("approval error: " + ex.Message); }
    }

    // While Clicky talks, short stretches of loud sound are checked for "Clicky, stop".
    readonly List<byte> stopBuffer = new();
    bool checkingStop;
    void ListenForStop(byte[] frame, double level)
    {
        phrase.Clear(); preRoll.Clear(); inSpeech = false; loudRun = quietRun = 0;
        stopBuffer.AddRange(frame);
        int window = 16000 * 2 * 2; // two seconds, checked every second
        if (stopBuffer.Count < window) return;
        var data = stopBuffer.ToArray();
        stopBuffer.RemoveRange(0, window / 2);
        if (checkingStop || level < 0.01) return;
        checkingStop = true;
        _ = Task.Run(async () =>
        {
            try { if (StopRx.IsMatch(await WhisperServer.TranscribeAsync(data, "Clicky, stop."))) StopRequested?.Invoke(); }
            catch (Exception ex) { Log("stop check error: " + ex.Message); }
            finally { checkingStop = false; }
        });
    }

    // A conversation: after "Hey Clicky", everything you say is a request until you stop, say goodbye, or 45 quiet seconds pass.
    const int SessionSeconds = 45;
    // Gives Whisper the kind of requests to expect, so the first word is not lost or garbled.
    const string SessionHint = "Where is the battery icon? What's my battery percentage? Open Spotify. Find the folder. Where is the Start button?";
    volatile bool sessionActive;
    public bool InSession => sessionActive;
    public Action<double>? Level;
    static readonly Regex EndRx = new("^(thanks?,? )?(that.?s all|goodbye|bye bye|stop listening|go to sleep|never ?mind|that will be all|that.?s it)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    System.Threading.Timer? sessionTimer;

    void StartSession()
    {
        awaitUntil = DateTime.Now.AddSeconds(SessionSeconds);
        if (!sessionActive) { sessionActive = true; Awake?.Invoke(true); }
        sessionTimer ??= new System.Threading.Timer(_ => SessionTick(), null, 1000, 1000);
    }

    void EndSession()
    {
        awaitUntil = DateTime.MinValue;
        if (sessionActive) { sessionActive = false; Awake?.Invoke(false); }
    }

    void SessionTick()
    {
        try
        {
            if (!sessionActive) return;
            // Never expire while Clicky is thinking or speaking.
            if (blocked() || working) awaitUntil = DateTime.Now.AddSeconds(SessionSeconds);
            else if (DateTime.Now >= awaitUntil) EndSession();
        }
        catch { }
    }

    async Task Handle(byte[] pcm)
    {
        try
        {
            bool waiting = sessionActive;
            // Short phrases are most likely just the name, so give Whisper the spelling; longer ones are transcribed plainly.
            string text = await WhisperServer.TranscribeAsync(pcm, waiting ? SessionHint : (pcm.Length < 32000 * 22 / 10 ? "Hey Clicky." : null));
            Log($"heard ({pcm.Length / 32000.0:0.0}s): {text}");
            if (string.IsNullOrWhiteSpace(text)) return;
            text = text.Trim();
            // Whisper invents these phrases from silence and noise. They are never requests.
            if (text.Contains("Open Spotify. Find the folder")) { Log("ignored (hint echo)"); return; }
            if (Junk.IsMatch(text)) { Log("ignored (noise): " + text); return; }
            var m = WakeRx.Match(text);
            bool bare = false;
            if (!m.Success) { m = BareRx.Match(text); bare = m.Success; }
            // "Hey Clicky" counts anywhere in the phrase (a video or a person may talk just before it); a bare "Clicky" only at the start.
            if (m.Success && (!bare || m.Index <= 12))
            {
                string rest = text[(m.Index + m.Length)..].Trim(' ', ',', '.', '!', '?');
                StartSession();
                if (rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length >= 2) await onCommand(rest);
                else Speak?.Invoke("I'm listening.");
                if (sessionActive) awaitUntil = DateTime.Now.AddSeconds(SessionSeconds);
                return;
            }
            if (!waiting) return;
            if (EndRx.IsMatch(text)) { EndSession(); Speak?.Invoke("Okay, I'll stop listening."); return; }
            if (Companion.Noise(text)) return;
            awaitUntil = DateTime.Now.AddSeconds(SessionSeconds);
            await onCommand(text);
            if (sessionActive) awaitUntil = DateTime.Now.AddSeconds(SessionSeconds);
        }
        catch (Exception ex) { Log("error: " + ex.Message); }
        finally { working = false; }
    }
}
