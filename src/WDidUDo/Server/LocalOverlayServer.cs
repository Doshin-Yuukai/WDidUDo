using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using WDidUDo.Core;

namespace WDidUDo.Server;

/// <summary>
/// Ultra-lightweight, zero-Kestrel embedded loopback HTTP/1.1 + RFC 6455 WebSocket server powering:
/// - /overlay  : Pure transparent OBS Browser Source (60fps trail + instant WebSocket push)
/// - /         : WDidUDo Control Studio Web UI (live preview, click-to-rebind, SOCD &amp; display settings)
/// - /ws       : Ultra-low-latency real-time input &amp; config synchronization channel
///
/// Built directly on .NET's core TcpListener + WebSocket.CreateFromStream so WDidUDo requires
/// zero ASP.NET Core / Kestrel runtime assemblies (~25+ MB RAM &amp; ~60 MB publish size saved)
/// while enforcing strict loopback Host / Origin / Sec-Fetch-Site / CSRF protection.
/// </summary>
public sealed class LocalOverlayServer : IAsyncDisposable
{
    public const string CustomClientHeader = "X-WDidUDo-Client";
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 64 * 1024;

    private static readonly FrozenEmbeddedAssets EmbeddedAssets = FrozenEmbeddedAssets.LoadFromAssembly();

    private readonly InputStateEngine _engine;
    private readonly string? _customWebRootPath;
    private readonly ConcurrentDictionary<Guid, WebSocketClient> _clients = new();
    private readonly ConcurrentDictionary<long, TcpClient> _activeSockets = new();
    private readonly SemaphoreSlim _connectionSlots = new(32, 32);
    private readonly CancellationTokenSource _serverCts = new();

    private TcpListener? _listener;
    private Task? _acceptLoopTask;
    private long _socketIdCounter;
    private volatile bool _disposed;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string OverlayUrl => $"{BaseUrl}/overlay";

    public int ConnectedClientCount => _clients.Count;
    public int ConnectedOverlayCount => _clients.Values.Count(c => c.IsOverlay);
    public int ConnectedStudioCount => _clients.Values.Count(c => !c.IsOverlay);

    public event Action? ClientsChanged;

    public LocalOverlayServer(InputStateEngine engine, ConfigStore configStore, int port, string? webRootPath = null)
    {
        _ = configStore;
        _engine = engine;
        Port = port;
        _customWebRootPath = string.IsNullOrWhiteSpace(webRootPath) ? null : webRootPath;

        _engine.StateChanged += OnInputStateChanged;
        _engine.ConfigChanged += OnConfigChanged;
        _engine.BindingCaptured += OnBindingCaptured;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_serverCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_listener is null) return;

        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (_disposed || ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                continue;
            }

