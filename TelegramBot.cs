using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;
using Microsoft.Win32;

namespace ClickyLocal;

// Set while a request that came from the phone is being handled. It flows with the async calls,
// so that request is answered in Telegram instead of out loud on the PC.
public sealed class RemoteContext
{
    static readonly AsyncLocal<RemoteContext?> current = new();
    public static RemoteContext? Current { get => current.Value; set => current.Value = value; }

    public Func<string, Task<bool>> Confirm = _ => Task.FromResult(false);
    public string Reply = "";
    public string Status = "";
    public string Channel = "Telegram";

    // Whether the PC is locked, in which case the Allow / Deny panel can't be seen.
    public static volatile bool PcLocked;
    static bool watching;

    public static void WatchLock()
    {
        if (watching) return;
        watching = true;
        SystemEvents.SessionSwitch += (_, e) =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) PcLocked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock) PcLocked = false;
        };
    }
}

// Talk to Clicky from your phone. Long polling only, so no port is opened on this PC.
// The voice-note round trip follows Open Ultron, src/ultron/channels/telegram.py (Apache 2.0).
public static class TelegramBot
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(70) };
    static Settings settings = null!;
    static Func<string, Func<string, Task<bool>>, Task<string>> ask = null!;
    static Func<string, Task<bool>> pcConfirm = null!;
    static PiperTts? voice;
    static CancellationTokenSource? cts;
    static readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> buttons = new();
    static readonly SemaphoreSlim oneAtATime = new(1, 1);
    static int wrongCodes;

    // Shown in Settings. You send it once to the bot, so a stranger who finds the bot can't claim it.
    public static string PairingCode { get; } = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    public static string State { get; private set; } = "Off";

    static string Token => Secret.Unprotect(settings.TelegramTokenProtected);

    public static void Init(Settings s, Func<string, Func<string, Task<bool>>, Task<string>> handler, Func<string, Task<bool>> confirmOnPc)
    {
        settings = s; ask = handler; pcConfirm = confirmOnPc;
    }

    public static void Restart()
    {
        Stop();
        if (!settings.TelegramEnabled || Token.Length == 0) return;
        RemoteContext.WatchLock();
        cts = new CancellationTokenSource();
        var token = cts.Token;
        State = "Connecting...";
        _ = Task.Run(() => Poll(token));
    }

    public static void Stop() { cts?.Cancel(); cts = null; State = "Off"; }

    static async Task<JsonNode?> Call(string method, JsonObject body, CancellationToken ct = default)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"https://api.telegram.org/bot{Token}/{method}", content, ct);
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (json?["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException("Telegram: " + (json?["description"]?.GetValue<string>() ?? "request failed"));
        return json["result"];
    }

    public static Task Send(string text) =>
        settings?.TelegramEnabled == true && settings.TelegramChatId != 0 && text.Length > 0
            ? Safe(Call("sendMessage", new JsonObject { ["chat_id"] = settings.TelegramChatId, ["text"] = text.Length > 4000 ? text[..4000] : text }))
            : Task.CompletedTask;

    static async Task Safe(Task t)
    {
        // The address contains the bot token, so only the kind of error is logged.
        try { await t; } catch (Exception ex) { Log.Write(settings, "telegram: " + (ex is InvalidOperationException ? ex.Message : ex.GetType().Name)); }
    }

    static async Task Poll(CancellationToken ct)
    {
        long offset = 0;
        bool first = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Messages sent while Clicky was closed are skipped, so an old command doesn't run by surprise.
                var updates = await Call("getUpdates", new JsonObject { ["offset"] = first ? -1 : offset, ["timeout"] = first ? 0 : 50 }, ct) as JsonArray;
                State = settings.TelegramChatId == 0 ? "Waiting for /start " + PairingCode : "Connected to your chat";
                foreach (var u in updates ?? new JsonArray())
                {
                    offset = u!["update_id"]!.GetValue<long>() + 1;
                    if (!first) Handle(u.DeepClone());
                }
                first = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                State = ex is InvalidOperationException ? ex.Message : "Can't reach Telegram";
                Log.Write(settings, "telegram: " + State);
                try { await Task.Delay(10000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    static void Handle(JsonNode update)
    {
        if (update["callback_query"] is { } press)
        {
            if (press["message"]?["chat"]?["id"]?.GetValue<long>() != settings.TelegramChatId) return;
            var parts = (press["data"]?.GetValue<string>() ?? "").Split(':');
            if (parts.Length == 2 && buttons.TryRemove(parts[1], out var tcs)) tcs.TrySetResult(parts[0] == "yes");
            _ = Safe(Call("answerCallbackQuery", new JsonObject { ["callback_query_id"] = press["id"]!.GetValue<string>() }));
            return;
        }

        var message = update["message"];
        if (message == null) return;
        long chat = message["chat"]?["id"]?.GetValue<long>() ?? 0;
        var text = message["text"]?.GetValue<string>() ?? "";
        bool isPrivate = message["chat"]?["type"]?.GetValue<string>() == "private";

        if (settings.TelegramChatId == 0 && isPrivate && text.StartsWith("/start ") && text.Trim() != "/start " + PairingCode) wrongCodes++;
        // Five wrong codes stop pairing until Clicky restarts, so the code can't be guessed.
        if (settings.TelegramChatId == 0 && wrongCodes < 5 && isPrivate && text.Trim() == "/start " + PairingCode)
        {
            settings.TelegramChatId = chat;
            settings.Save();
            State = "Connected to your chat";
            _ = Send("Paired. I'll only answer this chat now.");
            return;
        }
        if (chat != settings.TelegramChatId || !isPrivate)
        {
            Log.Write(settings, "telegram: ignored a message from another chat");
            return;
        }
        var voiceId = message["voice"]?["file_id"]?.GetValue<string>();
        if (voiceId == null && (text.Length == 0 || text.StartsWith("/start"))) return;
        _ = Task.Run(() => Safe(Answer(text, voiceId)));
    }

    static async Task Answer(string text, string? voiceId)
    {
        await oneAtATime.WaitAsync();
        try
        {
            if (voiceId != null)
            {
                var file = await Call("getFile", new JsonObject { ["file_id"] = voiceId });
                var audio = await Http.GetByteArrayAsync($"https://api.telegram.org/file/bot{Token}/{file!["file_path"]!.GetValue<string>()}");
                text = await WhisperServer.TranscribeAsync(Decode(audio));
                if (text.Length == 0) { await Send("Sorry, I couldn't make that out. Could you say it again?"); return; }
            }
            var reply = await ask(text, Approve);
            if (reply.Length == 0) reply = "Done.";
            if (voiceId != null && await SendVoice(reply)) return;
            await Send(reply);
        }
        finally { oneAtATime.Release(); }
    }

    // On the PC's panel normally; with buttons in Telegram when the PC is locked and the panel can't be seen.
    static async Task<bool> Approve(string what)
    {
        if (!RemoteContext.PcLocked)
        {
            await Send("Waiting for your Allow on the PC:\n" + what);
            return await pcConfirm(what);
        }
        var id = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        buttons[id] = tcs;
        var keys = new JsonArray { new JsonArray {
            new JsonObject { ["text"] = "Allow", ["callback_data"] = "yes:" + id },
            new JsonObject { ["text"] = "Deny", ["callback_data"] = "no:" + id } } };
        await Call("sendMessage", new JsonObject { ["chat_id"] = settings.TelegramChatId, ["text"] = what, ["reply_markup"] = new JsonObject { ["inline_keyboard"] = keys } });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2)));
        buttons.TryRemove(id, out _);
        return done == tcs.Task && await tcs.Task;
    }

    // Telegram voice notes are Opus in an Ogg file; Whisper wants 16 kHz mono samples.
    internal static byte[] Decode(byte[] ogg)
    {
        var decoder = OpusCodecFactory.CreateDecoder(48000, 1);
        using var input = new MemoryStream(ogg);
        var reader = new OpusOggReadStream(decoder, input);
        using var pcm = new MemoryStream();
        while (reader.HasNextPacket && pcm.Length < 16000 * 2 * 120)
        {
            var samples = reader.DecodeNextPacket();
            if (samples == null) continue;
            for (int i = 0; i + 2 < samples.Length; i += 3) // 48 kHz to 16 kHz
            {
                short s = (short)((samples[i] + samples[i + 1] + samples[i + 2]) / 3);
                pcm.WriteByte((byte)(s & 0xFF)); pcm.WriteByte((byte)((s >> 8) & 0xFF));
            }
        }
        return pcm.ToArray();
    }

    internal static byte[] Encode(byte[] pcm, int rate)
    {
        var samples = new short[pcm.Length / 2];
        Buffer.BlockCopy(pcm, 0, samples, 0, samples.Length * 2);
        using var ogg = new MemoryStream();
        var encoder = OpusCodecFactory.CreateEncoder(48000, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        var writer = new OpusOggWriteStream(encoder, ogg, inputSampleRate: rate, leaveOpen: true);
        writer.WriteSamples(samples, 0, samples.Length);
        writer.Finish();
        return ogg.ToArray();
    }

    static async Task<bool> SendVoice(string text)
    {
        try
        {
            voice ??= PiperTts.TryCreate(settings.Voice);
            if (voice == null) return false;
            var (pcm, rate) = await voice.RenderAsync(text.Length > 800 ? text[..800] : text);
            if (pcm.Length == 0) return false;
            var ogg = Encode(pcm, rate);
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(settings.TelegramChatId.ToString()), "chat_id");
            form.Add(new StringContent(text.Length > 1000 ? text[..1000] : text), "caption");
            var part = new ByteArrayContent(ogg);
            part.Headers.ContentType = new MediaTypeHeaderValue("audio/ogg");
            form.Add(part, "voice", "clicky.ogg");
            using var resp = await Http.PostAsync($"https://api.telegram.org/bot{Token}/sendVoice", form);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) { Log.Write(settings, "telegram voice: " + ex.GetType().Name); return false; }
    }
}
