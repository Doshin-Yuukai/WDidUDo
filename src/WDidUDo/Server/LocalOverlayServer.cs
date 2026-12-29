using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WDidUDo.Core;

namespace WDidUDo.Server;

/// <summary>
/// Embedded local HTTP + WebSocket server powering:
/// - /overlay  : Pure transparent OBS Browser Source (60fps trail + instant WebSocket push)
/// - /         : WDidUDo Control Studio Web UI (live preview, click-to-rebind, SOCD &amp; display settings)
/// - /ws       : Ultra-low-latency real-time input &amp; config synchronization channel
///
/// Serves embedded web assets out of memory so a single standalone WDidUDo.exe works anywhere,
/// and enforces strict loopback Host/Origin/CSRF checks to block cross-site hijacking.
/// </summary>
public sealed class LocalOverlayServer : IAsyncDisposable
{
    public const string CustomClientHeader = "X-WDidUDo-Client";

    private static readonly FrozenEmbeddedAssets EmbeddedAssets = FrozenEmbeddedAssets.LoadFromAssembly();

    private readonly InputStateEngine _engine;
    private readonly string? _customWebRootPath;
    private readonly ConcurrentDictionary<Guid, WebSocketClient> _clients = new();

    private WebApplication? _app;
    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public string OverlayUrl => $"{BaseUrl}/overlay";

    public int ConnectedClientCount => _clients.Count;
    public int ConnectedOverlayCount => _clients.Values.Count(c => c.IsOverlay);
    public int ConnectedStudioCount => _clients.Values.Count(c => !c.IsOverlay);

    public event Action? ClientsChanged;