            if (!await _connectionSlots.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            {
                try { tcp.Dispose(); } catch { }
                continue;
            }

            long socketId = Interlocked.Increment(ref _socketIdCounter);
            _activeSockets[socketId] = tcp;
            _ = HandleConnectionOuterAsync(socketId, tcp, ct);
        }
    }

    private async Task HandleConnectionOuterAsync(long socketId, TcpClient tcp, CancellationToken ct)
    {
        try
        {
            tcp.NoDelay = true;
            using NetworkStream stream = tcp.GetStream();
            await ProcessHttpConnectionAsync(stream, ct).ConfigureAwait(false);
        }
        catch
        {
            // Normal client disconnect or socket abort during shutdown
        }
        finally
        {
            _activeSockets.TryRemove(socketId, out _);
            try { tcp.Dispose(); } catch { }
            _connectionSlots.Release();
        }
    }

    private async Task ProcessHttpConnectionAsync(NetworkStream stream, CancellationToken serverCt)
    {
        byte[]? rentedBuf = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);
        int bufferedLen = 0;

        try
        {
            while (!serverCt.IsCancellationRequested)
            {
                // 1. Read HTTP/1.1 request headers up to \r\n\r\n (15s idle keep-alive timeout)
                int headerEnd = FindHeaderEnd(rentedBuf.AsSpan(0, bufferedLen));
                while (headerEnd < 0)
                {
                    if (bufferedLen >= MaxHeaderBytes)
                    {
                        await WriteSimpleResponseAsync(stream, 431, "Request Header Fields Too Large", "Header too large.", keepAlive: false, serverCt);
                        return;
                    }

                    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                    idleCts.CancelAfter(TimeSpan.FromSeconds(15));
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(rentedBuf.AsMemory(bufferedLen, MaxHeaderBytes - bufferedLen), idleCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    if (read <= 0)
                    {
                        return; // Clean EOF
                    }

                    bufferedLen += read;
                    headerEnd = FindHeaderEnd(rentedBuf.AsSpan(0, bufferedLen));
                }

                // 2. Parse request line & headers
                if (!TryParseHttpRequestHeader(
                        rentedBuf.AsSpan(0, headerEnd - 4),
                        out string method,
                        out string path,
                        out string query,
                        out Dictionary<string, string> headers))
                {
                    await WriteSimpleResponseAsync(stream, 400, "Bad Request", "Malformed HTTP request.", keepAlive: false, serverCt);
                    return;
                }

                int headerTotalBytes = headerEnd;
                int remainingAfterHeader = bufferedLen - headerTotalBytes;

                // 3. Validate Content-Length & read request body if present
                long contentLength = 0;
                if (headers.TryGetValue("Content-Length", out string? clVal))
                {
                    if (!long.TryParse(clVal.Trim(), out contentLength) || contentLength < 0)
                    {
                        await WriteSimpleResponseAsync(stream, 400, "Bad Request", "Invalid Content-Length.", keepAlive: false, serverCt);
                        return;
                    }
                    if (contentLength > MaxBodyBytes)
                    {
                        await WriteSimpleResponseAsync(stream, 413, "Payload Too Large", "Payload exceeds 64 KB limit.", keepAlive: false, serverCt);
                        return;
                    }
                }

                if (headers.TryGetValue("Expect", out string? expectVal) &&
                    expectVal.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), serverCt).ConfigureAwait(false);
                }

                byte[] bodyBytes = Array.Empty<byte>();
                if (contentLength > 0)
                {
                    int bodyLen = (int)contentLength;
                    bodyBytes = new byte[bodyLen];
                    int preRead = Math.Min(remainingAfterHeader, bodyLen);
                    if (preRead > 0)
                    {
                        Buffer.BlockCopy(rentedBuf, headerTotalBytes, bodyBytes, 0, preRead);
                    }

                    int restToRead = bodyLen - preRead;
                    if (restToRead > 0)
                    {
                        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                        bodyCts.CancelAfter(TimeSpan.FromSeconds(10));
                        await stream.ReadExactlyAsync(bodyBytes.AsMemory(preRead, restToRead), bodyCts.Token).ConfigureAwait(false);
                    }

                    int leftover = remainingAfterHeader - preRead;
                    if (leftover > 0)
                    {
                        Buffer.BlockCopy(rentedBuf, headerTotalBytes + preRead, rentedBuf, 0, leftover);
                    }
                    bufferedLen = Math.Max(0, leftover);
                }
                else
                {
                    if (remainingAfterHeader > 0)
                    {
                        Buffer.BlockCopy(rentedBuf, headerTotalBytes, rentedBuf, 0, remainingAfterHeader);
                    }
                    bufferedLen = remainingAfterHeader;
                }

                // 4. Loopback Host, Origin, Sec-Fetch-Site & CSRF protection
                if (!IsAllowedLoopbackRequest(headers))
                {
                    await WriteSimpleResponseAsync(stream, 403, "Forbidden", "Forbidden cross-origin request.", keepAlive: false, serverCt);
                    return;
                }

                if (method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                    IsApiPath(path) &&
                    !HasSafePostHeaders(headers))
                {
                    await WriteSimpleResponseAsync(stream, 403, "Forbidden", "Missing required JSON or client header.", keepAlive: false, serverCt);
                    return;
                }

                // 5. WebSocket upgrade endpoint (/ws)
                if (path.Equals("/ws", StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsWebSocketUpgrade(method, headers, out string wsKey))
                    {
                        await WriteSimpleResponseAsync(stream, 400, "Bad Request", "Expected WebSocket upgrade.", keepAlive: false, serverCt);
                        return;
                    }

                    // Return the 16 KB HTTP parser buffer BEFORE entering long-lived WebSocket mode!
                    ArrayPool<byte>.Shared.Return(rentedBuf);
                    rentedBuf = null;

                    await UpgradeAndRunWebSocketAsync(stream, wsKey, query, serverCt).ConfigureAwait(false);
                    return;
                }

                // 6. Standard HTTP routes (keep-alive unless Connection: close requested)
                bool clientWantsClose = headers.TryGetValue("Connection", out string? connHdr) &&
                                        connHdr.Contains("close", StringComparison.OrdinalIgnoreCase);
                bool keepAlive = !clientWantsClose;
                bool headOnly = method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

                bool keepGoing = await RouteHttpRequestAsync(stream, method, headOnly, path, bodyBytes, keepAlive, serverCt).ConfigureAwait(false);
                if (!keepGoing || !keepAlive)
                {
                    return;
                }
            }
        }
        finally
        {
            if (rentedBuf is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedBuf);
            }
        }
    }

    private async Task<bool> RouteHttpRequestAsync(
        NetworkStream stream,
        string method,
        bool headOnly,
        string path,
        byte[] bodyBytes,
        bool keepAlive,
        CancellationToken ct)
    {
        bool isGet = headOnly || method.Equals("GET", StringComparison.OrdinalIgnoreCase);
        bool isPost = method.Equals("POST", StringComparison.OrdinalIgnoreCase);

        if (isGet)
        {
            if (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase))
            {
                return await ServeAssetAsync(stream, "index.html", headOnly, keepAlive, ct);
            }
            if (path.Equals("/overlay", StringComparison.OrdinalIgnoreCase))
            {
                return await ServeAssetAsync(stream, "overlay.html", headOnly, keepAlive, ct);
            }
            if (path.Equals("/api/config", StringComparison.OrdinalIgnoreCase))
            {
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildConfigPayload(_engine.GetConfig()), ServerJsonContext.Default.ConfigPayloadDto);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly, keepAlive, ct);
                return true;
            }

            if (path.Length > 1 && path[0] == '/')
            {
                string fileName = path[1..];
                if (!fileName.Contains('/') && !fileName.Contains('\\') && !fileName.Contains(".."))
                {
                    return await ServeAssetAsync(stream, fileName, headOnly, keepAlive, ct);
                }
            }

            await WriteSimpleResponseAsync(stream, 404, "Not Found", "Not found.", keepAlive, ct);
            return keepAlive;
        }

        if (isPost)
        {
            if (path.Equals("/api/config", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var incoming = JsonSerializer.Deserialize(bodyBytes, ServerJsonContext.Default.AppConfig);
                    if (incoming is null)
                    {
                        return await WriteJsonErrorAsync(stream, 400, "Bad Request", "Invalid JSON payload", ct);
                    }

                    var updated = _engine.MutateConfig(cfg =>
                    {
                        cfg.SocdMode = incoming.SocdMode;
                        if (incoming.Bindings is not null)
                        {
                            cfg.Bindings = incoming.Bindings;
                        }
                        if (incoming.Appearance is not null)
                        {
                            double? prevLeft = cfg.Appearance.WindowLeft;
                            double? prevTop = cfg.Appearance.WindowTop;
                            cfg.Appearance = incoming.Appearance;
                            // Preserve dragged desktop window position when Web Studio omits coordinates
                            cfg.Appearance.WindowLeft ??= prevLeft;
                            cfg.Appearance.WindowTop ??= prevTop;
                        }
                    });

                    byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildConfigPayload(updated), ServerJsonContext.Default.ConfigPayloadDto);
                    await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly: false, keepAlive, ct);
                    return true;
                }
                catch (Exception ex)
                {
                    return await WriteJsonErrorAsync(stream, 400, "Bad Request", ex.Message, ct);
                }
            }

            if (path.Equals("/api/rebind/start", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var payload = JsonSerializer.Deserialize(bodyBytes, ServerJsonContext.Default.RebindRequest);
                    string? canonical = ActionIds.TryGetCanonical(payload?.ActionId);
                    if (canonical is null)
                    {
                        return await WriteJsonErrorAsync(stream, 400, "Bad Request", "Unknown actionId", ct);
                    }

                    _engine.BeginRebindCapture(canonical);
                    byte[] json = JsonSerializer.SerializeToUtf8Bytes(new RebindStatusDto(canonical), ServerJsonContext.Default.RebindStatusDto);
                    await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly: false, keepAlive, ct);
                    return true;
                }
                catch (Exception ex)
                {
                    return await WriteJsonErrorAsync(stream, 400, "Bad Request", ex.Message, ct);
                }
            }

            if (path.Equals("/api/rebind/cancel", StringComparison.OrdinalIgnoreCase))
            {
                _engine.BeginRebindCapture(null);
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(new RebindStatusDto(null), ServerJsonContext.Default.RebindStatusDto);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly: false, keepAlive, ct);
                return true;
            }

            if (path.Equals("/api/bindings/reset", StringComparison.OrdinalIgnoreCase))
            {
                var updated = _engine.MutateConfig(cfg =>
                {
                    cfg.Bindings = AppConfig.CreateDefaultBindings();
                    cfg.SocdMode = SocdMode.Neutral;
                });
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildConfigPayload(updated), ServerJsonContext.Default.ConfigPayloadDto);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly: false, keepAlive, ct);
                return true;
            }

            if (path.Equals("/api/keys/reset", StringComparison.OrdinalIgnoreCase))
            {
                _engine.ResetPressedKeys();
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(new OkDto(true), ServerJsonContext.Default.OkDto);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly: false, keepAlive, ct);
                return true;
            }

            if (path.Equals("/api/overlay/reset-position", StringComparison.OrdinalIgnoreCase))
            {
                var updated = _engine.MutateConfig(cfg =>
                {
                    cfg.Appearance.WindowLeft = 40;
                    cfg.Appearance.WindowTop = 40;
                    cfg.Appearance.ShowDesktopOverlay = true;
                });
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(BuildConfigPayload(updated), ServerJsonContext.Default.ConfigPayloadDto);
                await WriteBytesResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, headOnly: false, keepAlive, ct);
                return true;
            }
        }

        await WriteSimpleResponseAsync(stream, 404, "Not Found", "Endpoint not found.", keepAlive: false, ct);
        return false;
    }

    private static async Task<bool> WriteJsonErrorAsync(NetworkStream stream, int code, string reason, string message, CancellationToken ct)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new ErrorDto(message), ServerJsonContext.Default.ErrorDto);
        await WriteBytesResponseAsync(stream, code, reason, "application/json; charset=utf-8", json, headOnly: false, keepAlive: false, ct);
        return false;
    }

    private async Task<bool> ServeAssetAsync(NetworkStream stream, string fileName, bool headOnly, bool keepAlive, CancellationToken ct)
    {
        // 1. Custom physical webroot (dev/test override)
        if (_customWebRootPath is not null)
        {
            string diskPath = Path.Combine(_customWebRootPath, fileName);
            if (File.Exists(diskPath))
            {
                byte[] bytes = await File.ReadAllBytesAsync(diskPath, ct);
                await WriteBytesResponseAsync(stream, 200, "OK", FrozenEmbeddedAssets.GetContentType(fileName), bytes, headOnly, keepAlive, ct);
                return true;
            }
        }

        // 2. Embedded assembly resource directly from memory (zero disk I/O, single-file .exe friendly)
        if (EmbeddedAssets.TryGet(fileName, out var asset))
        {
            await WriteBytesResponseAsync(stream, 200, "OK", asset.ContentType, asset.Bytes, headOnly, keepAlive, ct);
            return true;
        }

        // 3. Fallback to BaseDirectory\wwwroot on disk if present
        string fallbackDisk = Path.Combine(AppContext.BaseDirectory, "wwwroot", fileName);
        if (File.Exists(fallbackDisk))
        {
            byte[] bytes = await File.ReadAllBytesAsync(fallbackDisk, ct);
            await WriteBytesResponseAsync(stream, 200, "OK", FrozenEmbeddedAssets.GetContentType(fileName), bytes, headOnly, keepAlive, ct);
            return true;
        }

        await WriteSimpleResponseAsync(stream, 404, "Not Found", "Asset not found.", keepAlive, ct);
        return keepAlive;
    }

    private async Task UpgradeAndRunWebSocketAsync(NetworkStream stream, string wsKey, string query, CancellationToken serverCt)
    {
        string acceptKey = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + WebSocketGuid)));

        string handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

        byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
        await stream.WriteAsync(handshakeBytes, serverCt).ConfigureAwait(false);
        await stream.FlushAsync(serverCt).ConfigureAwait(false);

        string? role = TryGetQueryParam(query, "role");
        bool isOverlay = !string.Equals(role, "studio", StringComparison.OrdinalIgnoreCase);

        using var socket = WebSocket.CreateFromStream(
            stream,
            new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(20)
            });

        var id = Guid.NewGuid();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        var client = new WebSocketClient(socket, isOverlay);
        _clients[id] = client;
        ClientsChanged?.Invoke();

        try
        {
            var initMsg = new WsInitDto("init", BuildConfigPayload(_engine.GetConfig()), _engine.GetSnapshot());
            client.Enqueue(JsonSerializer.SerializeToUtf8Bytes(initMsg, ServerJsonContext.Default.WsInitDto));

            Task sendPump = client.RunSendLoopAsync(linkedCts.Token);
            Task receivePump = RunReceiveLoopAsync(socket, linkedCts.Token);

            await Task.WhenAny(sendPump, receivePump).ConfigureAwait(false);
            linkedCts.Cancel();
            try { await sendPump.ConfigureAwait(false); } catch { }
        }
        catch
        {
            // Client disconnected cleanly or server stopped
        }
        finally
        {
            _clients.TryRemove(id, out _);
            client.Dispose();
            ClientsChanged?.Invoke();
        }
    }

    private static async Task RunReceiveLoopAsync(WebSocket socket, CancellationToken ct)
    {
        byte[] rxBuf = new byte[256];
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(rxBuf, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None).ConfigureAwait(false);
                }
                break;
            }
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span)
    {
        int idx = span.IndexOf("\r\n\r\n"u8);
        return idx < 0 ? -1 : idx + 4;
    }

    private static bool TryParseHttpRequestHeader(
        ReadOnlySpan<byte> headerBytes,
        out string method,
        out string path,
        out string query,
        out Dictionary<string, string> headers)
    {
        method = string.Empty;
        path = "/";
        query = string.Empty;
        headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string text = Encoding.ASCII.GetString(headerBytes);
        int lineEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
        string reqLine = lineEnd >= 0 ? text[..lineEnd] : text;

        int sp1 = reqLine.IndexOf(' ');
        if (sp1 <= 0) return false;
        int sp2 = reqLine.IndexOf(' ', sp1 + 1);
        if (sp2 <= sp1 + 1) return false;

        method = reqLine[..sp1].Trim();
        string rawTarget = reqLine[(sp1 + 1)..sp2].Trim();
        if (string.IsNullOrEmpty(rawTarget) || rawTarget[0] != '/') return false;

        int qIdx = rawTarget.IndexOf('?');
        string rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;

        try
        {
            path = Uri.UnescapeDataString(rawPath);
        }
        catch
        {
            return false;
        }

        if (lineEnd < 0) return true;

        int pos = lineEnd + 2;
        while (pos < text.Length)
        {
            int nextEnd = text.IndexOf("\r\n", pos, StringComparison.Ordinal);
            string line = nextEnd >= 0 ? text[pos..nextEnd] : text[pos..];
            pos = nextEnd >= 0 ? nextEnd + 2 : text.Length;

            if (string.IsNullOrEmpty(line)) continue;
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;

            string name = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();
            headers[name] = val;
        }

        return true;
    }

    private static string? TryGetQueryParam(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        int start = 0;
        while (start < query.Length)
        {
            int amp = query.IndexOf('&', start);
            ReadOnlySpan<char> pair = amp >= 0 ? query.AsSpan(start, amp - start) : query.AsSpan(start);
            start = amp >= 0 ? amp + 1 : query.Length;

            int eq = pair.IndexOf('=');
            ReadOnlySpan<char> k = eq >= 0 ? pair[..eq] : pair;
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].ToString()) : string.Empty;
            }
        }
        return null;
    }

    private static bool IsApiPath(string path) =>
        path.Equals("/api", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);

    private static bool IsWebSocketUpgrade(string method, Dictionary<string, string> headers, out string wsKey)
    {
        wsKey = string.Empty;
        if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase)) return false;
        if (!headers.TryGetValue("Upgrade", out string? upgrade) ||
            !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!headers.TryGetValue("Sec-WebSocket-Key", out string? key) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }
        wsKey = key;
        return true;
    }

    private bool IsAllowedLoopbackRequest(Dictionary<string, string> headers)
    {
        // 1. Validate Host header against DNS rebinding
        if (headers.TryGetValue("Host", out string? rawHost) && !string.IsNullOrWhiteSpace(rawHost))
        {
            string host = ExtractHostOnly(rawHost.Trim());
            if (!string.IsNullOrEmpty(host) &&
                !host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 2. Validate Sec-Fetch-Site when sent by modern browsers
        if (headers.TryGetValue("Sec-Fetch-Site", out string? sfs) && !string.IsNullOrWhiteSpace(sfs))
        {
            if (!sfs.Equals("same-origin", StringComparison.OrdinalIgnoreCase) &&
                !sfs.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 3. Validate Origin header (blocks Cross-Site WebSocket Hijacking & cross-origin POST)
        if (headers.TryGetValue("Origin", out string? origin) && !string.IsNullOrWhiteSpace(origin))
        {
            string allowedIp = $"http://127.0.0.1:{Port}";
            string allowedLocalhost = $"http://localhost:{Port}";
            if (!origin.Equals(allowedIp, StringComparison.OrdinalIgnoreCase) &&
                !origin.Equals(allowedLocalhost, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string ExtractHostOnly(string hostHeader)
    {
        if (hostHeader.StartsWith('['))
        {
            int close = hostHeader.IndexOf(']');
            return close > 0 ? hostHeader[..(close + 1)] : hostHeader;
        }

        int colon = hostHeader.IndexOf(':');
        return colon >= 0 ? hostHeader[..colon] : hostHeader;
    }

    private static bool HasSafePostHeaders(Dictionary<string, string> headers)
    {
        if (headers.ContainsKey(CustomClientHeader))
        {
            return true;
        }

        return headers.TryGetValue("Content-Type", out string? contentType) &&
               contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static Task WriteSimpleResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string plainMessage,
        bool keepAlive,
        CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(plainMessage);
        return WriteBytesResponseAsync(stream, statusCode, reasonPhrase, "text/plain; charset=utf-8", body, headOnly: false, keepAlive, ct);
    }

    private static async Task WriteBytesResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string contentType,
        byte[] body,
        bool headOnly,
        bool keepAlive,
        CancellationToken ct)
    {
        string connValue = keepAlive ? "keep-alive" : "close";
        string header =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-cache\r\n" +
            $"Connection: {connValue}\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (!headOnly && body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private void OnInputStateChanged(InputSnapshot snapshot)
    {
        if (_clients.IsEmpty) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new WsInputDto("input", snapshot),
            ServerJsonContext.Default.WsInputDto);
        BroadcastBytes(bytes);
    }

    private void OnConfigChanged(AppConfig config)
    {
        if (_clients.IsEmpty) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new WsConfigDto("config", BuildConfigPayload(config)),
            ServerJsonContext.Default.WsConfigDto);
        BroadcastBytes(bytes);
    }

    private void OnBindingCaptured(BindingCaptureEvent captured)
    {
        if (_clients.IsEmpty) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new WsRebindCapturedDto("rebind_captured", captured),
            ServerJsonContext.Default.WsRebindCapturedDto);
        BroadcastBytes(bytes);
    }

    private void BroadcastBytes(byte[] bytes)
    {
        foreach (var kv in _clients)
        {
            kv.Value.Enqueue(bytes);
        }
    }

    private ConfigPayloadDto BuildConfigPayload(AppConfig cfg) => new(
        Port: cfg.Port,
        SocdMode: cfg.SocdMode,
        Bindings: cfg.Bindings,
        BindingLabels: KeyNameMap.BuildLabelMap(cfg.Bindings),
        ConflictingActions: AppConfig.FindConflictingActions(cfg.Bindings),
        Appearance: cfg.Appearance,
        OverlayUrl: OverlayUrl,
        CapturingAction: _engine.GetCapturingAction()
    );

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _engine.StateChanged -= OnInputStateChanged;
        _engine.ConfigChanged -= OnConfigChanged;
        _engine.BindingCaptured -= OnBindingCaptured;

        try { _serverCts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }

        foreach (var kv in _clients)
        {
            kv.Value.Dispose();
        }
        _clients.Clear();

        foreach (var kv in _activeSockets)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _activeSockets.Clear();

        if (_acceptLoopTask is not null)
        {
            try { await _acceptLoopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }

        _serverCts.Dispose();
        _connectionSlots.Dispose();
    }

    private sealed class WebSocketClient : IDisposable
    {
        private readonly WebSocket _socket;
        private readonly Channel<byte[]> _channel;
        private volatile bool _disposed;

        public bool IsOverlay { get; }

        public WebSocketClient(WebSocket socket, bool isOverlay)
        {
            _socket = socket;
            IsOverlay = isOverlay;
            _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
        }

        public void Enqueue(byte[] payload)
        {
            if (_disposed || _socket.State != WebSocketState.Open) return;
            _channel.Writer.TryWrite(payload);
        }

        public async Task RunSendLoopAsync(CancellationToken ct)
        {
            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out byte[]? payload))
                {
                    if (_disposed || _socket.State != WebSocketState.Open) return;
                    await _socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _channel.Writer.TryComplete();
        }
    }

    private sealed class FrozenEmbeddedAssets
    {
        private readonly Dictionary<string, (byte[] Bytes, string ContentType)> _files;

        private FrozenEmbeddedAssets(Dictionary<string, (byte[] Bytes, string ContentType)> files)
        {
            _files = files;
        }

        public bool TryGet(string fileName, out (byte[] Bytes, string ContentType) asset) =>
            _files.TryGetValue(fileName, out asset);

        public static FrozenEmbeddedAssets LoadFromAssembly()
        {
            var dict = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.OrdinalIgnoreCase);
            Assembly asm = typeof(LocalOverlayServer).Assembly;
            const string prefix = "wwwroot/";

            foreach (string resName in asm.GetManifestResourceNames())
            {
                string normalized = resName.Replace('\\', '/');
                if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                string key = normalized[prefix.Length..];
                using Stream? stream = asm.GetManifestResourceStream(resName);
                if (stream is null) continue;

                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                dict[key] = (ms.ToArray(), GetContentType(key));
            }

            return new FrozenEmbeddedAssets(dict);
        }

        public static string GetContentType(string fileName) =>
            Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".html" => "text/html; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".js" => "application/javascript; charset=utf-8",
                ".json" => "application/json; charset=utf-8",
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".ico" => "image/x-icon",
                _ => "application/octet-stream"
            };
    }
}

internal sealed record ConfigPayloadDto(
    int Port,
    SocdMode SocdMode,
    Dictionary<string, int> Bindings,
    Dictionary<string, string> BindingLabels,
    IReadOnlyList<string> ConflictingActions,
    OverlayAppearance Appearance,
    string OverlayUrl,
    string? CapturingAction);

internal sealed record WsInitDto(string Type, ConfigPayloadDto Config, InputSnapshot State);
internal sealed record WsInputDto(string Type, InputSnapshot State);
internal sealed record WsConfigDto(string Type, ConfigPayloadDto Config);
internal sealed record WsRebindCapturedDto(string Type, BindingCaptureEvent Captured);
internal sealed record RebindRequest(string? ActionId);
internal sealed record RebindStatusDto(string? CapturingAction);
internal sealed record ErrorDto(string Error);
internal sealed record OkDto(bool Ok);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(ConfigPayloadDto))]
[JsonSerializable(typeof(WsInitDto))]
[JsonSerializable(typeof(WsInputDto))]
[JsonSerializable(typeof(WsConfigDto))]
[JsonSerializable(typeof(WsRebindCapturedDto))]
[JsonSerializable(typeof(RebindRequest))]
[JsonSerializable(typeof(RebindStatusDto))]
[JsonSerializable(typeof(ErrorDto))]
[JsonSerializable(typeof(OkDto))]
internal partial class ServerJsonContext : JsonSerializerContext
{
}
