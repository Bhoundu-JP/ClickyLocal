using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

// Talk to Clicky in a Discord direct message. Outgoing connection only, so no port is opened on this PC.
// Same rules as the Telegram bot: one paired person, private messages only, risky actions need approval.
public static class DiscordBot
{
    // Changed only by the developer check, which runs a fake Discord on this PC.
    internal static string Api = "https://discord.com/api/v10";
    internal static string Gateway = "wss://gateway.discord.gg/?v=10&encoding=json";
    internal static Action<Settings> Persist = s => s.Save();

    const int DirectMessages = 1 << 12, VoiceMessage = 1 << 13;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    static Settings settings = null!;
    static Func<string, Func<string, Task<bool>>, Task<string>> ask = null!;
    static Func<string, Task<bool>> pcConfirm = null!;
    static PiperTts? voice;
    static CancellationTokenSource? cts;
    static readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> buttons = new();
    static readonly SemaphoreSlim oneAtATime = new(1, 1);
    static int wrongCodes;

    public static string PairingCode { get; } = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
    public static string State { get; private set; } = "Off";

    static string Token => Secret.Unprotect(settings.DiscordTokenProtected);
    static bool Paired => settings.DiscordUserId.Length > 0;

    public static void Init(Settings s, Func<string, Func<string, Task<bool>>, Task<string>> handler, Func<string, Task<bool>> confirmOnPc)
    {
        settings = s; ask = handler; pcConfirm = confirmOnPc;
    }

    public static void Restart()
    {
        Stop();
        if (!settings.DiscordEnabled || Token.Length == 0) return;
        RemoteContext.WatchLock();
        cts = new CancellationTokenSource();
        var token = cts.Token;
        State = "Connecting...";
        _ = Task.Run(() => Run(token));
    }

    public static void Stop() { cts?.Cancel(); cts = null; State = "Off"; }

    // ---------- REST ----------

