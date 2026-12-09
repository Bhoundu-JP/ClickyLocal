using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Recognition;
using NAudio.Wave;

namespace ClickyLocal;

public sealed class Recorder
{
    WaveInEvent? wave;
    MemoryStream? buffer;

    public int Device { get; set; }

    public bool Start()
    {
        if (WaveInEvent.DeviceCount == 0) return false;
        buffer = new MemoryStream();
        wave = new WaveInEvent
        {
            DeviceNumber = Device >= 0 && Device < WaveInEvent.DeviceCount ? Device : 0,
            WaveFormat = new WaveFormat(16000, 16, 1),
            BufferMilliseconds = 50
        };
        wave.DataAvailable += (_, e) => buffer?.Write(e.Buffer, 0, e.BytesRecorded);
        wave.StartRecording();
        return true;
    }

    public byte[] Stop()
    {
        try { wave?.StopRecording(); } catch { }
        wave?.Dispose();
        wave = null;
        var data = buffer?.ToArray() ?? Array.Empty<byte>();
        buffer = null;
        return data;
    }
}

public static class Transcriber
{
    public static System.Threading.Tasks.Task<string> TranscribeAsync(byte[] pcm16kMono) =>
        WhisperServer.Available && pcm16kMono.Length >= 16000
            ? WhisperServer.TranscribeAsync(pcm16kMono)
            : System.Threading.Tasks.Task.Run(() => Transcribe(pcm16kMono));

    // Fallback: offline Windows speech recognition, used when no Whisper model is installed.
    static string Transcribe(byte[] pcm16kMono)
    {
        if (pcm16kMono.Length < 16000) return "";
        var info = SpeechRecognitionEngine.InstalledRecognizers()
            .FirstOrDefault(r => r.Culture.Name == CultureInfo.CurrentUICulture.Name)
            ?? SpeechRecognitionEngine.InstalledRecognizers().FirstOrDefault();
        if (info == null) return "";
        using var engine = new SpeechRecognitionEngine(info);
        engine.LoadGrammar(new DictationGrammar());
        using var ms = new MemoryStream(pcm16kMono);
        engine.SetInputToAudioStream(ms, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        var result = engine.Recognize();
        return result?.Text ?? "";
    }
}
