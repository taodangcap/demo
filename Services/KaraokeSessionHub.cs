using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Timer = System.Threading.Timer;

namespace ShowCuePlayer.Services;

/// <summary>
/// Thread-safe in-memory session registry, WebSocket room relay, and async long-poll queue
/// replacing the external Node.js server.js relay with sub-millisecond loopback delivery.
/// </summary>
public sealed class KaraokeSessionHub : IDisposable
{
    private readonly ILogger<KaraokeSessionHub> _logger;
    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _roomCodeMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _cleanupTimer;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Raised when connected remote count changes for a session token.</summary>
    public event Action<string, int>? RemoteClientsChanged;

    /// <summary>Raised whenever an authorized command is dispatched for a session (token, command, optional videoTitle).</summary>
    public event Action<string, string, string?>? PlaybackCommandDispatched;

    public bool HasAuthenticatedPlayer(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessions.TryGetValue(token.Trim(), out var entry))
            return false;
        lock (entry.SyncRoot)
        {
            return entry.Peers.Any(p =>
                p.Socket.State == WebSocketState.Open &&
                string.Equals(p.Role, "player", StringComparison.OrdinalIgnoreCase) &&
                IsPeerAuthorizedLocked(entry, p));
        }
    }

    private void NotifyPlaybackCommandDispatched(string token, string command, JsonNode? data)
    {
        var handler = PlaybackCommandDispatched;
        if (handler is null || string.IsNullOrWhiteSpace(command)) return;
        string? title = null;
        try
        {
            if (data is JsonObject obj && obj.TryGetPropertyValue("video", out var videoNode))
                title = TryReadString(videoNode, "title");
        }
        catch { /* ignore malformed metadata */ }
        try { handler.Invoke(token, command, title); } catch { /* ignore subscriber errors */ }
    }

    public int GetRemoteClientCount(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessions.TryGetValue(token.Trim(), out var entry))
            return 0;
        lock (entry.SyncRoot)
        {
            return entry.Peers.Count(static p =>
                p.Socket.State == WebSocketState.Open &&
                string.Equals(p.Role, "remote", StringComparison.OrdinalIgnoreCase));
        }
    }

    public sealed class PendingCommand
    {
        public double Id { get; init; }
        public string Command { get; init; } = string.Empty;
        public JsonNode? Data { get; init; }
        public long Timestamp { get; init; }
    }

    public sealed record GuestPolicySnapshot(
        bool GuestRestrictControls,
        int MaxQueuedPerGuest,
        bool ShowUpNextBanner,
        string YouTubePlaybackMode);

    public Func<GuestPolicySnapshot>? GuestPolicyProvider { get; set; }

    public GuestPolicySnapshot GetCurrentGuestPolicy()
        => GuestPolicyProvider?.Invoke() ?? new GuestPolicySnapshot(true, 3, true, "Fallback");

    private sealed class WsPeer
    {
        public required WebSocket Socket { get; init; }
        public string Role { get; init; } = "remote";
        public bool IsLocalOperator { get; init; } = true;
        public bool Authenticated { get; set; }
        public string? AuthenticatedPassword { get; set; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }

    private sealed class SessionEntry
    {
        public object SyncRoot { get; } = new();
        public required string Token { get; init; }
        public string? RoomCode { get; set; }
        public string? Password { get; set; }
        public JsonNode? State { get; set; }
        public List<PendingCommand> Commands { get; } = new();
        public List<TaskCompletionSource<List<PendingCommand>>> Waiters { get; } = new();
        public List<WsPeer> Peers { get; } = new();
        public long LastActiveMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public long RemoteLastActiveMs { get; set; }
    }

    public KaraokeSessionHub(ILogger<KaraokeSessionHub> logger)
    {
        _logger = logger;
        _cleanupTimer = new Timer(_ => SweepStale(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Pre-registers the active desktop ShowCue session so Remote &amp; Player WebViews can connect immediately.
    /// </summary>
    public void EnsureSessionRegistered(string token, string? password)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        var cleanToken = token.Trim();
        var cleanPwd = string.IsNullOrWhiteSpace(password) ? null : password.Trim();

        var entry = _sessions.GetOrAdd(cleanToken, static t => new SessionEntry { Token = t });
        lock (entry.SyncRoot)
        {
            entry.Password = cleanPwd;
            entry.LastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    public (int StatusCode, object Payload) RegisterSession(
        string? token,
        string? roomCode,
        string? password,
        string? currentPassword)
    {
        if (string.IsNullOrWhiteSpace(token))
            return (400, new { error = "Token is required" });

        var cleanToken = token.Trim();
        var normalizedPwd = string.IsNullOrWhiteSpace(password) ? null : password.Trim();
        var entry = _sessions.GetOrAdd(cleanToken, static t => new SessionEntry { Token = t });
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        bool remoteConnected;
        string? effectiveRoomCode;
        bool requiresPassword;

        lock (entry.SyncRoot)
        {
            var existingPwd = string.IsNullOrWhiteSpace(entry.Password) ? null : entry.Password.Trim();
            if (normalizedPwd is not null && existingPwd is not null && !string.Equals(existingPwd, normalizedPwd, StringComparison.Ordinal))
            {
                var suppliedCurrent = currentPassword?.Trim() ?? string.Empty;
                if (!string.Equals(suppliedCurrent, existingPwd, StringComparison.Ordinal))
                {
                    return (401, new { error = "Không thể ghi đè mật khẩu phiên đang hoạt động" });
                }
            }

            entry.LastActiveMs = now;
            if (!string.IsNullOrWhiteSpace(roomCode))
                entry.RoomCode = roomCode.Trim();

            if (normalizedPwd is not null && existingPwd is null)
                entry.Password = normalizedPwd;
            else if (normalizedPwd is not null && existingPwd is not null &&
                     string.Equals(currentPassword?.Trim(), existingPwd, StringComparison.Ordinal))
                entry.Password = normalizedPwd;

            effectiveRoomCode = entry.RoomCode;
            requiresPassword = !string.IsNullOrWhiteSpace(entry.Password);
            remoteConnected = IsRemoteActiveLocked(entry, now);
        }

        if (!string.IsNullOrWhiteSpace(effectiveRoomCode))
        {
            foreach (var kv in _roomCodeMap)
            {
                if (string.Equals(kv.Value, cleanToken, StringComparison.OrdinalIgnoreCase))
                    _roomCodeMap.TryRemove(kv.Key, out _);
            }
            _roomCodeMap[effectiveRoomCode] = cleanToken;
        }

        return (200, new
        {
            status = "ok",
            connected = true,
            remoteConnected,
            roomCode = effectiveRoomCode,
            requiresPassword
        });
    }

    public (int StatusCode, object Payload) VerifyPassword(string? token, string? password)
    {
        if (string.IsNullOrWhiteSpace(token))
            return (400, new { error = "Token is required" });
        if (!_sessions.TryGetValue(token.Trim(), out var entry))
            return (404, new { error = "Session not found" });

        lock (entry.SyncRoot)
        {
            var requiredPwd = entry.Password?.Trim() ?? string.Empty;
            if (requiredPwd.Length == 0 || string.Equals(requiredPwd, password?.Trim() ?? string.Empty, StringComparison.Ordinal))
                return (200, new { status = "ok", verified = true });
        }

        return (401, new { status = "error", verified = false, message = "Mật khẩu session không chính xác" });
    }

    public (int StatusCode, object Payload) LookupRoom(string? code)
    {
        var cleanCode = code?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(cleanCode) ||
            !_roomCodeMap.TryGetValue(cleanCode, out var token) ||
            !_sessions.TryGetValue(token, out var entry))
        {
            return (404, new { error = "Room not found", code = cleanCode });
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool requiresPassword;
        lock (entry.SyncRoot)
        {
            entry.RemoteLastActiveMs = now;
            requiresPassword = !string.IsNullOrWhiteSpace(entry.Password);
        }

        return (200, new
        {
            status = "ok",
            token,
            roomCode = cleanCode,
            requiresPassword
        });
    }

    public async Task<(int StatusCode, object Payload)> UpdateStateAsync(string? token, JsonNode? state)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessions.TryGetValue(token.Trim(), out var entry))
            return (404, new { error = "Session not found" });

        List<WsPeer> targets;
        lock (entry.SyncRoot)
        {
            entry.State = state;
            entry.LastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            targets = entry.Peers.Where(static p => p.Socket.State == WebSocketState.Open).ToList();
        }

        if (targets.Count > 0)
        {
            var msg = JsonSerializer.SerializeToUtf8Bytes(new { type = "state_sync", state }, JsonOptions);
            await BroadcastBytesAsync(targets, msg);
        }

        return (200, new { status = "ok" });
    }

    public (int StatusCode, object Payload) GetSessionStatus(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessions.TryGetValue(token.Trim(), out var entry))
            return (404, new { status = "error", connected = false, message = "Session not found" });

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (entry.SyncRoot)
        {
            entry.LastActiveMs = now;
            entry.RemoteLastActiveMs = now;
            return (200, new
            {
                status = "ok",
                connected = true,
                requiresPassword = !string.IsNullOrWhiteSpace(entry.Password),
                state = entry.State ?? new JsonObject()
            });
        }
    }

    private static string? TryReadString(JsonNode? node, string propertyName)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(propertyName, out var child) || child is null)
            return null;
        if (child is JsonValue val && val.TryGetValue<string>(out var str))
            return str;
        return child is JsonValue scalar ? scalar.ToString() : null;
    }

    private static bool TryReadBool(JsonNode? node, string propertyName)
    {
        if (node is not JsonObject obj || !obj.TryGetPropertyValue(propertyName, out var child) || child is null)
            return false;
        if (child is JsonValue val && val.TryGetValue<bool>(out var b))
            return b;
        return string.Equals(child.ToString(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPeerAuthorizedLocked(SessionEntry entry, WsPeer peer)
    {
        var requiredPwd = entry.Password?.Trim() ?? string.Empty;
        if (requiredPwd.Length == 0) return true;
        return peer.Authenticated && string.Equals(peer.AuthenticatedPassword, requiredPwd, StringComparison.Ordinal);
    }

    private static (int StatusCode, string ErrorCode, string Message)? ValidateGuestCommandLocked(
        SessionEntry entry,
        bool isLocalOperator,
        string? command,
        JsonNode? data,
        GuestPolicySnapshot policy)
    {
        if (isLocalOperator || !policy.GuestRestrictControls)
            return null;

        var cmd = (command ?? string.Empty).Trim();
        if (cmd.Equals("addToSelected", StringComparison.OrdinalIgnoreCase))
        {
            if (policy.MaxQueuedPerGuest > 0)
            {
                var guestId = TryReadString(data?["video"], "requestedById")?.Trim()
                    ?? TryReadString(data, "guestId")?.Trim()
                    ?? TryReadString(data, "requestedById")?.Trim()
                    ?? string.Empty;
                if (guestId.Length > 0 && entry.State is JsonObject stObj &&
                    stObj.TryGetPropertyValue("playlist", out var plNode) && plNode is JsonArray plArr)
                {
                    var currentId = TryReadString(stObj["currentVideo"], "id")?.Trim();
                    int guestCount = 0;
                    foreach (var item in plArr)
                    {
                        if (TryReadBool(item, "isPlaying"))
                            continue;
                        var itemId = TryReadString(item, "id")?.Trim();
                        if (!string.IsNullOrEmpty(currentId) && string.Equals(itemId, currentId, StringComparison.Ordinal))
                            continue;
                        var owner = TryReadString(item, "requestedById")?.Trim();
                        if (string.Equals(owner, guestId, StringComparison.Ordinal))
                            guestCount++;
                    }
                    if (guestCount >= policy.MaxQueuedPerGuest)
                    {
                        return (429, "guest_quota_exceeded",
                            $"Bạn đã đặt tối đa {policy.MaxQueuedPerGuest} bài trong hàng chờ · vui lòng đợi hát xong rồi chọn tiếp!");
                    }
                }
            }
            return null;
        }

        if (cmd.Equals("removeFromSelected", StringComparison.OrdinalIgnoreCase))
        {
            var videoId = TryReadString(data, "videoId")?.Trim() ?? string.Empty;
            var guestId = TryReadString(data, "guestId")?.Trim()
                ?? TryReadString(data, "requestedById")?.Trim()
                ?? string.Empty;
            if (videoId.Length > 0 && guestId.Length > 0 && entry.State is JsonObject stObj &&
                stObj.TryGetPropertyValue("playlist", out var plNode) && plNode is JsonArray plArr)
            {
                foreach (var item in plArr)
                {
                    if (TryReadBool(item, "isPlaying"))
                        continue;
                    if (string.Equals(TryReadString(item, "id")?.Trim(), videoId, StringComparison.Ordinal) &&
                        string.Equals(TryReadString(item, "requestedById")?.Trim(), guestId, StringComparison.Ordinal))
                    {
                        return null;
                    }
                }
            }
            return (403, "guest_restricted", "Chế độ Khách chỉ cho phép hủy bài do chính bạn đặt");
        }

        return (403, "guest_restricted", "Chế độ Khách chỉ cho phép tìm bài và thêm vào hàng chờ");
    }

    public async Task BroadcastGuestPolicyAsync()
    {
        var policy = GetCurrentGuestPolicy();
        foreach (var entry in _sessions.Values)
        {
            List<WsPeer> peers;
            lock (entry.SyncRoot)
            {
                peers = entry.Peers.Where(static p => p.Socket.State == WebSocketState.Open).ToList();
            }
            foreach (var peer in peers)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "guest_policy_updated",
                    isOperator = peer.IsLocalOperator,
                    guestRestrictControls = policy.GuestRestrictControls,
                    maxQueuedPerGuest = policy.MaxQueuedPerGuest,
                    showUpNextBanner = policy.ShowUpNextBanner,
                    youtubePlaybackMode = policy.YouTubePlaybackMode
                }, JsonOptions);
                await SendTextSafeAsync(peer.Socket, peer, payload);
            }
        }
    }

    public async Task<(int StatusCode, object Payload)> PostCommandAsync(
        string? token,
        string? command,
        JsonNode? data,
        string? headerOrBodyPassword,
        bool isLocalOperator = true)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessions.TryGetValue(token.Trim(), out var entry))
            return (404, new { error = "Session not found" });

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var policy = GetCurrentGuestPolicy();
        PendingCommand cmd;
        List<WsPeer> wsTargets;
        List<TaskCompletionSource<List<PendingCommand>>> waitersToWake = new();
        List<PendingCommand> waiterPayload = new();

        lock (entry.SyncRoot)
        {
            var requiredPwd = entry.Password?.Trim() ?? string.Empty;
            if (requiredPwd.Length > 0)
            {
                var suppliedPwd = headerOrBodyPassword?.Trim()
                    ?? TryReadString(data, "password")?.Trim()
                    ?? TryReadString(data, "pwd")?.Trim()
                    ?? string.Empty;
                if (!string.Equals(requiredPwd, suppliedPwd, StringComparison.Ordinal))
                    return (401, new { error = "Yêu cầu mật khẩu để thực hiện lệnh điều khiển" });
            }

            if (ValidateGuestCommandLocked(entry, isLocalOperator, command, data, policy) is { } guestViolation)
                return (guestViolation.StatusCode, new { error = guestViolation.ErrorCode, message = guestViolation.Message });

            cmd = new PendingCommand
            {
                Id = now + Random.Shared.NextDouble(),
                Command = command ?? string.Empty,
                Data = data,
                Timestamp = now
            };
            entry.LastActiveMs = now;
            wsTargets = entry.Peers
                .Where(p => p.Socket.State == WebSocketState.Open && p.Role == "player" && IsPeerAuthorizedLocked(entry, p))
                .ToList();

            if (wsTargets.Count == 0)
            {
                entry.Commands.Add(cmd);
                if (entry.Commands.Count > 100)
                    entry.Commands.RemoveRange(0, entry.Commands.Count - 50);

                if (entry.Waiters.Count > 0)
                {
                    waitersToWake.AddRange(entry.Waiters);
                    entry.Waiters.Clear();
                    waiterPayload.AddRange(entry.Commands);
                    entry.Commands.Clear();
                }
            }
        }

        if (wsTargets.Count > 0)
        {
            var msg = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "command",
                id = cmd.Id,
                command = cmd.Command,
                data = cmd.Data,
                timestamp = cmd.Timestamp
            }, JsonOptions);
            await BroadcastBytesAsync(wsTargets, msg);
        }

        foreach (var waiter in waitersToWake)
            waiter.TrySetResult(waiterPayload);

        NotifyPlaybackCommandDispatched(entry.Token, cmd.Command, cmd.Data);

        return (200, new { status = "ok", commandId = cmd.Id });
    }

    public async Task<(int StatusCode, object Payload)> PollCommandsAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || !_sessions.TryGetValue(token.Trim(), out var entry))
            return (404, new { error = "Session not found" });

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        TaskCompletionSource<List<PendingCommand>> waiter;
        lock (entry.SyncRoot)
        {
            var remoteConnected = IsRemoteActiveLocked(entry, now);
            if (entry.Commands.Count > 0)
            {
                var queued = new List<PendingCommand>(entry.Commands);
                entry.Commands.Clear();
                entry.LastActiveMs = now;
                return (200, new { commands = queued, remoteConnected });
            }

            waiter = new TaskCompletionSource<List<PendingCommand>>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.Waiters.Add(waiter);
        }

        try
        {
            var completed = await Task.WhenAny(waiter.Task, Task.Delay(TimeSpan.FromSeconds(30), ct));
            List<PendingCommand> cmds = ReferenceEquals(completed, waiter.Task)
                ? await waiter.Task
                : new List<PendingCommand>();

            lock (entry.SyncRoot)
            {
                entry.Waiters.Remove(waiter);
                var remoteConnected = IsRemoteActiveLocked(entry, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return (200, new { commands = cmds, remoteConnected });
            }
        }
        catch (OperationCanceledException)
        {
            lock (entry.SyncRoot)
                entry.Waiters.Remove(waiter);
            return (200, new { commands = Array.Empty<PendingCommand>(), remoteConnected = false });
        }
    }

    public async Task HandleWebSocketAsync(WebSocket ws, CancellationToken serverCt, bool isLocalOperator = true)
    {
        SessionEntry? joinedSession = null;
        WsPeer? selfPeer = null;
        var buffer = new byte[16 * 1024];

        try
        {
            while (ws.State == WebSocketState.Open && !serverCt.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, serverCt);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    if (ms.Length + result.Count > 1024 * 1024)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Payload too large", CancellationToken.None);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                    continue;

                JsonObject? msg;
                try
                {
                    msg = JsonNode.Parse(ms.GetBuffer().AsSpan(0, (int)ms.Length)) as JsonObject;
                }
                catch
                {
                    continue;
                }
                if (msg is null) continue;

                var type = TryReadString(msg, "type") ?? string.Empty;
                switch (type)
                {
                    case "join":
                    {
                        var token = TryReadString(msg, "token")?.Trim();
                        var role = TryReadString(msg, "role")?.Trim();
                        if (string.IsNullOrEmpty(role)) role = "remote";

                        if (string.IsNullOrEmpty(token))
                        {
                            await SendTextSafeAsync(ws, selfPeer, JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "error",
                                message = "Token required"
                            }, JsonOptions));
                            continue;
                        }

                        var joinPwd = (TryReadString(msg, "password") ?? TryReadString(msg, "pwd"))?.Trim() ?? string.Empty;

                        // Detach previous session peer if re-joining cleanly on same socket
                        if (joinedSession is not null && selfPeer is not null)
                            RemovePeerAndNotifyAsync(joinedSession, selfPeer);

                        var entry = _sessions.GetOrAdd(token, static t => new SessionEntry { Token = t });
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        bool authenticated;
                        string? authPwd;
                        bool requiresPwd;
                        bool hasPlayer;
                        bool hasRemote;
                        int clientCount;
                        JsonNode? initialState = null;
                        List<WsPeer> otherPeers;
                        List<PendingCommand>? pendingPlayerCommands = null;

                        lock (entry.SyncRoot)
                        {
                            var requiredPwd = entry.Password?.Trim() ?? string.Empty;
                            requiresPwd = requiredPwd.Length > 0;
                            if (!requiresPwd)
                            {
                                authenticated = true;
                                authPwd = null;
                            }
                            else if (string.Equals(joinPwd, requiredPwd, StringComparison.Ordinal))
                            {
                                authenticated = true;
                                authPwd = requiredPwd;
                            }
                            else
                            {
                                authenticated = false;
                                authPwd = null;
                            }

                            selfPeer = new WsPeer
                            {
                                Socket = ws,
                                Role = (role ?? "remote").Trim().ToLowerInvariant(),
                                IsLocalOperator = isLocalOperator,
                                Authenticated = authenticated,
                                AuthenticatedPassword = authPwd
                            };
                            entry.Peers.Add(selfPeer);
                            entry.LastActiveMs = now;
                            if (selfPeer.Role == "remote")
                                entry.RemoteLastActiveMs = now;

                            joinedSession = entry;
                            (hasPlayer, hasRemote, clientCount) = GetPeerCountsLocked(entry);
                            otherPeers = entry.Peers.Where(p => !ReferenceEquals(p, selfPeer) && p.Socket.State == WebSocketState.Open).ToList();
                            if (selfPeer.Role == "remote")
                                initialState = entry.State;
                            else if (selfPeer.Role == "player" && authenticated && entry.Commands.Count > 0)
                            {
                                pendingPlayerCommands = new List<PendingCommand>(entry.Commands);
                                entry.Commands.Clear();
                            }
                        }

                        if (selfPeer.Role == "remote")
                            NotifyRemoteClientsChanged(token);

                        var joinPolicy = GetCurrentGuestPolicy();
                        var joinedPayload = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            type = "joined",
                            token,
                            role,
                            authenticated,
                            requiresPassword = requiresPwd,
                            hasPlayer,
                            hasRemote,
                            clientCount,
                            isOperator = isLocalOperator,
                            guestRestrictControls = joinPolicy.GuestRestrictControls,
                            maxQueuedPerGuest = joinPolicy.MaxQueuedPerGuest,
                            showUpNextBanner = joinPolicy.ShowUpNextBanner,
                            youtubePlaybackMode = joinPolicy.YouTubePlaybackMode
                        }, JsonOptions);
                        await SendTextSafeAsync(ws, selfPeer, joinedPayload);

                        if (pendingPlayerCommands is not null)
                        {
                            foreach (var pending in pendingPlayerCommands)
                            {
                                var pendingPayload = JsonSerializer.SerializeToUtf8Bytes(new
                                {
                                    type = "command",
                                    id = pending.Id,
                                    command = pending.Command,
                                    data = pending.Data,
                                    timestamp = pending.Timestamp
                                }, JsonOptions);
                                await SendTextSafeAsync(ws, selfPeer, pendingPayload);
                            }
                        }

                        if (otherPeers.Count > 0)
                        {
                            var peerJoinedPayload = JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "peer_joined",
                                role,
                                hasPlayer,
                                hasRemote,
                                clientCount
                            }, JsonOptions);
                            await BroadcastBytesAsync(otherPeers, peerJoinedPayload);
                        }

                        if (initialState is not null)
                        {
                            var stateSyncPayload = JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "state_sync",
                                state = initialState
                            }, JsonOptions);
                            await SendTextSafeAsync(ws, selfPeer, stateSyncPayload);
                        }
                        break;
                    }

                    case "auth":
                    {
                        if (selfPeer is null || joinedSession is null) continue;
                        var authPwd = (TryReadString(msg, "password") ?? TryReadString(msg, "pwd"))?.Trim() ?? string.Empty;
                        bool ok;
                        List<PendingCommand>? pendingAfterAuth = null;
                        lock (joinedSession.SyncRoot)
                        {
                            var requiredPwd = joinedSession.Password?.Trim() ?? string.Empty;
                            ok = requiredPwd.Length == 0 || string.Equals(requiredPwd, authPwd, StringComparison.Ordinal);
                            selfPeer.Authenticated = ok;
                            selfPeer.AuthenticatedPassword = ok && requiredPwd.Length > 0 ? requiredPwd : null;
                            if (ok && selfPeer.Role == "player" && joinedSession.Commands.Count > 0)
                            {
                                pendingAfterAuth = new List<PendingCommand>(joinedSession.Commands);
                                joinedSession.Commands.Clear();
                            }
                        }

                        var resp = ok
                            ? JsonSerializer.SerializeToUtf8Bytes(new { type = "auth_success", token = joinedSession.Token }, JsonOptions)
                            : JsonSerializer.SerializeToUtf8Bytes(new { type = "auth_failed", error = "Mật khẩu không chính xác" }, JsonOptions);
                        await SendTextSafeAsync(ws, selfPeer, resp);

                        if (pendingAfterAuth is not null)
                        {
                            foreach (var pending in pendingAfterAuth)
                            {
                                var pendingPayload = JsonSerializer.SerializeToUtf8Bytes(new
                                {
                                    type = "command",
                                    id = pending.Id,
                                    command = pending.Command,
                                    data = pending.Data,
                                    timestamp = pending.Timestamp
                                }, JsonOptions);
                                await SendTextSafeAsync(ws, selfPeer, pendingPayload);
                            }
                        }
                        break;
                    }

                    case "command":
                    {
                        if (joinedSession is null || selfPeer is null) continue;
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        PendingCommand cmd;
                        List<WsPeer> otherPeers;
                        List<TaskCompletionSource<List<PendingCommand>>> waitersToWake = new();
                        List<PendingCommand> waiterPayload = new();
                        bool unauthorized = false;
                        (int StatusCode, string ErrorCode, string Message)? guestViolation = null;
                        var cmdPolicy = GetCurrentGuestPolicy();

                        lock (joinedSession.SyncRoot)
                        {
                            var requiredPwd = joinedSession.Password?.Trim() ?? string.Empty;
                            if (requiredPwd.Length > 0 && !IsPeerAuthorizedLocked(joinedSession, selfPeer))
                            {
                                var cmdPwd = (TryReadString(msg, "password")
                                    ?? TryReadString(msg["data"], "password")
                                    ?? TryReadString(msg["data"], "pwd"))?.Trim() ?? string.Empty;
                                if (string.Equals(cmdPwd, requiredPwd, StringComparison.Ordinal))
                                {
                                    selfPeer.Authenticated = true;
                                    selfPeer.AuthenticatedPassword = requiredPwd;
                                }
                                else
                                {
                                    selfPeer.Authenticated = false;
                                    selfPeer.AuthenticatedPassword = null;
                                    unauthorized = true;
                                }
                            }

                            if (!unauthorized)
                            {
                                guestViolation = ValidateGuestCommandLocked(
                                    joinedSession,
                                    selfPeer.IsLocalOperator,
                                    TryReadString(msg, "command"),
                                    msg["data"],
                                    cmdPolicy);
                            }

                            if (unauthorized || guestViolation is not null)
                            {
                                cmd = default!;
                                otherPeers = new List<WsPeer>();
                            }
                            else
                            {
                                cmd = new PendingCommand
                                {
                                    Id = now + Random.Shared.NextDouble(),
                                    Command = TryReadString(msg, "command") ?? string.Empty,
                                    Data = msg["data"],
                                    Timestamp = now
                                };
                                joinedSession.LastActiveMs = now;
                                otherPeers = joinedSession.Peers
                                    .Where(p => !ReferenceEquals(p, selfPeer) && p.Socket.State == WebSocketState.Open && IsPeerAuthorizedLocked(joinedSession, p))
                                    .ToList();

                                var hasWsPlayer = joinedSession.Peers.Any(p =>
                                    p.Socket.State == WebSocketState.Open && p.Role == "player" && IsPeerAuthorizedLocked(joinedSession, p));
                                if (!hasWsPlayer)
                                {
                                    joinedSession.Commands.Add(cmd);
                                    if (joinedSession.Commands.Count > 100)
                                        joinedSession.Commands.RemoveRange(0, joinedSession.Commands.Count - 50);

                                    if (joinedSession.Waiters.Count > 0)
                                    {
                                        waitersToWake.AddRange(joinedSession.Waiters);
                                        joinedSession.Waiters.Clear();
                                        waiterPayload.AddRange(joinedSession.Commands);
                                        joinedSession.Commands.Clear();
                                    }
                                }
                            }
                        }

                        if (unauthorized)
                        {
                            await SendTextSafeAsync(ws, selfPeer, JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "error",
                                error = "unauthorized",
                                message = "Yêu cầu mật khẩu để điều khiển"
                            }, JsonOptions));
                            continue;
                        }

                        if (guestViolation is { } gv)
                        {
                            await SendTextSafeAsync(ws, selfPeer, JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "error",
                                error = gv.ErrorCode,
                                message = gv.Message
                            }, JsonOptions));
                            continue;
                        }

                        if (otherPeers.Count > 0)
                        {
                            var cmdPayload = JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "command",
                                id = cmd.Id,
                                command = cmd.Command,
                                data = cmd.Data,
                                timestamp = cmd.Timestamp
                            }, JsonOptions);
                            await BroadcastBytesAsync(otherPeers, cmdPayload);
                        }

                        foreach (var waiter in waitersToWake)
                            waiter.TrySetResult(waiterPayload);

                        NotifyPlaybackCommandDispatched(joinedSession.Token, cmd.Command, cmd.Data);

                        await SendTextSafeAsync(ws, selfPeer, JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            type = "ack",
                            id = cmd.Id
                        }, JsonOptions));
                        break;
                    }

                    case "state_sync":
                    {
                        if (joinedSession is null || selfPeer is null) continue;
                        if (selfPeer.Role != "player") continue;
                        var stateNode = msg["state"];
                        List<WsPeer> otherPeers;
                        bool allowed;
                        lock (joinedSession.SyncRoot)
                        {
                            allowed = IsPeerAuthorizedLocked(joinedSession, selfPeer);
                            if (allowed)
                            {
                                joinedSession.State = stateNode;
                                joinedSession.LastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                otherPeers = joinedSession.Peers
                                    .Where(p => !ReferenceEquals(p, selfPeer) && p.Socket.State == WebSocketState.Open)
                                    .ToList();
                            }
                            else
                            {
                                otherPeers = new List<WsPeer>();
                            }
                        }

                        if (!allowed)
                        {
                            await SendTextSafeAsync(ws, selfPeer, JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "error",
                                error = "unauthorized",
                                message = "Yêu cầu xác thực để đồng bộ trạng thái"
                            }, JsonOptions));
                            continue;
                        }

                        if (otherPeers.Count > 0)
                        {
                            var syncPayload = JsonSerializer.SerializeToUtf8Bytes(new
                            {
                                type = "state_sync",
                                state = stateNode
                            }, JsonOptions);
                            await BroadcastBytesAsync(otherPeers, syncPayload);
                        }
                        break;
                    }

                    case "ping":
                    {
                        var pong = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            type = "pong",
                            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        }, JsonOptions);
                        await SendTextSafeAsync(ws, selfPeer, pong);
                        break;
                    }

                    default:
                    {
                        if (joinedSession is null || selfPeer is null) continue;
                        List<WsPeer> otherPeers;
                        bool allowed;
                        lock (joinedSession.SyncRoot)
                        {
                            allowed = IsPeerAuthorizedLocked(joinedSession, selfPeer);
                            otherPeers = allowed
                                ? joinedSession.Peers
                                    .Where(p => !ReferenceEquals(p, selfPeer) && p.Socket.State == WebSocketState.Open && IsPeerAuthorizedLocked(joinedSession, p))
                                    .ToList()
                                : new List<WsPeer>();
                        }
                        if (allowed && otherPeers.Count > 0)
                        {
                            await BroadcastBytesAsync(otherPeers, Encoding.UTF8.GetBytes(msg.ToJsonString()));
                        }
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WebSocket loop ended");
        }
        finally
        {
            if (joinedSession is not null && selfPeer is not null)
                RemovePeerAndNotifyAsync(joinedSession, selfPeer);

            if (serverCt.IsCancellationRequested)
            {
                try { ws.Abort(); } catch { /* ignore */ }
            }
            else if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, closeCts.Token);
                }
                catch { /* ignore */ }
            }
        }
    }

    private void RemovePeerAndNotifyAsync(SessionEntry entry, WsPeer selfPeer)
    {
        bool hasPlayer;
        bool hasRemote;
        int clientCount;
        List<WsPeer> remaining;
        lock (entry.SyncRoot)
        {
            entry.Peers.Remove(selfPeer);
            (hasPlayer, hasRemote, clientCount) = GetPeerCountsLocked(entry);
            remaining = entry.Peers.Where(static p => p.Socket.State == WebSocketState.Open).ToList();
        }

        if (selfPeer.Role == "remote")
            NotifyRemoteClientsChanged(entry.Token);

        if (remaining.Count > 0)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "peer_left",
                role = selfPeer.Role,
                hasPlayer,
                hasRemote,
                clientCount
            }, JsonOptions);
            _ = BroadcastBytesAsync(remaining, payload);
        }
    }

    private void NotifyRemoteClientsChanged(string token)
    {
        try
        {
            RemoteClientsChanged?.Invoke(token, GetRemoteClientCount(token));
        }
        catch { /* ignore listener exceptions */ }
    }

    private static (bool HasPlayer, bool HasRemote, int ClientCount) GetPeerCountsLocked(SessionEntry entry)
    {
        bool hasPlayer = false;
        bool hasRemote = false;
        int count = 0;
        foreach (var p in entry.Peers)
        {
            if (p.Socket.State != WebSocketState.Open) continue;
            count++;
            if (string.Equals(p.Role, "player", StringComparison.OrdinalIgnoreCase)) hasPlayer = true;
            if (string.Equals(p.Role, "remote", StringComparison.OrdinalIgnoreCase)) hasRemote = true;
        }
        return (hasPlayer, hasRemote, count);
    }

    private static bool IsRemoteActiveLocked(SessionEntry entry, long nowMs)
    {
        if (entry.Peers.Any(static p => p.Socket.State == WebSocketState.Open && p.Role == "remote"))
            return true;
        return entry.RemoteLastActiveMs > 0 && nowMs - entry.RemoteLastActiveMs < 10_000;
    }

    private static async Task BroadcastBytesAsync(List<WsPeer> peers, ReadOnlyMemory<byte> payload)
    {
        if (peers.Count == 1)
        {
            await SendTextSafeAsync(peers[0].Socket, peers[0], payload);
            return;
        }

        var tasks = new Task[peers.Count];
        for (int i = 0; i < peers.Count; i++)
            tasks[i] = SendTextSafeAsync(peers[i].Socket, peers[i], payload);
        await Task.WhenAll(tasks);
    }

    private static async Task SendTextSafeAsync(WebSocket ws, WsPeer? peer, ReadOnlyMemory<byte> payload)
    {
        if (ws.State != WebSocketState.Open) return;
        if (peer is null)
        {
            try { await ws.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None); }
            catch { /* closed */ }
            return;
        }

        try
        {
            await peer.SendLock.WaitAsync();
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(payload, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally
            {
                peer.SendLock.Release();
            }
        }
        catch { /* disconnected or disposed */ }
    }

    private void SweepStale()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var kv in _sessions)
        {
            var entry = kv.Value;
            lock (entry.SyncRoot)
            {
                entry.Peers.RemoveAll(static p => p.Socket.State is WebSocketState.Closed or WebSocketState.Aborted);
                if (entry.Peers.Count == 0 && entry.Waiters.Count == 0 && now - entry.LastActiveMs > 24 * 60 * 60 * 1000L)
                {
                    if (_sessions.TryRemove(kv.Key, out _) && !string.IsNullOrEmpty(entry.RoomCode))
                        _roomCodeMap.TryRemove(entry.RoomCode, out _);
                }
            }
        }
    }

    public void AbortAllPeers()
    {
        foreach (var kv in _sessions)
        {
            var entry = kv.Value;
            List<WebSocket> sockets;
            List<TaskCompletionSource<List<PendingCommand>>> waiters;
            lock (entry.SyncRoot)
            {
                sockets = entry.Peers.Select(static p => p.Socket).ToList();
                entry.Peers.Clear();
                waiters = entry.Waiters.ToList();
                entry.Waiters.Clear();
            }
            foreach (var waiter in waiters)
                waiter.TrySetResult(new List<PendingCommand>());
            foreach (var socket in sockets)
            {
                try { socket.Abort(); } catch { /* ignore */ }
            }
        }
    }

    public void Dispose()
    {
        AbortAllPeers();
        _cleanupTimer.Dispose();
    }
}
