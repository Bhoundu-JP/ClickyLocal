using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

// "--selftest-job eval:discord": the bot talks to a fake Discord on this PC. Nothing is saved and nothing leaves the machine.
public static partial class EvalChecks
{
    static async Task<string> Discord()
    {
        const string root = "http://127.0.0.1:48921";
        var listener = new HttpListener();
        listener.Prefixes.Add(root + "/");
        listener.Start();

        var report = new StringBuilder();
        var posts = new List<string>();      // bodies the bot sent over REST
        var frames = new List<JsonNode>();   // frames the bot sent over the gateway
        WebSocket? socket = null;
        byte[] audio = Array.Empty<byte>();
        int connections = 0, sequence = 0, failed = 0;

        async Task Push(int op, JsonNode? data, string? type = null)
        {
            var frame = new JsonObject { ["op"] = op, ["d"] = data };
            if (type != null) { frame["t"] = type; frame["s"] = ++sequence; }
            await socket!.SendAsync(Encoding.UTF8.GetBytes(frame.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        async Task Gateway(HttpListenerContext context)
        {
            socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            connections++;
            await Push(10, new JsonObject { ["heartbeat_interval"] = 1000 });
            var buffer = new byte[16384];
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    var got = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                    if (got.MessageType == WebSocketMessageType.Close) break;
                    var frame = JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, got.Count))!;
                    lock (frames) frames.Add(frame);
                    int op = frame["op"]!.GetValue<int>();
                    if (op == 1) await Push(11, null);
                    else if (op == 2) await Push(0, new JsonObject { ["session_id"] = "s1", ["resume_gateway_url"] = "ws://127.0.0.1:48921/gw" }, "READY");
                    else if (op == 6) await Push(0, new JsonObject(), "RESUMED");
                }
            }
            catch (WebSocketException) { }
        }

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext c;
                try { c = await listener.GetContextAsync(); } catch (Exception) { return; }
                if (c.Request.IsWebSocketRequest) { _ = Gateway(c); continue; }
                using var reader = new StreamReader(c.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                byte[] answer = Encoding.UTF8.GetBytes("{}");
                if (c.Request.Url!.AbsolutePath == "/voice.ogg") answer = audio;
                else lock (posts) posts.Add(c.Request.Url.AbsolutePath + " " + body);
                await c.Response.OutputStream.WriteAsync(answer);
                c.Response.Close();
            }
        });

        void Check(string what, bool ok) { if (!ok) failed++; report.AppendLine((ok ? "ok   " : "FAIL ") + what); }
        async Task<bool> Until(Func<bool> done, int seconds = 10)
        {
            for (int i = 0; i < seconds * 20 && !done(); i++) await Task.Delay(50);
            return done();
        }
        bool Posted(string text) { lock (posts) return posts.Any(p => p.Contains(text)); }
        bool Framed(int op) { lock (frames) return frames.Any(f => f["op"]!.GetValue<int>() == op); }
        Task Say(string user, string text, bool server = false, int flags = 0, JsonArray? files = null)
        {
            var message = new JsonObject { ["author"] = new JsonObject { ["id"] = user }, ["channel_id"] = "dm-" + user, ["content"] = text, ["flags"] = flags, ["attachments"] = files ?? new JsonArray() };
            if (server) message["guild_id"] = "g1";
            return Push(0, message, "MESSAGE_CREATE");
        }
        Task Click(string user, string id) => Push(0, new JsonObject { ["id"] = "i1", ["token"] = "t1", ["user"] = new JsonObject { ["id"] = user }, ["data"] = new JsonObject { ["custom_id"] = id } }, "INTERACTION_CREATE");

        var asked = new List<string>();
        var approvals = new List<bool>();
        var s = new Settings { DiscordEnabled = true, DebugLog = false, DiscordTokenProtected = Secret.Protect("test-token") };
        DiscordBot.Api = root + "/api";
        DiscordBot.Gateway = "ws://127.0.0.1:48921/gw";
        DiscordBot.Persist = _ => { };
        DiscordBot.Init(s, async (text, confirm) =>
        {
            lock (asked) asked.Add(text);
            if (text == "lock it") approvals.Add(await confirm("Discord request: lock?"));
            return "reply to " + text;
        }, _ => Task.FromResult(false));

        try
        {
            DiscordBot.Restart();
            Check("signs in with the token and the direct-message intent only", await Until(() => Framed(2)) && frames.First(f => f["op"]!.GetValue<int>() == 2)["d"]!["intents"]!.GetValue<int>() == 4096);
            Check("sends heartbeats", await Until(() => Framed(1), 5));

            await Say("owner", "pair 000000");
            await Say("owner", "pair " + DiscordBot.PairingCode, server: true);
            await Task.Delay(300);
            Check("a wrong code or a server message doesn't pair", s.DiscordUserId == "");
            await Say("owner", "pair " + DiscordBot.PairingCode);
            Check("the right code pairs", await Until(() => Posted("Paired.")) && s.DiscordUserId == "owner");

            await Say("stranger", "open notepad");
            await Say("owner", "open notepad", server: true);
            await Say("owner", "hello there");
            Check("answers the paired person", await Until(() => Posted("reply to hello there")));
            Check("ignores strangers and server channels", asked.Count == 1);

            RemoteContext.PcLocked = true;
            await Say("owner", "lock it");
            Check("locked PC: shows Allow / Deny buttons", await Until(() => Posted("\"custom_id\":\"yes:")));
            string id;
            lock (posts) { var p = posts.Last(x => x.Contains("\"custom_id\":\"yes:")); int at = p.IndexOf("yes:", StringComparison.Ordinal); id = p.Substring(at + 4, 12); }
            await Click("stranger", "yes:" + id);
            await Task.Delay(300);
            Check("a stranger's button press does nothing", approvals.Count == 0);
            await Click("owner", "yes:" + id);
            Check("the owner's press approves", await Until(() => approvals.Count == 1) && approvals[0]);
            RemoteContext.PcLocked = false;

            var tts = PiperTts.TryCreate();
            if (tts == null) report.AppendLine("skip voice message: no Piper voice");
            else
            {
                WhisperServer.Start("en");
                var (pcm, rate) = await tts.RenderAsync("What is the capital of France?");
                audio = TelegramBot.Encode(pcm, rate);
                await Say("owner", "", flags: 1 << 13, files: new JsonArray { new JsonObject { ["url"] = root + "/voice.ogg", ["size"] = audio.Length } });
                Check("voice message: transcribed", await Until(() => asked.Any(a => a.Contains("capital of France")), 40));
                Check("voice message: answered with an audio file", await Until(() => Posted("filename=clicky.ogg"), 40));
                WhisperServer.Stop();
            }

            await Push(7, null);
            await socket!.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            Check("reconnects and resumes", await Until(() => Framed(6)) && connections == 2);
        }
        finally { DiscordBot.Stop(); listener.Stop(); }

        report.AppendLine(failed == 0 ? "discord: all passed" : $"discord: {failed} failed");
        return report.ToString();
    }
}