    static async Task<JsonNode?> Call(HttpMethod method, string path, Func<HttpContent?> content, bool retry = true)
    {
        using var req = new HttpRequestMessage(method, Api + path) { Content = content() };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bot", Token);
        req.Headers.UserAgent.ParseAdd("DiscordBot (https://localhost, 1.0)");
        using var resp = await Http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        if ((int)resp.StatusCode == 429 && retry)
        {
            double wait = JsonNode.Parse(text)?["retry_after"]?.GetValue<double>() ?? 1;
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, 30)));
            return await Call(method, path, content, false);
        }
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Discord answered {(int)resp.StatusCode}");
        return text.Length > 0 ? JsonNode.Parse(text) : null;
    }

    static Func<HttpContent> Json(JsonObject body) => () => new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

    // allowed_mentions stops a reply from pinging anyone.
    static JsonObject Message(string text) => new() { ["content"] = text, ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() } };

    static Task<JsonNode?> Post(JsonObject message) => Call(HttpMethod.Post, $"/channels/{settings.DiscordChannelId}/messages", Json(message));

    public static Task Send(string text) =>
        settings?.DiscordEnabled == true && Paired && text.Length > 0 ? Safe(SendAll(text)) : Task.CompletedTask;

    static async Task SendAll(string text)
    {
        // Discord allows 2000 characters in one message.
        for (int i = 0; i < text.Length && i < 8000; i += 2000) await Post(Message(text.Substring(i, Math.Min(2000, text.Length - i))));
    }

    static async Task Safe(Task t)
    {
        try { await t; } catch (Exception ex) { Log.Write(settings, "discord: " + (ex is InvalidOperationException ? ex.Message : ex.GetType().Name)); }
    }

    // ---------- Gateway ----------

    sealed class Session { public string Id = "", ResumeUrl = ""; public int? Sequence; }

    static async Task Run(CancellationToken ct)
    {
        var session = new Session();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await Connect(session, ct)) return; // a wrong token: trying again would not help
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                State = "Can't reach Discord";
                Log.Write(settings, "discord: " + ex.GetType().Name);
                try { await Task.Delay(10000, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    // One connection. Returns false when connecting again would be pointless.
    static async Task<bool> Connect(Session session, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sending = new SemaphoreSlim(1, 1);
        bool acknowledged = true;

        async Task SendFrame(int op, JsonNode? data)
        {
            var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["op"] = op, ["d"] = data }.ToJsonString());
            await sending.WaitAsync(link.Token);
            try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, link.Token); }
            finally { sending.Release(); }
        }

        async Task Heartbeat(int every)
        {
            try
            {
                await Task.Delay(Random.Shared.Next(every), link.Token);
                while (true)
                {
                    if (!acknowledged) { socket.Abort(); return; } // the connection is dead
                    acknowledged = false;
                    await SendFrame(1, session.Sequence);
                    await Task.Delay(every, link.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
        }

        bool resume = session.Id.Length > 0;
        await socket.ConnectAsync(new Uri(resume ? session.ResumeUrl : Gateway), link.Token);
        var buffer = new byte[16384];
        try
        {
            while (true)
            {
                using var frame = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), link.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                    {
                        int code = (int)(part.CloseStatus ?? 0);
                        if (code is 4004 or >= 4010 and <= 4014) { State = code == 4004 ? "Discord rejected the token" : $"Discord closed the connection ({code})"; return false; }
                        if (code is 4007 or 4009) session.Id = "";
                        return true;
                    }
                    frame.Write(buffer, 0, part.Count);
                    if (frame.Length > 1_000_000) return true;
                } while (!part.EndOfMessage);

                var message = JsonNode.Parse(Encoding.UTF8.GetString(frame.ToArray()));
                if (message == null) continue;
                if (message["s"] is { } number) session.Sequence = number.GetValue<int>();
                var data = message["d"];
                switch (message["op"]!.GetValue<int>())
                {
                    case 10: // hello
                        _ = Heartbeat(data!["heartbeat_interval"]!.GetValue<int>());
                        if (resume) await SendFrame(6, new JsonObject { ["token"] = Token, ["session_id"] = session.Id, ["seq"] = session.Sequence });
                        else await SendFrame(2, new JsonObject
                        {
                            ["token"] = Token,
                            ["intents"] = DirectMessages,
                            ["properties"] = new JsonObject { ["os"] = "windows", ["browser"] = "ClickyLocal", ["device"] = "ClickyLocal" }
                        });
                        break;
                    case 1: await SendFrame(1, session.Sequence); break;
                    case 11: acknowledged = true; break;
                    case 7: return true; // reconnect and resume
                    case 9: // the session can't be resumed
                        session.Id = ""; session.Sequence = null;
                        await Task.Delay(2000, link.Token);
                        return true;
                    case 0:
                        var kind = message["t"]?.GetValue<string>();
                        if (kind == "READY")
                        {
                            session.Id = data!["session_id"]!.GetValue<string>();
                            var url = data["resume_gateway_url"]?.GetValue<string>();
                            session.ResumeUrl = url == null ? Gateway : url.TrimEnd('/') + "/?v=10&encoding=json";
                        }
                        if (kind is "READY" or "RESUMED") State = Paired ? "Connected to your messages" : "Waiting for: pair " + PairingCode;
                        else if (kind == "MESSAGE_CREATE") await Handle(data!);
                        else if (kind == "INTERACTION_CREATE") await Press(data!);
                        break;
                }
            }
        }
        finally { link.Cancel(); }
    }

    static async Task Handle(JsonNode message)
    {
        var author = message["author"];
        var userId = author?["id"]?.GetValue<string>() ?? "";
        var channel = message["channel_id"]?.GetValue<string>() ?? "";
        if (author?["bot"]?.GetValue<bool>() == true || userId.Length == 0) return;
        bool isPrivate = message["guild_id"] == null;
        var text = (message["content"]?.GetValue<string>() ?? "").Trim();

        if (!Paired)
        {
            // "/..." is taken by Discord's own commands, so pairing is the plain words "pair 123456".
            if (!isPrivate || !text.StartsWith("pair ", StringComparison.OrdinalIgnoreCase)) return;
            // Five wrong codes stop pairing until Clicky restarts, so the code can't be guessed.
            if (text[5..].Trim() != PairingCode) { wrongCodes++; return; }
            if (wrongCodes >= 5) return;
            settings.DiscordUserId = userId;
            settings.DiscordChannelId = channel;
            Persist(settings);
            State = "Connected to your messages";
            await Send("Paired. I'll only answer you here.");
            return;
        }
        if (userId != settings.DiscordUserId || channel != settings.DiscordChannelId || !isPrivate)
        {
            if (isPrivate) Log.Write(settings, "discord: ignored a message from someone else");
            return;
        }

        bool spoken = ((message["flags"]?.GetValue<int>() ?? 0) & VoiceMessage) != 0;
        var audio = spoken ? (message["attachments"] as JsonArray)?.FirstOrDefault() : null;
        if (audio != null && (audio["size"]?.GetValue<long>() ?? 0) > 5_000_000) { await Send("That voice message is too long."); return; }
        var audioUrl = audio?["url"]?.GetValue<string>();
        if (audioUrl == null && text.Length == 0) return;
        _ = Task.Run(() => Safe(Answer(text, audioUrl)));
    }

    static async Task Press(JsonNode press)
    {
        var userId = press["user"]?["id"]?.GetValue<string>() ?? press["member"]?["user"]?["id"]?.GetValue<string>();
        if (!Paired || userId != settings.DiscordUserId) return;
        var parts = (press["data"]?["custom_id"]?.GetValue<string>() ?? "").Split(':');
        if (parts.Length != 2) return;
        bool allowed = parts[0] == "yes";
        var note = "This request has expired.";
        if (buttons.TryRemove(parts[1], out var tcs))
        {
            note = allowed ? "Allowed." : "Denied.";
            tcs.TrySetResult(allowed);
        }
        // Type 7 rewrites the message and removes the buttons.
        await Safe(Call(HttpMethod.Post, $"/interactions/{press["id"]!.GetValue<string>()}/{press["token"]!.GetValue<string>()}/callback",
            Json(new JsonObject { ["type"] = 7, ["data"] = new JsonObject { ["content"] = note, ["components"] = new JsonArray() } })));
    }

    static async Task Answer(string text, string? audioUrl)
    {
        await oneAtATime.WaitAsync();
        try
        {
            if (audioUrl != null)
            {
                // Only Discord's own file servers, or the fake one during the developer check.
                var host = new Uri(audioUrl).Host;
                if (host is not ("cdn.discordapp.com" or "media.discordapp.net") && host != new Uri(Api).Host) return;
                text = await WhisperServer.TranscribeAsync(TelegramBot.Decode(await Http.GetByteArrayAsync(audioUrl)));
                if (text.Length == 0) { await Send("Sorry, I couldn't make that out. Could you say it again?"); return; }
            }
            var reply = await ask(text, Approve);
            if (reply.Length == 0) reply = "Done.";
            if (audioUrl != null && await SendVoice(reply)) return;
            await Send(reply);
        }
        finally { oneAtATime.Release(); }
    }

    // On the PC's panel normally; with buttons in Discord when the PC is locked and the panel can't be seen.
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
        var message = Message(what.Length > 2000 ? what[..2000] : what);
        message["components"] = new JsonArray { new JsonObject { ["type"] = 1, ["components"] = new JsonArray {
            new JsonObject { ["type"] = 2, ["style"] = 3, ["label"] = "Allow", ["custom_id"] = "yes:" + id },
            new JsonObject { ["type"] = 2, ["style"] = 4, ["label"] = "Deny", ["custom_id"] = "no:" + id } } } };
        await Post(message);
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(2)));
        buttons.TryRemove(id, out _);
        return done == tcs.Task && await tcs.Task;
    }

    // The reply as text, with the spoken version attached as an audio file.
    static async Task<bool> SendVoice(string text)
    {
        try
        {
            voice ??= PiperTts.TryCreate(settings.Voice);
            if (voice == null) return false;
            var (pcm, rate) = await voice.RenderAsync(text.Length > 800 ? text[..800] : text);
            if (pcm.Length == 0) return false;
            var ogg = TelegramBot.Encode(pcm, rate);
            var message = Message(text.Length > 2000 ? text[..2000] : text);
            await Call(HttpMethod.Post, $"/channels/{settings.DiscordChannelId}/messages", () =>
            {
                var file = new ByteArrayContent(ogg);
                file.Headers.ContentType = new MediaTypeHeaderValue("audio/ogg");
                return new MultipartFormDataContent { { new StringContent(message.ToJsonString()), "payload_json" }, { file, "files[0]", "clicky.ogg" } };
            });
            return true;
        }
        catch (Exception ex) { Log.Write(settings, "discord voice: " + ex.GetType().Name); return false; }
    }
}
