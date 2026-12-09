using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ClickyLocal;

// The link between Clicky and the Chrome extension. Clicky listens on this PC only (127.0.0.1); the extension connects to it.
// Both sides prove they know a shared secret without sending it, so a stranger on the PC can neither command Chrome nor pose as the extension.
public static class BrowserBridge
{
    static TcpListener? listener;
    static CancellationTokenSource? cts;
    static Settings settings = null!;
    static WebSocket? socket;
    static readonly SemaphoreSlim sendLock = new(1, 1);
    static readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> pending = new();
    static int nextId;

    // Only the developer self-test sets this, so a test client without a browser's Origin header can connect.
    public static bool AllowMissingOriginForTest { get; set; }

    public static bool Connected => socket is { State: WebSocketState.Open };
    public static string Version { get; private set; } = "";
    public static event Action? StatusChanged;

    public static string ExtensionFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "chrome-extension");

    // Copies the extension next to Clicky's other data and writes the port and secret it needs into config.json.
    public static void PrepareExtension(Settings s)
    {
        if (s.BrowserToken.Length < 32)
        {
            s.BrowserToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            s.Save();
        }
        try
        {
            var src = Path.Combine(AppContext.BaseDirectory, "extension");
            if (!Directory.Exists(src)) src = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "extension-src"); // unpacked from the exe
            Directory.CreateDirectory(ExtensionFolder);
            if (Directory.Exists(src))
                foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(ExtensionFolder, Path.GetRelativePath(src, f));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(f, target, true);
                }
            File.WriteAllText(Path.Combine(ExtensionFolder, "config.json"),
                new JsonObject { ["port"] = s.BrowserPort, ["token"] = s.BrowserToken }.ToJsonString());
        }
        catch { }
    }

    public static void Start(Settings s)
    {
        settings = s;
        if (!s.BrowserEnabled || listener != null) return;
        PrepareExtension(s);
        try
        {
            listener = new TcpListener(IPAddress.Loopback, s.BrowserPort);
            listener.Start();
            cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoop(cts.Token));
        }
        catch { listener = null; }
    }

    public static void Stop()
    {
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        listener = null;
        try { socket?.Abort(); } catch { }
        socket = null;
    }

    static async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener!.AcceptTcpClientAsync(ct); }
            catch { return; }
            _ = Task.Run(() => HandleClient(client, ct));
        }
    }

    static string Hmac(string label, string nonce) =>
        Convert.ToHexString(new HMACSHA256(Encoding.UTF8.GetBytes(settings.BrowserToken)).ComputeHash(Encoding.UTF8.GetBytes(label + nonce))).ToLowerInvariant();

    static async Task<string?> ReadHeaders(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sb.Length < 8192 && DateTime.UtcNow < deadline)
        {
            if (await stream.ReadAsync(buf.AsMemory(0, 1)) == 0) return null;
            sb.Append((char)buf[0]);
            if (sb.Length >= 4 && sb.ToString(sb.Length - 4, 4) == "\r\n\r\n") return sb.ToString();
        }
        return null;
    }

    static async Task HandleClient(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        var stream = client.GetStream();
        WebSocket? ws = null;
        try
        {
            var head = await ReadHeaders(stream);
            if (head == null) return;
            var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            string Header(string name) => lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim()).FirstOrDefault() ?? "";

            // Only a browser extension may connect: a web page in any browser carries a different Origin.
            var origin = Header("Origin");
            var key = Header("Sec-WebSocket-Key");
            bool originOk = origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) || (AllowMissingOriginForTest && origin.Length == 0);
            if (!Header("Upgrade").Equals("websocket", StringComparison.OrdinalIgnoreCase) || key.Length == 0 || !originOk)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                return;
            }
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(20) });

            // Mutual proof: Clicky shows it knows the secret first, then the extension answers in kind.
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            await SendRaw(ws, new JsonObject { ["type"] = "challenge", ["nonce"] = nonce, ["proof"] = Hmac("clicky:", nonce) });
            var hello = await ReceiveJson(ws, TimeSpan.FromSeconds(10));
            var mac = hello?["mac"]?.GetValue<string>() ?? "";
            if (hello?["type"]?.GetValue<string>() != "hello" ||
                !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(mac), Encoding.UTF8.GetBytes(Hmac("ext:", nonce))))
            {
                await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "bad credentials", CancellationToken.None);
                return;
            }

            Version = hello["version"]?.GetValue<string>() ?? "";
            var old = socket;
            socket = ws;
            try { old?.Abort(); } catch { }
            StatusChanged?.Invoke();

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var msg = await ReceiveJson(ws, null);
                if (msg == null) break;
                if (msg["type"]?.GetValue<string>() == "ping") continue;
                if (msg["id"] is JsonNode idNode && pending.TryRemove(idNode.GetValue<int>(), out var tcs)) tcs.TrySetResult(msg);
            }
        }
        catch { }
        finally
        {
            if (ws != null && ReferenceEquals(socket, ws)) { socket = null; Version = ""; StatusChanged?.Invoke(); foreach (var p in pending.Values) p.TrySetResult(null); }
            try { ws?.Abort(); } catch { }
        }
    }

    static async Task SendRaw(WebSocket ws, JsonObject obj)
    {
        await sendLock.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(obj.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { sendLock.Release(); }
    }

    static async Task<JsonNode?> ReceiveJson(WebSocket ws, TimeSpan? timeout)
    {
        using var cts = timeout is { } t ? new CancellationTokenSource(t) : new CancellationTokenSource();
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, r.Count);
                if (ms.Length > 8_000_000) return null;
            } while (!r.EndOfMessage);
            return JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()));
        }
        catch { return null; }
    }

    // Sends one command to the extension and waits for its answer. Returns the "result" object, or throws with the extension's error.
    public static async Task<JsonNode?> CallAsync(string cmd, JsonObject? args = null, int timeoutSeconds = 30)
    {
        var ws = socket;
        if (ws is not { State: WebSocketState.Open }) throw new InvalidOperationException(NotConnectedMessage);
        int id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        await SendRaw(ws, new JsonObject { ["id"] = id, ["cmd"] = cmd, ["args"] = args ?? new JsonObject() });
        var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
        if (done != tcs.Task) { pending.TryRemove(id, out _); throw new TimeoutException("Chrome didn't answer in time."); }
        var msg = await tcs.Task;
        if (msg == null) throw new InvalidOperationException("Chrome disconnected.");
        if (msg["ok"]?.GetValue<bool>() != true) throw new InvalidOperationException(msg["error"]?.GetValue<string>() ?? "Chrome reported an error.");
        return msg["result"];
    }

    public const string NotConnectedMessage = "Chrome isn't connected to Clicky. Open Settings > Chrome and add the extension first.";
}
