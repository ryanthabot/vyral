using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VyralBot.Integrations.Obs.WebSocket;
using Xunit;

namespace VyralBot.UI.Tests;

public class ObsWebSocketClientTests
{
    // ---------- ObsWebSocketAuth ----------

    [Fact]
    public void ComputeAuthentication_MatchesIndependentImplementation()
    {
        // Independent re-implementation of the obs-websocket 5 chain:
        // base64(SHA256(base64(SHA256(password + salt)) + challenge)), UTF-8 throughout.
        static string Expected(string password, string salt, string challenge)
        {
            var inner = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
            return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(inner + challenge)));
        }

        var actual = ObsWebSocketAuth.ComputeAuthentication("s3cret", "c2FsdA==", "Y2hhbGw=");

        Assert.Equal(Expected("s3cret", "c2FsdA==", "Y2hhbGw="), actual);
        Assert.Equal(32, Convert.FromBase64String(actual).Length);
    }

    // ---------- ObsWebSocketConfigReader ----------

    [Fact]
    public void ConfigReader_ReadsDocumentedKeys()
    {
        using var dir = new TempConfigDir();
        File.WriteAllText(Path.Combine(dir.FullPath, "config.json"),
            """{"server_enabled": true, "server_port": 4456, "server_password": "stream-secret", "alert_unknown_key": 1}""");

        var config = ObsWebSocketConfigReader.Read(dir.FullPath);

        Assert.NotNull(config);
        Assert.Equal("stream-secret", config.Password);
        Assert.Equal(4456, config.Port);
        Assert.True(config.ServerEnabled);
    }

    [Fact]
    public void ConfigReader_NoPassword_StillParsesWithDefaults()
    {
        using var dir = new TempConfigDir();
        File.WriteAllText(Path.Combine(dir.FullPath, "config.json"), """{"server_enabled": false}""");

        var config = ObsWebSocketConfigReader.Read(dir.FullPath);

        Assert.NotNull(config);
        Assert.Null(config.Password);
        Assert.Equal(4455, config.Port);
        Assert.False(config.ServerEnabled);
    }

    [Fact]
    public void ConfigReader_MissingFile_ReturnsNull()
    {
        Assert.Null(ObsWebSocketConfigReader.Read(
            Path.Combine(Path.GetTempPath(), "vyralbot-missing-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void ConfigReader_CorruptJson_ReturnsNull()
    {
        using var dir = new TempConfigDir();
        File.WriteAllText(Path.Combine(dir.FullPath, "config.json"), """{ "server_password": "x", """);

        Assert.Null(ObsWebSocketConfigReader.Read(dir.FullPath));
    }

    // ---------- ObsWebSocketClient (no network) ----------

    [Fact]
    public async Task Client_NotConnected_GetCurrentReturnsNull()
    {
        using var client = new ObsWebSocketClient("whatever");

        var scene = await client.GetCurrentProgramSceneAsync();

        Assert.False(client.IsConnected);
        Assert.Null(scene);
    }

    // ---------- ObsWebSocketClient (loopback obs-websocket stand-in) ----------

    [Fact]
    public async Task Client_ConnectRefused_ThrowsFriendly()
    {
        // Issue #266: never probe-and-release a guessed port (another parallel
        // test/server could claim it in the gap). Hold a port-0 listener for
        // the whole test and reset every accepted connection — the client's
        // upgrade fails immediately with the same WebSocketException a refused
        // connect produces, on a real listener-assigned port.
        using var deadEnd = new ConnectionResetListener();
        using var client = new ObsWebSocketClient("pw", deadEnd.Port);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync());
        Assert.Contains("Could not reach OBS", ex.Message, StringComparison.Ordinal);
        Assert.Contains(deadEnd.Port.ToString(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_WrongPassword_ThrowsFriendly4009()
    {
        using var server = new FakeObsServer(rejectIdentify: true);
        await server.StartAsync();
        using var client = new ObsWebSocketClient("the-wrong-password", server.Port);
        var statuses = new List<ObsRemoteStatus>();
        client.StatusChanged += s => { lock (statuses) statuses.Add(s); };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync());

        Assert.Contains("4009", ex.Message, StringComparison.Ordinal);
        Assert.Contains("password", ex.Message, StringComparison.OrdinalIgnoreCase);
        // The password must never leak into an exception message.
        Assert.DoesNotContain("the-wrong-password", ex.Message, StringComparison.Ordinal);
        Assert.False(client.IsConnected);
        Assert.True(await WaitUntilAsync(() =>
        {
            lock (statuses) return statuses.Any(s => !s.Connected && s.Error is not null && s.Error.Contains("4009", StringComparison.Ordinal));
        }), "client never raised a disconnected status carrying the 4009 error");
    }

    [Fact]
    public async Task Client_Loopback_Connects_AnswersRequests_RaisesEvents()
    {
        using var server = new FakeObsServer();
        await server.StartAsync();
        using var client = new ObsWebSocketClient("right-password", server.Port);
        var statuses = new List<ObsRemoteStatus>();
        client.StatusChanged += s => { lock (statuses) statuses.Add(s); };

        await client.ConnectAsync();

        Assert.True(client.IsConnected);
        var scene = await client.GetCurrentProgramSceneAsync();
        if (scene is null)
        {
            lock (statuses)
                Assert.Fail("GetCurrentProgramSceneAsync returned null. Statuses: "
                            + string.Join(" | ", statuses.Select(s => $"{s.Connected}/{s.Error}")));
        }
        Assert.Equal("Game", scene);

        // Identify carried the expected authentication hash and rpcVersion.
        var expectedAuth = ObsWebSocketAuth.ComputeAuthentication("right-password", FakeObsServer.Salt, FakeObsServer.Challenge);
        var identify = Assert.Single(server.Snapshot(), m => m.StartsWith("""{"op":1,""", StringComparison.Ordinal));
        using (var identifyDoc = JsonDocument.Parse(identify))
        {
            Assert.Equal(1, identifyDoc.RootElement.GetProperty("d").GetProperty("rpcVersion").GetInt32());
            Assert.Equal(expectedAuth, identifyDoc.RootElement.GetProperty("d").GetProperty("authentication").GetString());
        }

        server.SendEvent("""{"op":5,"d":{"eventType":"CurrentProgramSceneChanged","eventData":{"sceneName":"Starting Soon"}}}""");
        server.SendEvent("""{"op":5,"d":{"eventType":"StreamStateChanged","eventData":{"outputActive":true,"outputState":"OBS_WEBSOCKET_OUTPUT_STARTED"}}}""");

        Assert.True(await WaitUntilAsync(() =>
        {
            lock (statuses) return statuses.Any(s => s.Connected && s.CurrentScene == "Starting Soon" && s.StreamActive);
        }), "client never applied both raised events (scene change + stream start)");
    }

    [Fact]
    public async Task Client_Loopback_FailingRequest_ThrowsComment()
    {
        using var server = new FakeObsServer();
        server.Responder = (requestType, requestId) => requestType == "SetCurrentProgramScene"
            ? FakeObsServer.Failure(requestId, 500, "Scene 'Nope' not found")
            : FakeObsServer.Success(requestId, "{}");
        await server.StartAsync();
        using var client = new ObsWebSocketClient("right-password", server.Port);
        await client.ConnectAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetCurrentProgramSceneAsync("Nope"));

        Assert.Equal("Scene 'Nope' not found", ex.Message);
    }

    [Fact]
    public async Task Client_Loopback_StartStreamWhileActive_NoThrowSurfacesComment()
    {
        using var server = new FakeObsServer();
        server.Responder = (requestType, requestId) => requestType == "StartStream"
            ? FakeObsServer.Failure(requestId, 500, "The stream is already active")
            : FakeObsServer.Success(requestId, "{}");
        await server.StartAsync();
        using var client = new ObsWebSocketClient("right-password", server.Port);
        var statuses = new List<ObsRemoteStatus>();
        client.StatusChanged += s => { lock (statuses) statuses.Add(s); };
        await client.ConnectAsync();

        await client.StartStreamAsync();

        Assert.True(await WaitUntilAsync(() =>
        {
            lock (statuses) return statuses.Any(s => s.Error is not null && s.Error.Contains("already active", StringComparison.OrdinalIgnoreCase));
        }), "client never surfaced the StartStream comment");
    }

    // ---------- ObsWebSocketClient: auto-reconnect / frame cap ----------

    [Fact]
    public async Task Client_AutoReconnect_RetriesUntilFreshPasswordAccepted()
    {
        using var server = new ResilientFakeObsServer("fresh-password");
        server.Start();

        // The "stored token": stale at first, edited (in OBS settings) right
        // after the first rejection — the retry must read it fresh per attempt.
        var storedPassword = "stale-password";
        using var client = new ObsWebSocketClient(() => storedPassword, server.Port, autoReconnect: true);

        // First connect is rejected with 4009 (stale password).
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync());
        Assert.Contains("4009", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("stale-password", ex.Message, StringComparison.Ordinal);

        storedPassword = "fresh-password"; // user fixed the password in OBS

        Assert.True(await WaitUntilAsync(() => client.IsConnected, 15000),
            $"client did not reconnect with the fresh password within 15s (connections seen: {server.ConnectionCount})");
        Assert.True(server.ConnectionCount >= 2);
    }

    [Fact]
    public async Task Client_AutoReconnect_UserDisconnect_CancelsRetryLoop()
    {
        using var server = new ResilientFakeObsServer("right-password");
        server.Start();
        using var client = new ObsWebSocketClient("right-password", server.Port, autoReconnect: true);
        await client.ConnectAsync();
        Assert.True(client.IsConnected);

        server.KillCurrentConnection(); // OBS "crashes" — schedules a retry
        Assert.True(await WaitUntilAsync(() => !client.IsConnected),
            "client never noticed the killed connection");

        await client.DisconnectAsync(); // user-initiated — must cancel the retry
        var count = server.ConnectionCount;

        // Watch, don't sleep: an uncancelled retry loop would reconnect after
        // its first backoff (production's is 1 s, this window is 2.6 s). Poll
        // the connection count and fail IMMEDIATELY (with diagnostics) the
        // moment a retry appears instead of blind-sleeping past it.
        var watchDeadline = Environment.TickCount64 + 2600;
        while (Environment.TickCount64 < watchDeadline)
        {
            var now = server.ConnectionCount;
            Assert.True(now == count,
                $"a reconnect retry survived the user disconnect: server saw {now} connection(s), expected {count} "
                + $"(client connected: {client.IsConnected}) — the retry loop was not cancelled");
            await Task.Delay(50);
        }

        Assert.Equal(count, server.ConnectionCount);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Client_OversizedInboundMessage_Dropped_ConnectionSurvives()
    {
        using var server = new ResilientFakeObsServer("right-password");
        server.Start();
        using var client = new ObsWebSocketClient("right-password", server.Port);
        var statuses = new List<ObsRemoteStatus>();
        client.StatusChanged += s => { lock (statuses) statuses.Add(s); };
        await client.ConnectAsync();

        // One 5 MiB single message (over the 4 MiB inbound cap) followed by a
        // legitimate event — the huge frame must be drained+dropped and the
        // connection must stay usable, not OOM or desync.
        await server.SendHugeMessageAsync(5 * 1024 * 1024);
        server.SendEvent("""{"op":5,"d":{"eventType":"CurrentProgramSceneChanged","eventData":{"sceneName":"Starting Soon"}}}""");

        Assert.True(await WaitUntilAsync(() =>
        {
            lock (statuses) return statuses.Any(s => s.Connected && s.CurrentScene == "Starting Soon");
        }, 10000), "client never raised a connected status with the post-flood scene within 10s");
        Assert.True(client.IsConnected);
    }

    // ---------- helpers ----------

    /// <summary>
    /// Bounded async poll (20 ms cadence, generous deadline). Async on
    /// purpose: a blocking Thread.Sleep spin steals threadpool threads under
    /// xUnit's parallel collections and can starve the very background task
    /// the poll is waiting for.
    /// </summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(20);
        }
        return condition();
    }

    // ---------- loopback WebSocket wire helpers ----------
    // The fake servers below bind a TcpListener on port 0 (issue #266: no
    // probe-and-release — HttpListener cannot report an ephemeral port, so
    // the upgrade + framing is done directly). TcpListener.Start() binds and
    // listens synchronously before the constructor returns, so Port is the
    // started signal: the OS is already accepting into the backlog while the
    // accept loop runs. Frame format is RFC 6455: client frames are masked,
    // server frames are not; fragmentation (FIN/opcode 0) is supported both
    // ways because the huge-message test sends one message in 64 KiB pieces.

    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int WireTextOpcode = 0x1;
    private const int WireBinaryOpcode = 0x2;
    private const int WireCloseOpcode = 0x8;
    private const int WirePingOpcode = 0x9;
    private const int WirePongOpcode = 0xA;

    private static async Task<(TcpClient Client, NetworkStream Stream)> AcceptWebSocketConnectionAsync(TcpListener listener)
    {
        var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();

        // Read the HTTP upgrade request up to the blank line. The client sends
        // no frames before the 101 response, so nothing past the headers can
        // be over-read here.
        var headerBytes = new List<byte>(4096);
        var one = new byte[1];
        while (headerBytes.Count <= 16384)
        {
            var read = await stream.ReadAsync(one);
            if (read == 0)
            {
                throw new IOException("WebSocket upgrade request closed before the headers completed.");
            }
            headerBytes.Add(one[0]);
            var n = headerBytes.Count;
            if (n >= 4
                && headerBytes[n - 4] == (byte)'\r' && headerBytes[n - 3] == (byte)'\n'
                && headerBytes[n - 2] == (byte)'\r' && headerBytes[n - 1] == (byte)'\n')
            {
                break;
            }
        }

        string? key = null;
        foreach (var line in Encoding.ASCII.GetString(headerBytes.ToArray()).Split("\r\n"))
        {
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            {
                key = line["Sec-WebSocket-Key:".Length..].Trim();
            }
        }
        if (string.IsNullOrEmpty(key))
        {
            throw new IOException("WebSocket upgrade request carried no Sec-WebSocket-Key.");
        }

        var accept = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
        var response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\n"
            + "Upgrade: websocket\r\n"
            + "Connection: Upgrade\r\n"
            + $"Sec-WebSocket-Accept: {accept}\r\n"
            + "\r\n");
        await stream.WriteAsync(response);
        await stream.FlushAsync();
        return (client, stream);
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[offset..]);
            if (read == 0)
            {
                return false;
            }
            offset += read;
        }
        return true;
    }

    /// <summary>Caller must hold <paramref name="sendLock"/> — frames must never interleave on the wire.</summary>
    private static async Task WriteWireFrameAsync(NetworkStream stream, int opcode, ReadOnlyMemory<byte> payload, bool fin)
    {
        Span<byte> header = stackalloc byte[10];
        var headerLength = 2;
        header[0] = (byte)((fin ? 0x80 : 0x00) | opcode);
        if (payload.Length < 126)
        {
            header[1] = (byte)payload.Length;
        }
        else if (payload.Length <= 65_535)
        {
            header[1] = 126;
            header[2] = (byte)(payload.Length >> 8);
            header[3] = (byte)payload.Length;
            headerLength = 4;
        }
        else
        {
            header[1] = 127;
            var length = (long)payload.Length;
            for (var i = 0; i < 8; i++)
            {
                header[2 + i] = (byte)(length >> (56 - 8 * i));
            }
            headerLength = 10;
        }

        await stream.WriteAsync(header[..headerLength].ToArray());
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload);
        }
        await stream.FlushAsync();
    }

    private static async Task SendWireTextAsync(NetworkStream stream, SemaphoreSlim sendLock, string json)
    {
        await sendLock.WaitAsync();
        try
        {
            await WriteWireFrameAsync(stream, WireTextOpcode, Encoding.UTF8.GetBytes(json), fin: true);
        }
        catch (Exception)
        {
            // test double — client already gone
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task SendWireCloseAsync(NetworkStream stream, SemaphoreSlim sendLock, int statusCode, string reason)
    {
        var reasonBytes = Encoding.UTF8.GetBytes(reason);
        var payload = new byte[2 + reasonBytes.Length];
        payload[0] = (byte)(statusCode >> 8);
        payload[1] = (byte)statusCode;
        reasonBytes.CopyTo(payload, 2);

        await sendLock.WaitAsync();
        try
        {
            await WriteWireFrameAsync(stream, WireCloseOpcode, payload, fin: true);
        }
        catch (Exception)
        {
            // test double — client already gone
        }
        finally
        {
            sendLock.Release();
        }
    }

    /// <summary>
    /// Reads one complete data message (reassembling fragments), answering
    /// pings with pongs. Returns null when the peer closes or the stream ends.
    /// </summary>
    private static async Task<string?> ReadWireMessageAsync(NetworkStream stream, SemaphoreSlim sendLock)
    {
        using var message = new MemoryStream();
        var header = new byte[2];
        while (true)
        {
            if (!await ReadExactAsync(stream, header))
            {
                return null;
            }

            var fin = (header[0] & 0x80) != 0;
            var opcode = header[0] & 0x0F;
            var masked = (header[1] & 0x80) != 0;
            long length = header[1] & 0x7F;
            if (length == 126)
            {
                var ext = new byte[2];
                if (!await ReadExactAsync(stream, ext)) return null;
                length = (ext[0] << 8) | ext[1];
            }
            else if (length == 127)
            {
                var ext = new byte[8];
                if (!await ReadExactAsync(stream, ext)) return null;
                length = 0;
                foreach (var b in ext)
                {
                    length = (length << 8) | b;
                }
            }

            byte[]? maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                if (!await ReadExactAsync(stream, maskKey)) return null;
            }

            if (length > 64 * 1024 * 1024)
            {
                return null; // test double — refuse an absurd frame rather than allocate for it
            }

            var payload = new byte[length];
            if (length > 0 && !await ReadExactAsync(stream, payload))
            {
                return null;
            }
            if (maskKey is not null)
            {
                for (var i = 0; i < payload.Length; i++)
                {
                    payload[i] ^= maskKey[i % 4];
                }
            }

            switch (opcode)
            {
                case WireCloseOpcode:
                    return null;
                case WirePingOpcode:
                    await sendLock.WaitAsync();
                    try
                    {
                        await WriteWireFrameAsync(stream, WirePongOpcode, payload, fin: true);
                    }
                    catch (Exception)
                    {
                        return null; // test double — client already gone
                    }
                    finally
                    {
                        sendLock.Release();
                    }
                    continue;
                case WirePongOpcode:
                    continue;
                case 0x0: // continuation
                case WireTextOpcode:
                case WireBinaryOpcode:
                    message.Write(payload, 0, payload.Length);
                    if (fin)
                    {
                        return Encoding.UTF8.GetString(message.ToArray());
                    }
                    continue;
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Held port-0 listener that resets every accepted connection. Stands in
    /// for "nothing useful listening on this port" without ever releasing the
    /// port: the listener owns it from construction to disposal, so a parallel
    /// test can never claim it in a probe-and-release gap.
    /// </summary>
    private sealed class ConnectionResetListener : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);

        public ConnectionResetListener()
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception)
                {
                    return; // listener stopped — test teardown
                }

                try
                {
                    // Linger disabled + close = RST: the client's upgrade fails
                    // immediately instead of hanging on a silent socket.
                    client.Client.LingerState = new LingerOption(false, 0);
                }
                catch (Exception)
                {
                    // already gone — close below still applies
                }
                client.Close();
            }
        }

        public void Dispose() => listener.Stop();
    }

    private sealed class TempConfigDir : IDisposable
    {
        public string FullPath { get; } = Directory.CreateTempSubdirectory("vyralbot-obs-ws-").FullName;

        public void Dispose() => Directory.Delete(FullPath, recursive: true);
    }

    /// <summary>
    /// Minimal obs-websocket 5 lookalike over a port-0 TcpListener: Hello with
    /// fixed salt/challenge, Identified (or a 4009 close), and pluggable
    /// request answers.
    /// </summary>
    private sealed class FakeObsServer : IDisposable
    {
        public const string Salt = "l9ad0nRh4XGP0pzMg7FarFBoAL9fJ6BiEJuuJUX3sSk=";
        public const string Challenge = "+IxJeJTabZvYTVp6HmLNfqQ0uYqKT3V4y5ZBcUjq1Mw=";

        private readonly SemaphoreSlim sendLock = new(1, 1);
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private TcpClient? client;
        private NetworkStream? stream;

        public FakeObsServer(bool rejectIdentify = false)
        {
            RejectIdentify = rejectIdentify;
            // Port 0: the OS assigns a free ephemeral port atomically at bind
            // time and Start() returns only once listening — no
            // probe-and-release window, no retry loop.
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public bool RejectIdentify { get; }

        public int Port { get; }

        private readonly List<string> received = [];

        public List<string> Snapshot()
        {
            lock (received) return [.. received];
        }

        public Func<string, string, string?> Responder { get; set; } = static (requestType, requestId) =>
            requestType == "GetCurrentProgramScene"
                ? Success(requestId, """{"currentProgramSceneName":"Game"}""")
                : Success(requestId, "{}");

        // Built by concatenation — the JSON tail's }} runs fight raw-string interpolation.
        public static string Success(string requestId, string responseDataJson) =>
            "{\"op\":7,\"d\":{\"requestType\":\"?\",\"requestId\":\"" + requestId
            + "\",\"requestStatus\":{\"result\":true,\"code\":100},\"responseData\":" + responseDataJson + "}}";

        public static string Failure(string requestId, int code, string comment) =>
            "{\"op\":7,\"d\":{\"requestType\":\"?\",\"requestId\":\"" + requestId
            + "\",\"requestStatus\":{\"result\":false,\"code\":" + code + ",\"comment\":\"" + comment + "\"}}}";

        public Task StartAsync()
        {
            _ = ServeAsync(); // serve loop runs until the client disconnects
            return Task.CompletedTask;
        }

        public void SendEvent(string json) => _ = SendAsync(json);

        private async Task ServeAsync()
        {
            try
            {
                (client, stream) = await AcceptWebSocketConnectionAsync(listener);
                var wire = stream;

                // obs-websocket always opens with Hello carrying the auth challenge.
                await SendWireTextAsync(wire, sendLock, "{\"op\":0,\"d\":{\"obsWebSocketVersion\":\"5.4.2-test\",\"rpcVersion\":1,\"authentication\":{\"challenge\":\""
                    + Challenge + "\",\"salt\":\"" + Salt + "\"}}}");

                while (true)
                {
                    var message = await ReadWireMessageAsync(wire, sendLock);
                    if (message is null) break;
                    lock (received) received.Add(message);

                    using var doc = JsonDocument.Parse(message);
                    var op = doc.RootElement.GetProperty("op").GetInt32();
                    if (op == 1)
                    {
                        if (RejectIdentify)
                        {
                            await SendWireCloseAsync(wire, sendLock, 4009, "Invalid authentication");
                            break;
                        }
                        await SendWireTextAsync(wire, sendLock, """{"op":2,"d":{"negotiatedRpcVersion":1}}""");
                    }
                    else if (op == 6)
                    {
                        var d = doc.RootElement.GetProperty("d");
                        var response = Responder(d.GetProperty("requestType").GetString()!, d.GetProperty("requestId").GetString()!);
                        if (response is not null) await SendWireTextAsync(wire, sendLock, response);
                    }
                }
            }
            catch
            {
                // test double — shutdown races are fine
            }
        }

        private async Task SendAsync(string json)
        {
            var wire = stream;
            if (wire is null) return;
            await SendWireTextAsync(wire, sendLock, json);
        }

        public void Dispose()
        {
            try { stream?.Dispose(); } catch { /* already gone */ }
            try { client?.Close(); } catch { /* already gone */ }
            try { listener.Stop(); } catch { /* already gone */ }
        }
    }

    /// <summary>
    /// Multi-connection obs-websocket stand-in for the reconnect/frame-cap
    /// tests: accepts connections one after another, authenticates against a
    /// mutable expected password (4009 close otherwise) and answers the
    /// requests the client issues after (re)connecting.
    /// </summary>
    private sealed class ResilientFakeObsServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly SemaphoreSlim sendLock = new(1, 1);
        private TcpClient? client;
        private NetworkStream? stream;
        private int connectionCount;

        public ResilientFakeObsServer(string expectedPassword)
        {
            ExpectedPassword = expectedPassword;
            // Port 0: listener-assigned ephemeral port, held until Dispose.
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public string ExpectedPassword { get; set; }

        public int Port { get; }

        public int ConnectionCount => Volatile.Read(ref connectionCount);

        public void Start() => _ = Task.Run(AcceptLoopAsync);

        public void KillCurrentConnection()
        {
            try { client?.Close(); } catch { /* already gone */ }
        }

        public void SendEvent(string json) => _ = SendAsync(json);

        /// <summary>One huge invalid-JSON message of <paramref name="totalBytes"/>, split into 64 KiB frames.</summary>
        public async Task SendHugeMessageAsync(int totalBytes)
        {
            var wire = stream;
            var current = client;
            if (wire is null || current is null || !current.Connected)
            {
                throw new InvalidOperationException("No connection to flood.");
            }

            var chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)'x');
            chunk[0] = (byte)'{';
            await sendLock.WaitAsync();
            try
            {
                var sent = 0;
                while (sent < totalBytes)
                {
                    var n = Math.Min(chunk.Length, totalBytes - sent);
                    var last = sent + n >= totalBytes;
                    var opcode = sent == 0 ? WireTextOpcode : 0x0; // continuation after the first fragment
                    await WriteWireFrameAsync(wire, opcode, new ReadOnlyMemory<byte>(chunk, 0, n), fin: last);
                    sent += n;
                }
            }
            finally
            {
                sendLock.Release();
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient accepted;
                NetworkStream wire;
                try
                {
                    (accepted, wire) = await AcceptWebSocketConnectionAsync(listener);
                }
                catch (Exception)
                {
                    return; // listener disposed — shut down
                }

                try
                {
                    Interlocked.Increment(ref connectionCount);
                    await ServeConnectionAsync(accepted, wire);
                }
                catch (Exception)
                {
                    // connection-level failure — accept the next one
                }
            }
        }

        private async Task ServeConnectionAsync(TcpClient accepted, NetworkStream wire)
        {
            client = accepted;
            stream = wire;
            try
            {
                var hello = "{\"op\":0,\"d\":{\"obsWebSocketVersion\":\"5.4.2-test\",\"rpcVersion\":1,\"authentication\":{\"challenge\":\""
                    + FakeObsServer.Challenge + "\",\"salt\":\"" + FakeObsServer.Salt + "\"}}}";
                await SendWireTextAsync(wire, sendLock, hello);

                while (true)
                {
                    string? message;
                    try
                    {
                        message = await ReadWireMessageAsync(wire, sendLock);
                    }
                    catch (Exception)
                    {
                        return; // aborted mid-read
                    }

                    if (message is null)
                    {
                        return;
                    }

                    using var doc = JsonDocument.Parse(message);
                    var op = doc.RootElement.GetProperty("op").GetInt32();
                    if (op == 1)
                    {
                        var auth = doc.RootElement.GetProperty("d").GetProperty("authentication").GetString();
                        var expected = ObsWebSocketAuth.ComputeAuthentication(ExpectedPassword, FakeObsServer.Salt, FakeObsServer.Challenge);
                        if (!string.Equals(auth, expected, StringComparison.Ordinal))
                        {
                            await SendWireCloseAsync(wire, sendLock, 4009, "Invalid authentication");
                            return;
                        }

                        await SendWireTextAsync(wire, sendLock, "{\"op\":2,\"d\":{\"negotiatedRpcVersion\":1}}");
                    }
                    else if (op == 6)
                    {
                        var d = doc.RootElement.GetProperty("d");
                        var requestType = d.GetProperty("requestType").GetString()!;
                        var requestId = d.GetProperty("requestId").GetString()!;
                        var responseData = requestType switch
                        {
                            "GetCurrentProgramScene" => "{\"currentProgramSceneName\":\"Game\"}",
                            "GetStreamStatus" => "{\"outputActive\":true}",
                            _ => "{}",
                        };
                        await SendWireTextAsync(wire, sendLock, FakeObsServer.Success(requestId, responseData));
                    }
                }
            }
            finally
            {
                try { wire.Dispose(); } catch { /* already gone */ }
                try { accepted.Close(); } catch { /* already gone */ }
                if (ReferenceEquals(client, accepted))
                {
                    client = null;
                    stream = null;
                }
            }
        }

        private async Task SendAsync(string json)
        {
            var wire = stream;
            if (wire is null) return;
            await SendWireTextAsync(wire, sendLock, json);
        }

        public void Dispose()
        {
            try { stream?.Dispose(); } catch { /* already gone */ }
            try { client?.Close(); } catch { /* already gone */ }
            try { listener.Stop(); } catch { /* already gone */ }
        }
    }
}