    public LocalOverlayServer(InputStateEngine engine, ConfigStore configStore, int port, string? webRootPath = null)
    {
        _ = configStore; // Retained in signature for caller/test compatibility; persistence is centrally subscribed
        _engine = engine;
        Port = port;
        _customWebRootPath = string.IsNullOrWhiteSpace(webRootPath) ? null : webRootPath;

        _engine.StateChanged += OnInputStateChanged;
        _engine.ConfigChanged += OnConfigChanged;
        _engine.BindingCaptured += OnBindingCaptured;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(BaseUrl);
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxConcurrentConnections = 16;
            kestrel.Limits.MaxConcurrentUpgradedConnections = 16;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
        });

        var app = builder.Build();

        // Loopback Host, Origin & Cross-Site Request Forgery / CSWSH protection middleware
        app.Use(async (ctx, next) =>
        {
            if (!IsAllowedLoopbackRequest(ctx))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Forbidden cross-origin request.");
                return;
            }

            if (HttpMethods.IsPost(ctx.Request.Method) &&
                ctx.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) &&
                !HasSafePostHeaders(ctx.Request))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Missing required JSON or client header.");
                return;
            }

            await next();
        });

        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(20)
        });

        // Real-time WebSocket endpoint (mapped before catch-all static asset route)
        app.Map("/ws", HandleWebSocketAsync);

        // Page routes & embedded/physical static assets
        app.MapGet("/", ctx => ServeAssetAsync(ctx, "index.html"));
        app.MapGet("/overlay", ctx => ServeAssetAsync(ctx, "overlay.html"));
        app.MapGet("/{fileName}", (HttpContext ctx, string fileName) =>
        {
            if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(".."))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }
            return ServeAssetAsync(ctx, fileName);
        });

        // REST API: get config + display labels + conflict diagnostics
        app.MapGet("/api/config", () =>
            WriteJsonResult(BuildConfigPayload(_engine.GetConfig()), ServerJsonContext.Default.ConfigPayloadDto));

        // REST API: update config (SOCD, bindings, appearance)
        app.MapPost("/api/config", async (HttpRequest req) =>
        {
            try
            {
                var incoming = await JsonSerializer.DeserializeAsync(req.Body, ServerJsonContext.Default.AppConfig);
                if (incoming is null)
                {
                    return WriteJsonResult(new ErrorDto("Invalid JSON payload"), ServerJsonContext.Default.ErrorDto, StatusCodes.Status400BadRequest);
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
                        // Preserve dragged desktop window position when web studio omits coordinates
                        cfg.Appearance.WindowLeft ??= prevLeft;
                        cfg.Appearance.WindowTop ??= prevTop;
                    }
                });

                return WriteJsonResult(BuildConfigPayload(updated), ServerJsonContext.Default.ConfigPayloadDto);
            }
            catch (Exception ex)
            {
                return WriteJsonResult(new ErrorDto(ex.Message), ServerJsonContext.Default.ErrorDto, StatusCodes.Status400BadRequest);
            }
        });

        // REST API: begin interactive rebind capture for an actionId
        app.MapPost("/api/rebind/start", async (HttpRequest req) =>
        {
            var payload = await JsonSerializer.DeserializeAsync(req.Body, ServerJsonContext.Default.RebindRequest);
            string? canonical = ActionIds.TryGetCanonical(payload?.ActionId);
            if (canonical is null)
            {
                return WriteJsonResult(new ErrorDto("Unknown actionId"), ServerJsonContext.Default.ErrorDto, StatusCodes.Status400BadRequest);
            }

            _engine.BeginRebindCapture(canonical);
            return WriteJsonResult(new RebindStatusDto(canonical), ServerJsonContext.Default.RebindStatusDto);
        });

        app.MapPost("/api/rebind/cancel", () =>
        {
            _engine.BeginRebindCapture(null);
            return WriteJsonResult(new RebindStatusDto(null), ServerJsonContext.Default.RebindStatusDto);
        });

        app.MapPost("/api/bindings/reset", () =>
        {
            var updated = _engine.MutateConfig(cfg =>
            {
                cfg.Bindings = AppConfig.CreateDefaultBindings();
                cfg.SocdMode = SocdMode.Neutral;
            });
            return WriteJsonResult(BuildConfigPayload(updated), ServerJsonContext.Default.ConfigPayloadDto);
        });

        app.MapPost("/api/keys/reset", () =>
        {
            _engine.ResetPressedKeys();
            return WriteJsonResult(new OkDto(true), ServerJsonContext.Default.OkDto);
        });

        app.MapPost("/api/overlay/reset-position", () =>
        {
            var updated = _engine.MutateConfig(cfg =>
            {
                cfg.Appearance.WindowLeft = 40;
                cfg.Appearance.WindowTop = 40;
                cfg.Appearance.ShowDesktopOverlay = true;
            });
            return WriteJsonResult(BuildConfigPayload(updated), ServerJsonContext.Default.ConfigPayloadDto);
        });

        _app = app;
        await app.StartAsync(cancellationToken);
    }

    private bool IsAllowedLoopbackRequest(HttpContext ctx)
    {
        // 1. Validate Host header against DNS rebinding
        string host = ctx.Request.Host.Host;
        if (!string.IsNullOrEmpty(host) &&
            !host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
            !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 2. Validate Sec-Fetch-Site when sent by modern browsers
        if (ctx.Request.Headers.TryGetValue("Sec-Fetch-Site", out var sfsValues))
        {
            string? sfs = sfsValues.ToString();
            if (!string.IsNullOrEmpty(sfs) &&
                !sfs.Equals("same-origin", StringComparison.OrdinalIgnoreCase) &&
                !sfs.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 3. Validate Origin header (blocks Cross-Site WebSocket Hijacking & cross-origin POST)
        if (ctx.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            string? origin = originValues.ToString();
            if (!string.IsNullOrEmpty(origin))
            {
                string allowedIp = $"http://127.0.0.1:{Port}";
                string allowedLocalhost = $"http://localhost:{Port}";
                if (!origin.Equals(allowedIp, StringComparison.OrdinalIgnoreCase) &&
                    !origin.Equals(allowedLocalhost, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool HasSafePostHeaders(HttpRequest req)
    {
        if (req.Headers.ContainsKey(CustomClientHeader))
        {
            return true;
        }

        string? contentType = req.ContentType;
        return !string.IsNullOrEmpty(contentType) &&
               contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ServeAssetAsync(HttpContext ctx, string fileName)
    {
        ctx.Response.Headers.CacheControl = "no-cache";

        // 1. If a custom physical webroot was explicitly provided (e.g. dev/tests), check disk first
        if (_customWebRootPath is not null)
        {
            string diskPath = Path.Combine(_customWebRootPath, fileName);
            if (File.Exists(diskPath))
            {
                ctx.Response.ContentType = FrozenEmbeddedAssets.GetContentType(fileName);
                await ctx.Response.SendFileAsync(diskPath, ctx.RequestAborted);
                return;
            }
        }

        // 2. Serve embedded resource directly from memory (works inside standalone single-file .exe)
        if (EmbeddedAssets.TryGet(fileName, out var asset))
        {
            ctx.Response.ContentType = asset.ContentType;
            await ctx.Response.Body.WriteAsync(asset.Bytes, ctx.RequestAborted);
            return;
        }

        // 3. Fallback to BaseDirectory\wwwroot on disk if present
        string fallbackDisk = Path.Combine(AppContext.BaseDirectory, "wwwroot", fileName);
        if (File.Exists(fallbackDisk))
        {
            ctx.Response.ContentType = FrozenEmbeddedAssets.GetContentType(fileName);
            await ctx.Response.SendFileAsync(fallbackDisk, ctx.RequestAborted);
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status404NotFound;
        await ctx.Response.WriteAsync("Asset not found.");
    }

    private static IResult WriteJsonResult<T>(T value, JsonTypeInfo<T> typeInfo, int statusCode = StatusCodes.Status200OK) =>
        Results.Json(value, typeInfo, statusCode: statusCode);

    private async Task HandleWebSocketAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string? role = ctx.Request.Query["role"];
        bool isOverlay = !string.Equals(role, "studio", StringComparison.OrdinalIgnoreCase);

        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        var id = Guid.NewGuid();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var client = new WebSocketClient(socket, isOverlay);
        _clients[id] = client;
        ClientsChanged?.Invoke();

        try
        {
            // Enqueue initial config + current live input snapshot immediately on connect
            var initMsg = new WsInitDto("init", BuildConfigPayload(_engine.GetConfig()), _engine.GetSnapshot());
            client.Enqueue(JsonSerializer.SerializeToUtf8Bytes(initMsg, ServerJsonContext.Default.WsInitDto));

            Task sendPump = client.RunSendLoopAsync(linkedCts.Token);
            Task receivePump = RunReceiveLoopAsync(socket, linkedCts.Token);

            await Task.WhenAny(sendPump, receivePump);
            linkedCts.Cancel();
            try { await sendPump; } catch { }
        }
        catch
        {
            // Client disconnected cleanly or aborted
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
        byte[] rxBuf = new byte[512];
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(rxBuf, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                }
                break;
            }
        }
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
        _engine.StateChanged -= OnInputStateChanged;
        _engine.ConfigChanged -= OnConfigChanged;
        _engine.BindingCaptured -= OnBindingCaptured;

        foreach (var kv in _clients)
        {
            kv.Value.Dispose();
        }
        _clients.Clear();

        if (_app is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _app.StopAsync(cts.Token);
                await _app.DisposeAsync();
            }
            catch
            {
                // Ignore shutdown exceptions
            }
        }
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
            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out byte[]? payload))
                {
                    if (_disposed || _socket.State != WebSocketState.Open) return;
                    await _socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);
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
