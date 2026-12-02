using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace ShowCuePlayer.Services;

public interface ILocalKaraokeServer : IAsyncDisposable, IDisposable
{
    bool IsRunning { get; }
    bool AllowLanAccess { get; }
    int Port { get; }
    string LocalBaseUrl { get; }
    string? LanBaseUrl { get; }
    string OperatorKey { get; }
    void SetOperatorKey(string? operatorKey);
    IReadOnlyList<string> GetAllLanBaseUrls();
    Task<bool> StartAsync(int preferredPort = 19191, bool allowLan = false, CancellationToken ct = default);
    Task StopAsync();
    void EnsureSessionRegistered(string token, string? password);
    Task<bool> SendCommandAsync(string token, string command, object? data = null, string? password = null);
    int GetRemoteClientCount(string? token);
    bool HasAuthenticatedPlayer(string? token);
    Task BroadcastGuestPolicyAsync();
    Models.KaraokeSessionSnapshot GetPersistedKaraokeState();
    void SetPersistedKaraokeState(Models.KaraokeSessionSnapshot? snapshot, bool markHostRestore = false);
    JsonNode? GetWebSoundEffectsSnapshot();
    void SetWebSoundEffectsSnapshot(JsonNode? effects);
    event Action<string, int>? RemoteClientsChanged;
    event Action<string, string, string?>? PlaybackCommandDispatched;
    event EventHandler? PersistedKaraokeStateChanged;
    event Action<JsonNode?>? WebSoundEffectsChanged;
}

/// <summary>
/// Embedded Kestrel HTTP + WebSocket server that self-hosts the KTV-APP web UI and backend APIs
/// directly inside 7zyx Media on loopback/LAN, eliminating Render/Node cold starts and external API lag.
/// </summary>
public sealed class LocalKaraokeServer : ILocalKaraokeServer
{
    private readonly ILogger<LocalKaraokeServer> _logger;
    private readonly KaraokeSessionHub _hub;
    private readonly YouTubeProxyService _youtube;
    private readonly ISettingsService? _settings;
    private readonly string _webRootPath;
    private readonly string _effectsPath;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _effectsFileGate = new(1, 1);
    private readonly object _persistedStateLock = new();
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private WebApplication? _app;
    private int _port;
    private bool _allowLanAccess;
    private string? _lanBaseUrl;
    private bool _disposed;
    private int _disposedFlag;
    private Models.KaraokeSessionSnapshot _persistedState = new();
    private bool _hasHostPersistedSnapshot;
    private bool _clientHydratedPersistedSnapshot;
    private long _persistedStateVersion;
    private JsonNode? _cachedWebSoundEffects;
    private string _operatorKey = GenerateOperatorKey();

    public event EventHandler? PersistedKaraokeStateChanged;
    public event Action<JsonNode?>? WebSoundEffectsChanged;

    public bool IsRunning => _app is not null && _port > 0;
    public bool AllowLanAccess => _allowLanAccess;
    public int Port => _port;
    public string LocalBaseUrl => _port > 0 ? $"http://127.0.0.1:{_port}" : string.Empty;
    public string? LanBaseUrl => _lanBaseUrl;
    public string OperatorKey
    {
        get { lock (_persistedStateLock) return _operatorKey; }
    }

    public static string GenerateOperatorKey()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

    public void SetOperatorKey(string? operatorKey)
    {
        var clean = string.IsNullOrWhiteSpace(operatorKey) ? GenerateOperatorKey() : operatorKey.Trim();
        bool changed;
        lock (_persistedStateLock)
        {
            changed = !string.Equals(_operatorKey, clean, StringComparison.Ordinal);
            _operatorKey = clean;
        }
        if (changed)
            _ = _hub.DowngradeRevokedOperatorPeersAsync(IsValidOperatorKey);
    }

    public IReadOnlyList<string> GetAllLanBaseUrls()
        => _port > 0 ? DetectAllLanBaseUrls(_port) : Array.Empty<string>();

    public LocalKaraokeServer(
        ILogger<LocalKaraokeServer> logger,
        KaraokeSessionHub hub,
        YouTubeProxyService youtube,
        ISettingsService? settings = null)
        : this(
            logger,
            hub,
            youtube,
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ShowCuePlayer",
                "ktv-effects.json"),
            settings)
    {
    }

    internal LocalKaraokeServer(
        ILogger<LocalKaraokeServer> logger,
        KaraokeSessionHub hub,
        YouTubeProxyService youtube,
        string webRootPath,
        string effectsPath,
        ISettingsService? settings = null)
    {
        _logger = logger;
        _hub = hub;
        _youtube = youtube;
        _settings = settings;
        _webRootPath = webRootPath;
        _effectsPath = effectsPath;
        _hub.GuestPolicyProvider = BuildGuestPolicy;
        _hub.QueueModeChanged += OnHubQueueModeChanged;
        _hub.PersistentStateChanged += OnHubPersistentStateChanged;
    }

    private void OnHubQueueModeChanged(string queueMode)
    {
        var normalized = KaraokeSessionHub.NormalizeQueueMode(queueMode);
        bool changed = false;
        lock (_persistedStateLock)
        {
            if (!string.Equals(_persistedState.QueueMode, normalized, StringComparison.Ordinal))
            {
                _persistedState.QueueMode = normalized;
                _persistedState.UpdatedAtUtc = DateTime.UtcNow;
                _persistedStateVersion++;
                changed = true;
            }
        }
        if (_settings is not null && !string.Equals(_settings.Current.QueueMode, normalized, StringComparison.Ordinal))
        {
            _settings.Current.QueueMode = normalized;
            _ = _settings.SaveDebouncedAsync();
        }
        if (changed)
            PersistedKaraokeStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public Models.KaraokeSessionSnapshot GetPersistedKaraokeState()
    {
        lock (_persistedStateLock)
            return _persistedState.Clone();
    }

    public void SetPersistedKaraokeState(Models.KaraokeSessionSnapshot? snapshot, bool markHostRestore = false)
    {
        lock (_persistedStateLock)
        {
            _persistedState = snapshot?.Clone() ?? new Models.KaraokeSessionSnapshot();
            _hasHostPersistedSnapshot = snapshot is not null;
            _clientHydratedPersistedSnapshot = !markHostRestore && snapshot is null;
            _persistedStateVersion++;
        }
    }

    public JsonNode? GetWebSoundEffectsSnapshot()
    {
        lock (_persistedStateLock)
        {
            if (_cachedWebSoundEffects is not null)
                return _cachedWebSoundEffects.DeepClone();
        }
        try
        {
            if (File.Exists(_effectsPath))
                return JsonNode.Parse(File.ReadAllText(_effectsPath));
        }
        catch { /* ignore invalid effects json */ }
        return null;
    }

    public void SetWebSoundEffectsSnapshot(JsonNode? effects)
    {
        var copy = effects?.DeepClone();
        lock (_persistedStateLock)
            _cachedWebSoundEffects = copy;
        try
        {
            var dir = Path.GetDirectoryName(_effectsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            if (copy is null)
            {
                if (File.Exists(_effectsPath))
                    File.Delete(_effectsPath);
            }
            else
            {
                File.WriteAllText(_effectsPath, copy.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch { /* best effort sync to disk */ }
    }

    private void OnHubPersistentStateChanged(JsonNode? stateNode, string queueMode)
    {
        if (stateNode is not JsonObject obj)
            return;

        var incomingCurrent = (obj["currentSong"] ?? obj["currentVideo"])?.DeepClone();
        var incomingQueue = ParseNodeList(obj["queue"] ?? obj["playlist"], excludeId: ExtractSongId(incomingCurrent));
        var incomingHistory = ParseNodeList(obj["watchHistory"]);
        var incomingAutoPlay = obj.TryGetPropertyValue("autoPlayNext", out var apNode) && apNode is JsonValue apVal && apVal.TryGetValue<bool>(out var ap)
            ? ap
            : (bool?)null;
        var incomingQr = obj.TryGetPropertyValue("showStandbyQr", out var qrNode) && qrNode is JsonValue qrVal && qrVal.TryGetValue<bool>(out var qr)
            ? qr
            : (bool?)null;

        bool changed = false;
        lock (_persistedStateLock)
        {
            // Protect loaded .7zyx host data against initial blank WebView mount frames prior to hydration.
            bool incomingLooksEmpty = incomingCurrent is null && incomingQueue.Count == 0 && incomingHistory.Count == 0;
            bool hostHasItems = _persistedState.CurrentSong is not null
                || _persistedState.Queue.Count > 0
                || _persistedState.WatchHistory.Count > 0;
            if (_hasHostPersistedSnapshot && !_clientHydratedPersistedSnapshot && incomingLooksEmpty && hostHasItems)
                return;

            _clientHydratedPersistedSnapshot = true;
            _persistedState.CurrentSong = incomingCurrent;
            _persistedState.Queue = incomingQueue;
            if (incomingHistory.Count > 0 || (obj.TryGetPropertyValue("watchHistory", out var histNode) && histNode is JsonArray))
            {
                // Keep richer existing history merged if player sync only sent recent items unless player explicitly cleared
                if (incomingHistory.Count == 0 && obj["watchHistory"] is JsonArray arr && arr.Count == 0)
                    _persistedState.WatchHistory = new List<JsonNode>();
                else if (incomingHistory.Count > 0)
                    _persistedState.WatchHistory = incomingHistory;
            }
            _persistedState.QueueMode = KaraokeSessionHub.NormalizeQueueMode(queueMode);
            if (incomingAutoPlay.HasValue)
                _persistedState.AutoPlayNext = incomingAutoPlay.Value;
            if (incomingQr.HasValue)
                _persistedState.ShowStandbyQr = incomingQr.Value;
            _persistedState.UpdatedAtUtc = DateTime.UtcNow;
            _persistedStateVersion++;
            changed = true;
        }

        if (changed)
            PersistedKaraokeStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private static List<JsonNode> ParseNodeList(JsonNode? node, string? excludeId = null)
    {
        var list = new List<JsonNode>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            if (item is null) continue;
            var id = ExtractSongId(item);
            if (!string.IsNullOrEmpty(excludeId) && string.Equals(id, excludeId, StringComparison.Ordinal))
                continue;
            var copy = item.DeepClone();
            if (copy is not null)
                list.Add(copy);
        }
        return list;
    }

    private static string? ExtractSongId(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        if (obj.TryGetPropertyValue("id", out var idNode) && idNode is JsonValue val && val.TryGetValue<string>(out var s))
            return s;
        return null;
    }

    private KaraokeSessionHub.GuestPolicySnapshot BuildGuestPolicy()
    {
        var cur = _settings?.Current;
        return new KaraokeSessionHub.GuestPolicySnapshot(
            GuestRestrictControls: cur?.GuestModeRestrictControls ?? true,
            MaxQueuedPerGuest: cur?.GuestMaxQueuedSongs ?? 3,
            ShowUpNextBanner: cur?.ShowUpNextBannerOnTv ?? true,
            YouTubePlaybackMode: "Embed",
            QueueMode: KaraokeSessionHub.NormalizeQueueMode(cur?.QueueMode),
            ShowStandbyQr: cur?.ShowStandbyQr ?? true);
    }

    private static bool IsForcedGuestRequest(HttpContext ctx)
        => string.Equals(ctx.Request.Query["guest"].FirstOrDefault(), "1", StringComparison.Ordinal);

    private static bool HasForwardingProxyHeaders(HttpContext ctx)
    {
        var headers = ctx.Request.Headers;
        return headers.ContainsKey("CF-Connecting-IP")
            || headers.ContainsKey("X-Forwarded-For")
            || headers.ContainsKey("X-Forwarded-Host")
            || headers.ContainsKey("X-Real-IP")
            || headers.ContainsKey("Forwarded");
    }

    private static bool IsDirectLoopbackUnproxied(HttpContext ctx)
    {
        if (HasForwardingProxyHeaders(ctx))
            return false;

        var host = ctx.Request.Host.Host?.Trim() ?? string.Empty;
        if (host.Length > 0 &&
            !string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var remoteIp = ctx.Connection.RemoteIpAddress;
        if (remoteIp is null) return true;
        if (IPAddress.IsLoopback(remoteIp)) return true;
        if (remoteIp.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(remoteIp.MapToIPv4())) return true;
        return false;
    }

    private bool IsValidOperatorKey(string? candidateKey)
    {
        var supplied = candidateKey?.Trim() ?? string.Empty;
        if (supplied.Length == 0) return false;
        var expected = OperatorKey;
        if (expected.Length == 0) return false;

        var a = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private bool IsRequestOperatorAuthorized(HttpContext ctx, string? suppliedAdminKey = null)
    {
        if (IsForcedGuestRequest(ctx))
            return false;

        var candidate = !string.IsNullOrWhiteSpace(suppliedAdminKey)
            ? suppliedAdminKey
            : ctx.Request.Query["adminKey"].FirstOrDefault()
              ?? ctx.Request.Headers["x-operator-key"].FirstOrDefault();

        if (IsValidOperatorKey(candidate))
            return true;

        return IsDirectLoopbackUnproxied(ctx);
    }

    public Task BroadcastGuestPolicyAsync() => _hub.BroadcastGuestPolicyAsync();

    public void EnsureSessionRegistered(string token, string? password)
        => _hub.EnsureSessionRegistered(token, password);

    public int GetRemoteClientCount(string? token)
        => _hub.GetRemoteClientCount(token);

    public bool HasAuthenticatedPlayer(string? token)
        => _hub.HasAuthenticatedPlayer(token);

    public event Action<string, int>? RemoteClientsChanged
    {
        add => _hub.RemoteClientsChanged += value;
        remove => _hub.RemoteClientsChanged -= value;
    }

    public event Action<string, string, string?>? PlaybackCommandDispatched
    {
        add => _hub.PlaybackCommandDispatched += value;
        remove => _hub.PlaybackCommandDispatched -= value;
    }

    public async Task<bool> SendCommandAsync(string token, string command, object? data = null, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(command))
            return false;
        var dataNode = data is null ? null : JsonSerializer.SerializeToNode(data, WebJsonOptions);
        var (status, _) = await _hub.PostCommandAsync(token, command, dataNode, password);
        return status == StatusCodes.Status200OK;
    }

    public async Task<bool> StartAsync(int preferredPort = 19191, bool allowLan = false, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_disposed) return false;
            if (IsRunning) return true;

            var sanitizedPort = preferredPort <= 0 ? 0 : Math.Clamp(preferredPort, 1024, 65535);
            if (await TryStartCoreAsync(sanitizedPort, allowLan, ct))
                return true;
            if (sanitizedPort == 0)
                return false;

            _logger.LogWarning("Preferred embedded karaoke port {Port} is unavailable; falling back to dynamic port.", sanitizedPort);
            return await TryStartCoreAsync(0, allowLan, ct);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<bool> TryStartCoreAsync(int port, bool allowLan, CancellationToken ct)
    {
        WebApplication? candidate = null;
        try
        {
            var effectiveWebRoot = Directory.Exists(_webRootPath)
                ? _webRootPath
                : Path.Combine(Path.GetTempPath(), "ShowCuePlayerEmptyWebRoot");
            if (!Directory.Exists(effectiveWebRoot))
                Directory.CreateDirectory(effectiveWebRoot);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = Array.Empty<string>(),
                ContentRootPath = AppContext.BaseDirectory,
                WebRootPath = effectiveWebRoot
            });

            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Limits.MaxRequestBodySize = 10 * 1024 * 1024;
                if (allowLan)
                    options.ListenAnyIP(port);
                else
                    options.Listen(IPAddress.Loopback, port);
            });

            builder.Services.AddCors(options =>
            {
                options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
            });
            builder.Services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
                {
                    "application/javascript",
                    "application/json",
                    "text/css",
                    "text/html",
                    "image/svg+xml"
                });
            });

            candidate = builder.Build();
            ConfigurePipeline(candidate, effectiveWebRoot);

            await candidate.StartAsync(ct);

            var addresses = candidate.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses;
            var boundPort = ExtractBoundPort(addresses, port);
            if (boundPort <= 0)
            {
                await candidate.StopAsync(CancellationToken.None);
                await candidate.DisposeAsync();
                return false;
            }

            _app = candidate;
            _port = boundPort;
            _allowLanAccess = allowLan;
            _lanBaseUrl = allowLan ? DetectLanBaseUrl(boundPort) : null;
            if (allowLan)
                _logger.LogInformation(
                    "Embedded Karaoke API+Web server listening on {LocalUrl} (LAN: {LanUrl})",
                    LocalBaseUrl,
                    _lanBaseUrl ?? LocalBaseUrl);
            else
                _logger.LogInformation(
                    "Embedded Karaoke API+Web server listening on {LocalUrl} (localhost-only, LAN remote disabled)",
                    LocalBaseUrl);
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            if (candidate is not null)
            {
                try { await candidate.DisposeAsync(); } catch { /* ignore */ }
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start embedded Karaoke server on port {Port}", port);
            if (candidate is not null)
            {
                try { await candidate.DisposeAsync(); } catch { /* ignore */ }
            }
            return false;
        }
    }

    private void ConfigurePipeline(WebApplication app, string webRoot)
    {
        app.UseCors();
        app.UseResponseCompression();
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        });

        var contentTypes = new FileExtensionContentTypeProvider();
        var fileProvider = new PhysicalFileProvider(webRoot);
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            try { fileProvider.Dispose(); } catch { /* ignore */ }
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            ContentTypeProvider = contentTypes,
            OnPrepareResponse = ctx =>
            {
                var reqPath = ctx.Context.Request.Path.Value ?? string.Empty;
                if (reqPath.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
                    ctx.Context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
                else
                    ctx.Context.Response.Headers.CacheControl = "no-cache,no-store,must-revalidate";
            }
        });

        // ── WebSocket room relay (/ws) ───────────────────────────
        app.Map("/ws", async context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var upgradeAdminKey = context.Request.Query["adminKey"].FirstOrDefault();
            var forcedGuest = IsForcedGuestRequest(context);
            var isDirectLocal = !forcedGuest && IsDirectLoopbackUnproxied(context);
            var initialOp = IsRequestOperatorAuthorized(context, upgradeAdminKey);
            bool ResolveWsOperator(string? joinAdminKey)
            {
                if (forcedGuest) return false;
                var effectiveKey = string.IsNullOrWhiteSpace(joinAdminKey) ? upgradeAdminKey : joinAdminKey;
                if (IsValidOperatorKey(effectiveKey)) return true;
                return isDirectLocal;
            }

            using var ws = await context.WebSockets.AcceptWebSocketAsync();
            await _hub.HandleWebSocketAsync(
                ws,
                app.Lifetime.ApplicationStopping,
                isLocalOperator: initialOp,
                resolveOperator: ResolveWsOperator,
                isDirectLocal: isDirectLocal);
        });

        // ── Health & Network info ────────────────────────────────
        app.MapGet("/health", () => Results.Json(new
        {
            status = "ok",
            service = "7zyx Media Embedded API",
            websocket = true,
            port = _port,
            allowLan = _allowLanAccess,
            lanUrl = _lanBaseUrl
        }, WebJsonOptions));

        app.MapGet("/api/network/info", (HttpContext ctx) => Results.Json(new
        {
            isLocalServer = true,
            allowLan = _allowLanAccess,
            port = _port,
            localUrl = LocalBaseUrl,
            lanUrl = _allowLanAccess ? _lanBaseUrl : null,
            lanUrls = _allowLanAccess ? DetectAllLanBaseUrls(_port) : Array.Empty<string>(),
            isOperator = IsRequestOperatorAuthorized(ctx),
            isProxied = HasForwardingProxyHeaders(ctx)
        }, WebJsonOptions));

        // ── Stage TV idle screen customization ───────────────────
        app.MapGet("/api/stage/idle-config", () =>
        {
            var cur = _settings?.Current;
            var title = string.IsNullOrWhiteSpace(cur?.TvIdleTitle) ? "Chưa có bài hát nào cả" : cur!.TvIdleTitle.Trim();
            var subtitle = cur?.TvIdleSubtitle?.Trim() ?? "Đang chờ chọn bài hát để phát";
            var rawLogoPath = cur?.TvIdleLogoPath?.Trim() ?? string.Empty;
            string? fullLogoPath = null;
            if (!string.IsNullOrWhiteSpace(rawLogoPath))
            {
                try
                {
                    var candidatePath = Path.GetFullPath(rawLogoPath);
                    if (File.Exists(candidatePath))
                        fullLogoPath = candidatePath;
                }
                catch { /* invalid path characters */ }
            }
            var hasLogo = fullLogoPath is not null;
            var version = hasLogo
                ? $"{File.GetLastWriteTimeUtc(fullLogoPath!).Ticks}-{(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(fullLogoPath!)}"
                : "0";
            var policy = BuildGuestPolicy();
            return Results.Json(new
            {
                title,
                subtitle,
                hasCustomLogo = hasLogo,
                logoUrl = hasLogo ? $"/api/stage/idle-logo?v={version}" : null,
                youtubePlaybackMode = policy.YouTubePlaybackMode,
                showUpNextBanner = policy.ShowUpNextBanner,
                guestRestrictControls = policy.GuestRestrictControls,
                maxQueuedPerGuest = policy.MaxQueuedPerGuest,
                queueMode = policy.QueueMode,
                showStandbyQr = policy.ShowStandbyQr
            }, WebJsonOptions);
        });

        app.MapGet("/api/stage/guest-policy", (HttpContext ctx) =>
        {
            var policy = BuildGuestPolicy();
            var isOp = IsRequestOperatorAuthorized(ctx);
            return Results.Json(new
            {
                isOperator = isOp,
                guestRestrictControls = policy.GuestRestrictControls,
                maxQueuedPerGuest = policy.MaxQueuedPerGuest,
                showUpNextBanner = policy.ShowUpNextBanner,
                youtubePlaybackMode = policy.YouTubePlaybackMode,
                queueMode = policy.QueueMode,
                showStandbyQr = policy.ShowStandbyQr
            }, WebJsonOptions);
        });

        app.MapGet("/api/stage/persisted-state", () =>
        {
            Models.KaraokeSessionSnapshot snapshot;
            bool hasHostSnapshot;
            long version;
            lock (_persistedStateLock)
            {
                _clientHydratedPersistedSnapshot = true;
                snapshot = _persistedState.Clone();
                hasHostSnapshot = _hasHostPersistedSnapshot;
                version = _persistedStateVersion;
            }
            return Results.Json(new
            {
                status = "ok",
                hasSnapshot = hasHostSnapshot
                    || snapshot.Queue.Count > 0
                    || snapshot.WatchHistory.Count > 0
                    || snapshot.SearchHistory.Count > 0
                    || snapshot.SavedPlaylists.Count > 0
                    || snapshot.Favorites.Count > 0
                    || snapshot.CurrentSong is not null,
                version,
                state = snapshot
            }, WebJsonOptions);
        });

        app.MapPost("/api/stage/persisted-state", async (HttpContext ctx) =>
        {
            if (!IsRequestOperatorAuthorized(ctx))
                return Results.Json(new { error = "guest_restricted", message = "Chỉ máy chủ hoặc link Full mới được lưu trạng thái hệ thống" }, WebJsonOptions, statusCode: 403);

            var body = await ReadJsonNodeAsync(ctx);
            if (body is not JsonObject obj)
                return Results.Json(new { error = "Persisted state object required" }, WebJsonOptions, statusCode: 400);

            long nextVersion;
            lock (_persistedStateLock)
            {
                _clientHydratedPersistedSnapshot = true;
                if (obj.TryGetPropertyValue("currentSong", out var cs))
                    _persistedState.CurrentSong = cs?.DeepClone();
                if (obj.TryGetPropertyValue("queue", out var q))
                    _persistedState.Queue = ParseNodeList(q);
                if (obj.TryGetPropertyValue("watchHistory", out var wh))
                    _persistedState.WatchHistory = ParseNodeList(wh);
                if (obj.TryGetPropertyValue("searchHistory", out var sh) && sh is JsonArray shArr)
                {
                    _persistedState.SearchHistory = shArr
                        .Select(static x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : x?.ToString())
                        .Where(static s => !string.IsNullOrWhiteSpace(s))
                        .Select(static s => s!.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .Take(30)
                        .ToList();
                }
                if (obj.TryGetPropertyValue("savedPlaylists", out var sp))
                    _persistedState.SavedPlaylists = ParseNodeList(sp);
                if (obj.TryGetPropertyValue("favorites", out var fav))
                    _persistedState.Favorites = ParseNodeList(fav);
                if (obj.TryGetPropertyValue("queueMode", out var qm) && qm is JsonValue qmv && qmv.TryGetValue<string>(out var qms))
                    _persistedState.QueueMode = KaraokeSessionHub.NormalizeQueueMode(qms);
                if (obj.TryGetPropertyValue("autoPlayNext", out var ap) && ap is JsonValue apv && apv.TryGetValue<bool>(out var apb))
                    _persistedState.AutoPlayNext = apb;
                if (obj.TryGetPropertyValue("showStandbyQr", out var qr) && qr is JsonValue qrv && qrv.TryGetValue<bool>(out var qrb))
                    _persistedState.ShowStandbyQr = qrb;
                _persistedState.UpdatedAtUtc = DateTime.UtcNow;
                _persistedStateVersion++;
                nextVersion = _persistedStateVersion;
            }

            PersistedKaraokeStateChanged?.Invoke(this, EventArgs.Empty);
            return Results.Json(new { status = "ok", version = nextVersion }, WebJsonOptions);
        });

        app.MapGet("/api/stage/idle-logo", (HttpContext ctx) =>
        {
            var rawLogoPath = _settings?.Current?.TvIdleLogoPath?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawLogoPath))
                return Results.NotFound();
            string fullLogoPath;
            try { fullLogoPath = Path.GetFullPath(rawLogoPath); }
            catch { return Results.NotFound(); }
            if (!File.Exists(fullLogoPath))
                return Results.NotFound();
            var mime = Path.GetExtension(fullLogoPath).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".bmp" => "image/bmp",
                ".svg" => "image/svg+xml",
                _ => "application/octet-stream"
            };
            ctx.Response.Headers.CacheControl = "no-cache,no-store,must-revalidate";
            return Results.File(fullLogoPath, mime);
        });

        // ── Remote Control Session / Command / State REST ────────
        app.MapPost("/api/remote/session", async (HttpContext ctx) =>
        {
            var body = await ReadJsonObjectAsync(ctx);
            var (status, payload) = _hub.RegisterSession(
                GetString(body, "token"),
                GetString(body, "roomCode"),
                GetString(body, "password"),
                GetString(body, "currentPassword"));
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        app.MapPost("/api/remote/verify", async (HttpContext ctx) =>
        {
            var body = await ReadJsonObjectAsync(ctx);
            var (status, payload) = _hub.VerifyPassword(
                GetString(body, "token"),
                GetString(body, "password"));
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        app.MapGet("/api/remote/room/{code}", (string code) =>
        {
            var (status, payload) = _hub.LookupRoom(code);
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        app.MapPost("/api/remote/state", async (HttpContext ctx) =>
        {
            var body = await ReadJsonObjectAsync(ctx);
            var (status, payload) = await _hub.UpdateStateAsync(
                GetString(body, "token"),
                body?["state"]?.DeepClone());
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        app.MapGet("/api/remote/session/{token}", (string token) =>
        {
            var (status, payload) = _hub.GetSessionStatus(token);
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        app.MapPost("/api/remote/command", async (HttpContext ctx) =>
        {
            var body = await ReadJsonObjectAsync(ctx);
            var headerPwd = ctx.Request.Headers["x-session-password"].FirstOrDefault();
            var suppliedAdminKey = GetString(body, "adminKey")
                ?? GetString(body?["data"] as JsonObject, "adminKey")
                ?? ctx.Request.Headers["x-operator-key"].FirstOrDefault()
                ?? ctx.Request.Query["adminKey"].FirstOrDefault();
            var isOp = IsRequestOperatorAuthorized(ctx, suppliedAdminKey);
            var (status, payload) = await _hub.PostCommandAsync(
                GetString(body, "token"),
                GetString(body, "command") ?? GetString(body, "action"),
                (body?["data"] ?? body?["payload"])?.DeepClone(),
                GetString(body, "password") ?? headerPwd,
                isLocalOperator: isOp);
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        app.MapGet("/api/remote/commands/{token}", async (string token, CancellationToken ct) =>
        {
            var (status, payload) = await _hub.PollCommandsAsync(token, ct);
            return Results.Json(payload, WebJsonOptions, statusCode: status);
        });

        // ── Shared Sound Effects ─────────────────────────────────
        app.MapGet("/api/effects", async (CancellationToken ct) =>
        {
            await _effectsFileGate.WaitAsync(ct);
            try
            {
                if (!File.Exists(_effectsPath))
                    return Results.Json(new { }, WebJsonOptions);
                var jsonText = await File.ReadAllTextAsync(_effectsPath, ct);
                var node = JsonNode.Parse(jsonText);
                return Results.Json(node ?? new JsonObject(), WebJsonOptions);
            }
            catch
            {
                return Results.Json(new { }, WebJsonOptions);
            }
            finally
            {
                _effectsFileGate.Release();
            }
        });

        app.MapPost("/api/effects", async (HttpContext ctx) =>
        {
            var body = await ReadJsonNodeAsync(ctx);
            if (body is null)
                return Results.Json(new { error = "Effects data required" }, WebJsonOptions, statusCode: 400);

            await _effectsFileGate.WaitAsync(ctx.RequestAborted);
            try
            {
                var dir = Path.GetDirectoryName(_effectsPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                await File.WriteAllTextAsync(_effectsPath, body.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ctx.RequestAborted);
                var cloned = body.DeepClone();
                lock (_persistedStateLock)
                    _cachedWebSoundEffects = cloned;
                WebSoundEffectsChanged?.Invoke(cloned?.DeepClone());
                return Results.Json(new { status = "ok" }, WebJsonOptions);
            }
            finally
            {
                _effectsFileGate.Release();
            }
        });

        // ── YouTube & SoundCloud Fast Local Proxy ────────────────
        app.MapGet("/api/youtube/search-suggestions", async (HttpContext ctx, CancellationToken ct) =>
        {
            var q = ctx.Request.Query["q"].FirstOrDefault() ?? string.Empty;
            var results = await _youtube.GetSearchSuggestionsAsync(q, ct);
            return Results.Json(results, WebJsonOptions);
        });

        app.MapGet("/api/youtube/search-full", async (HttpContext ctx, CancellationToken ct) =>
        {
            var keyword = ctx.Request.Query["keyword"].FirstOrDefault()
                ?? ctx.Request.Query["q"].FirstOrDefault()
                ?? string.Empty;
            if (string.IsNullOrWhiteSpace(keyword))
                return Results.Json(new { error = "Keyword required" }, WebJsonOptions, statusCode: 400);

            var max = int.TryParse(ctx.Request.Query["maxResults"].FirstOrDefault(), out var m) ? m : 15;
            try
            {
                var results = await _youtube.SearchVideosAsync(keyword, max, ct);
                return Results.Json(results, WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        app.MapGet("/api/youtube/search", async (HttpContext ctx, CancellationToken ct) =>
        {
            var q = ctx.Request.Query["q"].FirstOrDefault()
                ?? ctx.Request.Query["keyword"].FirstOrDefault()
                ?? string.Empty;
            if (string.IsNullOrWhiteSpace(q))
                return Results.Json(new { error = "Query required" }, WebJsonOptions, statusCode: 400);

            var max = int.TryParse(ctx.Request.Query["maxResults"].FirstOrDefault(), out var m) ? m : 15;
            try
            {
                var results = await _youtube.SearchVideosAsync(q, max, ct);
                return Results.Json(results, WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        app.MapGet("/api/youtube/details", async (HttpContext ctx, CancellationToken ct) =>
        {
            var ids = ctx.Request.Query["ids"].FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(ids))
                return Results.Json(new { error = "Video IDs required" }, WebJsonOptions, statusCode: 400);

            var results = await _youtube.GetVideoDetailsAsync(ids, ct);
            return Results.Json(results, WebJsonOptions);
        });

        app.MapGet("/api/youtube/playlist", async (HttpContext ctx, CancellationToken ct) =>
        {
            var playlistId = ctx.Request.Query["playlistId"].FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(playlistId))
                return Results.Json(new { error = "Playlist ID required" }, WebJsonOptions, statusCode: 400);

            var max = int.TryParse(ctx.Request.Query["maxResults"].FirstOrDefault(), out var m) ? m : 25;
            try
            {
                var results = await _youtube.GetPlaylistAsync(playlistId, max, ct);
                return Results.Json(results, WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        app.MapGet("/api/youtube/channel", async (HttpContext ctx, CancellationToken ct) =>
        {
            var channelId = ctx.Request.Query["channelId"].FirstOrDefault()
                ?? ctx.Request.Query["handle"].FirstOrDefault()
                ?? ctx.Request.Query["id"].FirstOrDefault()
                ?? string.Empty;
            if (string.IsNullOrWhiteSpace(channelId))
                return Results.Json(new { error = "Channel ID required" }, WebJsonOptions, statusCode: 400);

            var max = int.TryParse(ctx.Request.Query["maxResults"].FirstOrDefault(), out var m) ? m : 25;
            try
            {
                var results = await _youtube.GetChannelVideosAsync(channelId, max, ct);
                return Results.Json(results, WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        app.MapGet("/api/youtube/trending-suggestions", async (HttpContext ctx, CancellationToken ct) =>
        {
            var max = int.TryParse(ctx.Request.Query["maxResults"].FirstOrDefault(), out var m) ? m : 10;
            try
            {
                var results = await _youtube.GetTrendingAsync(max, ct);
                return Results.Json(results, WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        app.MapGet("/api/youtube/related-videos", async (HttpContext ctx, CancellationToken ct) =>
        {
            var videoId = ctx.Request.Query["videoId"].FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(videoId))
                return Results.Json(new { error = "videoId param required" }, WebJsonOptions, statusCode: 400);

            var max = int.TryParse(ctx.Request.Query["maxResults"].FirstOrDefault(), out var m) ? m : 5;
            try
            {
                var results = await _youtube.GetRelatedVideosAsync(videoId, max, ct);
                return Results.Json(results, WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        app.MapGet("/api/youtube/stream/{id}", async (string id, CancellationToken ct) =>
        {
            var streamInfo = await _youtube.GetDirectStreamAsync(id, ct);
            return streamInfo is null
                ? Results.Json(new { error = "Could not find a working stream" }, WebJsonOptions, statusCode: 404)
                : Results.Json(streamInfo, WebJsonOptions);
        });

        app.MapGet("/api/youtube/stream-media/{id}", async (string id, HttpContext ctx, CancellationToken ct) =>
        {
            await _youtube.ProxyDirectStreamAsync(id, ctx, ct);
        });

        app.MapGet("/api/soundcloud/search", async (HttpContext ctx, CancellationToken ct) =>
        {
            var q = ctx.Request.Query["q"].FirstOrDefault()
                ?? ctx.Request.Query["query"].FirstOrDefault()
                ?? string.Empty;
            var clientId = ctx.Request.Query["client_id"].FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(q) || string.IsNullOrWhiteSpace(clientId))
                return Results.Json(new { error = "Missing q or client_id" }, WebJsonOptions, statusCode: 400);

            var limit = int.TryParse(ctx.Request.Query["limit"].FirstOrDefault(), out var l) ? l : 10;
            try
            {
                var raw = await _youtube.SearchSoundCloudAsync(q, limit, clientId, ct);
                return Results.Json(raw ?? new JsonObject(), WebJsonOptions);
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, WebJsonOptions, statusCode: 500);
            }
        });

        // ── SPA fallback (never intercept /api/* or /ws) ──────────
        app.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api") ||
                context.Request.Path.StartsWithSegments("/ws"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var indexPath = Path.Combine(webRoot, "index.html");
            if (!File.Exists(indexPath))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.Headers.CacheControl = "no-cache,no-store,must-revalidate";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.SendFileAsync(indexPath, context.RequestAborted);
        });
    }

    private async Task StopCoreAsync()
    {
        var app = _app;
        _app = null;
        _port = 0;
        _allowLanAccess = false;
        _lanBaseUrl = null;
        if (app is null) return;

        _hub.AbortAllPeers();
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await app.StopAsync(stopCts.Token);
        }
        catch { /* ignore shutdown errors */ }
        try
        {
            await app.DisposeAsync();
        }
        catch { /* ignore shutdown errors */ }
    }

    private static async Task<JsonObject?> ReadJsonObjectAsync(HttpContext ctx)
        => await ReadJsonNodeAsync(ctx) as JsonObject;

    private static async Task<JsonNode?> ReadJsonNodeAsync(HttpContext ctx)
    {
        try
        {
            return await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonObject? obj, string propertyName)
    {
        if (obj is null || !obj.TryGetPropertyValue(propertyName, out var node) || node is null)
            return null;
        try
        {
            return node.GetValue<string?>();
        }
        catch
        {
            return node.ToString();
        }
    }

    private static int ExtractBoundPort(ICollection<string>? addresses, int fallbackPort)
    {
        if (addresses is not null)
        {
            foreach (var addr in addresses)
            {
                if (Uri.TryCreate(addr.Replace("://+", "://127.0.0.1").Replace("://*", "://127.0.0.1"), UriKind.Absolute, out var uri) && uri.Port > 0)
                    return uri.Port;
            }
        }
        return fallbackPort;
    }

    private static string? DetectLanBaseUrl(int port)
        => DetectAllLanBaseUrls(port).FirstOrDefault();

    private static IReadOnlyList<string> DetectAllLanBaseUrls(int port)
    {
        try
        {
            var candidates = new List<(string Name, string Description, NetworkInterfaceType Type, IPAddress Address)>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(ua.Address)) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue;
                    candidates.Add((ni.Name, ni.Description, ni.NetworkInterfaceType, ua.Address));
                }
            }

            return RankLanIps(candidates)
                .Select(ip => $"http://{ip}:{port}")
                .ToArray();
        }
        catch { /* fallback to empty */ }
        return Array.Empty<string>();
    }

    private static readonly string[] VpnAdapterKeywords =
    {
        "Virtual", "Hyper-V", "VMware", "vEthernet",
        "Tailscale", "WireGuard", "ZeroTier", "Wintun", "OpenVPN"
    };

    internal static string? SelectPreferredLanIp(
        IEnumerable<(string Name, string Description, NetworkInterfaceType Type, IPAddress Address)> candidates)
        => RankLanIps(candidates, excludeVpnAdapters: true).FirstOrDefault();

    internal static IReadOnlyList<string> RankLanIps(
        IEnumerable<(string Name, string Description, NetworkInterfaceType Type, IPAddress Address)> candidates,
        bool excludeVpnAdapters = false)
    {
        var scored = new List<(string Ip, int Score)>();

        foreach (var (name, desc, niType, addr) in candidates)
        {
            var combined = $"{name} {desc}";
            bool isVpnOrVirtual = VpnAdapterKeywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase));
            if (excludeVpnAdapters && isVpnOrVirtual)
                continue;

            var b = addr.GetAddressBytes();
            if (b.Length != 4) continue;

            int score = 0;
            if (b[0] == 192 && b[1] == 168) score += 300;
            else if (b[0] == 10) score += 250;
            else if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) score += 200;
            else if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) score -= 200; // CGNAT / overlay VPN range
            else score += 50;

            if (niType == NetworkInterfaceType.Wireless80211 || niType == NetworkInterfaceType.Ethernet)
                score += 20;

            if (isVpnOrVirtual)
                score -= 400;

            scored.Add((addr.ToString(), score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .Select(x => x.Ip)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
            return;

        try
        {
            _hub.QueueModeChanged -= OnHubQueueModeChanged;
            _hub.PersistentStateChanged -= OnHubPersistentStateChanged;
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _disposed = true;
                await StopCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }
        catch (ObjectDisposedException) { /* already disposed */ }
        finally
        {
            try { _lifecycleGate.Dispose(); } catch { /* ignore */ }
            try { _effectsFileGate.Dispose(); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }
}
