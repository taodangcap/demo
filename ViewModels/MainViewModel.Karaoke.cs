using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;

namespace ShowCuePlayer.ViewModels;

public sealed partial class MainViewModel
{
    // ─── Karaoke Session & Embedded Server State ──────────────────
    [ObservableProperty] private string _karaokeSessionId = string.Empty;
    [ObservableProperty] private string _karaokeDefaultSessionId = "MIXH88";
    [ObservableProperty] private string _karaokeDefaultPassword = "1234";
    [ObservableProperty] private string _karaokeSessionPassword = "1234";
    [ObservableProperty] private bool _isUsingDefaultSession = true;
    [ObservableProperty] private string _karaokeRemoteUrl = "http://127.0.0.1:19191/remote?session=";
    /// <summary>LAN-reachable guest remote URL when embedded server is active.</summary>
    [ObservableProperty] private string _karaokeShareUrl = string.Empty;
    /// <summary>Full operator remote share URL (includes secret adminKey).</summary>
    [ObservableProperty] private string _karaokeFullShareUrl = string.Empty;
    private readonly SemaphoreSlim _embeddedServerGate = new(1, 1);
    private int _lastAppliedEmbeddedPort = 19191;
    private bool _lastAppliedAllowLan;

    /// <summary>OUTPUT master player URL (registers remote session).</summary>
    [ObservableProperty] private string _karaokePlayerUrl = "http://127.0.0.1:19191/player";
    [ObservableProperty] private int _connectedRemoteCount;

    public bool AllowLanRemoteAccess => Settings.Current.AllowLanRemoteAccess;
    public bool IsLanServerListening => _localServer.IsRunning && _localServer.AllowLanAccess;
    public bool IsTunnelRunning => _tunnel?.IsRunning == true;
    public bool IsTunnelStarting => _tunnel?.IsStarting == true;
    public string? KaraokeTunnelPublicUrl => _tunnel?.PublicUrl;
    public string TunnelStatusText => _tunnel?.StatusText ?? "Tunnel đang tắt";
    public bool IsRemoteAccessEnabled => AllowLanRemoteAccess || IsTunnelRunning;
    public IReadOnlyList<string> AvailableLanBaseUrls => _localServer.GetAllLanBaseUrls();
    public string ConnectedRemoteBadgeText => ConnectedRemoteCount > 0
        ? $"📱 {ConnectedRemoteCount} thiết bị"
        : "📱 0 khách";
    public bool IsEmbeddedServerRunning => _localServer.IsRunning;
    public int EmbeddedServerPort => _localServer.Port;
    public bool IsKaraokePlayerConnected => !_localServer.IsRunning || _localServer.HasAuthenticatedPlayer(KaraokeSessionId);
    public string EmbeddedServerBadgeText => _localServer.IsRunning
        ? (IsTunnelRunning
            ? (_localServer.AllowLanAccess ? "🌐 TUNNEL + LAN" : "🌐 TUNNEL")
            : (_localServer.AllowLanAccess
                ? $"LAN :{_localServer.Port}"
                : $"🔒 MÁY CHỦ :{_localServer.Port}"))
        : "huy.sale";

    /// <summary>Màn chiếu karaoke (secondary) đang bật.</summary>
    [ObservableProperty] private bool _isKaraokeOutputOn;
    /// <summary>Player master đã báo ready qua bridge.</summary>
    [ObservableProperty] private bool _karaokeMasterReady;
    /// <summary>Bài đang phát (từ bridge).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderNowPlayingText))]
    private string _karaokeNowTitle = "—";
    /// <summary>Visual playback state for the top header pill ("Playing", "Paused", "Idle").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderNowPlayingVisualState))]
    private string _karaokePlaybackVisualState = "Idle";
    /// <summary>Dòng status cố định trên panel karaoke.</summary>
    [ObservableProperty] private string _karaokeStatusText = "Karaoke OFF · chỉ operator";
    /// <summary>Nhãn nút ON/OFF chính.</summary>
    [ObservableProperty] private string _karaokeOnOffLabel = "KARAOKE ON";
    /// <summary>Màu gợi ý: true = đang ON (nút đỏ OFF), false = OFF (nút xanh ON).</summary>
    [ObservableProperty] private bool _karaokeOnOffIsDanger;
    /// <summary>Vị trí và chế độ của cửa sổ Program đang dùng.</summary>
    [ObservableProperty] private string _programOutputModeText = "ĐÃ TẮT";
    /// <summary>OBS-style PROGRAM tally pill text (e.g. ● LIVE · M2 FULL, ● LIVE · CỬA SỔ, ● PREVIEW).</summary>
    [ObservableProperty] private string _programTallyText = "● OFFLINE";
    /// <summary>OBS-style PROGRAM tally state ("LIVE", "PREVIEW", "OFF").</summary>
    [ObservableProperty] private string _programTallyState = "OFF";
    /// <summary>Active output window state ("PREVIEW", "WINDOWED", "FULLSCREEN", "OFF").</summary>
    [ObservableProperty] private string _programOutputTargetState = "OFF";
    [ObservableProperty] private bool _karaokeAutoNextEnabled;
    [ObservableProperty] private string _karaokeAutoNextLabel = "AUTO: OFF";
    /// <summary>Test 1 màn: karaoke OUTPUT = cửa sổ windowed trên cùng màn.</summary>
    [ObservableProperty] private bool _isKaraokeSingleScreenTest = true;
    /// <summary>Nhãn nút test 1 màn.</summary>
    [ObservableProperty] private string _karaokeSingleScreenTestLabel = "Test 1 màn: ON";

    /// <summary>Raised when karaoke URLs should be applied (open remote / refresh player).</summary>
    public event EventHandler? KaraokeUrlsChanged;
    public event EventHandler? KaraokeAutoNextChanged;
    /// <summary>Raised to toggle karaoke secondary output from VM (Space/GO on karaoke tab).</summary>
    public event EventHandler? KaraokeToggleOutputRequested;
    public event Action<string>? MixerKaraokeTakeRequested;
    /// <summary>Raised when an authorized playback command (playVideo, next, replay, etc.) arrives at the local Karaoke hub.</summary>
    public event Action<string, string?>? KaraokePlaybackCommandDispatched;
    /// <summary>Raised when Esc is used on Karaoke tab — MainWindow closes secondary WebView.</summary>
    public event EventHandler? KaraokeOutputStopRequested;

    partial void OnConnectedRemoteCountChanged(int value)
        => OnPropertyChanged(nameof(ConnectedRemoteBadgeText));

    partial void OnIsKaraokeOutputOnChanged(bool value)
    {
        OnPropertyChanged(nameof(CanTurnOffExternalOutput));
        RefreshProgramTally();
    }

    partial void OnProgramOutputModeTextChanged(string value)
        => RefreshProgramTally();

    private void OnLocalServerRemoteClientsChanged(string token, int remoteCount)
    {
        if (!string.Equals(token, KaraokeSessionId?.Trim(), StringComparison.OrdinalIgnoreCase))
            return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() => ConnectedRemoteCount = remoteCount);
    }

    private void OnLocalServerPlaybackCommandDispatched(string token, string command, string? videoTitle)
    {
        if (!string.Equals(token, KaraokeSessionId?.Trim(), StringComparison.OrdinalIgnoreCase))
            return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() => KaraokePlaybackCommandDispatched?.Invoke(command, videoTitle));
    }

    private void OnKaraokeTunnelStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        void Notify()
        {
            OnPropertyChanged(nameof(IsTunnelRunning));
            OnPropertyChanged(nameof(IsTunnelStarting));
            OnPropertyChanged(nameof(KaraokeTunnelPublicUrl));
            OnPropertyChanged(nameof(TunnelStatusText));
            OnPropertyChanged(nameof(IsRemoteAccessEnabled));
            OnPropertyChanged(nameof(EmbeddedServerBadgeText));
            RebuildKaraokeUrls();
        }

        if (dispatcher is null || dispatcher.CheckAccess())
            Notify();
        else if (!dispatcher.HasShutdownStarted)
            dispatcher.BeginInvoke(Notify);
    }

    public string EnsureKaraokeOperatorKey()
    {
        var key = Settings.Current.KaraokeOperatorKey?.Trim() ?? string.Empty;
        if (key.Length < 12)
        {
            key = LocalKaraokeServer.GenerateOperatorKey();
            Settings.Current.KaraokeOperatorKey = key;
            if (_isInitialized && !_suppressProjectAutoSave)
            {
                _ = Settings.SaveAsync();
                ScheduleProjectAutoSave();
            }
        }
        _localServer.SetOperatorKey(key);
        return key;
    }

    public string RegenerateKaraokeOperatorKey()
    {
        var nextKey = LocalKaraokeServer.GenerateOperatorKey();
        Settings.Current.KaraokeOperatorKey = nextKey;
        _localServer.SetOperatorKey(nextKey);
        _ = Settings.SaveAsync();
        ScheduleProjectAutoSave();
        RebuildKaraokeUrls();
        StatusMessage = "🔄 Đã tạo lại mã bảo mật Link FULL mới (link cũ đã thu hồi)";
        return nextKey;
    }

    public async Task<string?> StartKaraokeTunnelAsync()
    {
        if (_tunnel is null) return null;
        if (!_localServer.IsRunning)
        {
            var port = Math.Clamp(Settings.Current.EmbeddedKaraokePort, 1024, 65535);
            await _localServer.StartAsync(port, Settings.Current.AllowLanRemoteAccess);
            OnPropertyChanged(nameof(IsEmbeddedServerRunning));
            OnPropertyChanged(nameof(EmbeddedServerPort));
        }

        EnsureKaraokeOperatorKey();
        var publicUrl = await _tunnel.StartAsync(_localServer.Port);
        RebuildKaraokeUrls(commitToHub: true);
        RefreshKaraokeStatusUi();
        if (!string.IsNullOrWhiteSpace(publicUrl))
            StatusMessage = $"🌐 Tunnel sẵn sàng: {publicUrl}";
        else if (!string.IsNullOrWhiteSpace(_tunnel.LastError))
            StatusMessage = $"⚠ Không mở được Tunnel: {_tunnel.LastError}";
        return publicUrl;
    }

    public async Task StopKaraokeTunnelAsync()
    {
        if (_tunnel is null) return;
        await _tunnel.StopAsync();
        RebuildKaraokeUrls();
        RefreshKaraokeStatusUi();
        StatusMessage = "⏹ Đã tắt Tunnel Internet";
    }

    public async Task SetAutoStartKaraokeTunnelAsync(bool enabled)
    {
        Settings.Current.AutoStartKaraokeTunnel = enabled;
        await Settings.SaveAsync();
        ScheduleProjectAutoSave();
    }

    /// <summary>Live-toggle LAN remote access, persist settings, and await Kestrel rebind before returning.</summary>
    public async Task<bool> SetAllowLanRemoteAccessAsync(bool allowLan)
    {
        Settings.Current.AllowLanRemoteAccess = allowLan;
        await Settings.SaveAsync();
        await ApplyEmbeddedServerSettingAsync(Settings.Current);
        OnPropertyChanged(nameof(AllowLanRemoteAccess));
        OnPropertyChanged(nameof(IsLanServerListening));
        OnPropertyChanged(nameof(IsRemoteAccessEnabled));
        OnPropertyChanged(nameof(AvailableLanBaseUrls));
        OnPropertyChanged(nameof(EmbeddedServerBadgeText));
        return _localServer.IsRunning && _localServer.AllowLanAccess == allowLan;
    }

    public Task<bool> SendKaraokeHubCommandAsync(string command, object? data = null)
    {
        if (!_localServer.IsRunning || string.IsNullOrWhiteSpace(KaraokeSessionId))
            return Task.FromResult(false);
        return _localServer.SendCommandAsync(KaraokeSessionId, command, data, KaraokeSessionPassword);
    }

    private async Task ApplyEmbeddedServerSettingAsync(AppSettings s)
    {
        await _embeddedServerGate.WaitAsync();
        try
        {
            bool changed = false;
            var requestedPort = Math.Clamp(s.EmbeddedKaraokePort, 1024, 65535);
            var requestedAllowLan = s.AllowLanRemoteAccess;
            if (s.UseEmbeddedKaraokeServer && !_localServer.IsRunning)
            {
                await _localServer.StartAsync(requestedPort, requestedAllowLan);
                _lastAppliedEmbeddedPort = requestedPort;
                _lastAppliedAllowLan = requestedAllowLan;
                changed = true;
            }
            else if (!s.UseEmbeddedKaraokeServer && _localServer.IsRunning)
            {
                if (_tunnel?.IsRunning == true)
                    await _tunnel.StopAsync();
                await _localServer.StopAsync();
                changed = true;
            }
            else if (s.UseEmbeddedKaraokeServer && _localServer.IsRunning &&
                     (requestedPort != _lastAppliedEmbeddedPort || requestedAllowLan != _lastAppliedAllowLan))
            {
                bool portChanged = requestedPort != _lastAppliedEmbeddedPort;
                bool wasTunnelRunning = _tunnel?.IsRunning == true;
                await _localServer.StopAsync();
                await _localServer.StartAsync(requestedPort, requestedAllowLan);
                _lastAppliedEmbeddedPort = requestedPort;
                _lastAppliedAllowLan = requestedAllowLan;
                changed = true;
                if (portChanged && wasTunnelRunning && _tunnel is not null)
                    _ = _tunnel.StartAsync(_localServer.Port);
            }

            if (s.UseEmbeddedKaraokeServer && _localServer.IsRunning && s.AutoStartKaraokeTunnel &&
                _tunnel is { IsRunning: false, IsStarting: false })
            {
                _ = _tunnel.StartAsync(_localServer.Port);
            }
            else if (!s.AutoStartKaraokeTunnel && changed && !_localServer.AllowLanAccess && _tunnel?.IsRunning == true)
            {
                // Keep manual tunnel running unless embedded server itself stopped.
            }

            if (changed)
            {
                OnPropertyChanged(nameof(IsEmbeddedServerRunning));
                OnPropertyChanged(nameof(EmbeddedServerPort));
                OnPropertyChanged(nameof(AllowLanRemoteAccess));
                OnPropertyChanged(nameof(IsLanServerListening));
                OnPropertyChanged(nameof(IsRemoteAccessEnabled));
                OnPropertyChanged(nameof(AvailableLanBaseUrls));
                OnPropertyChanged(nameof(EmbeddedServerBadgeText));
                RebuildKaraokeUrls(commitToHub: true);
                RefreshKaraokeStatusUi();
                KaraokeUrlsChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _embeddedServerGate.Release();
        }
    }

    partial void OnIsKaraokeSingleScreenTestChanged(bool value)
    {
        Settings.Current.KaraokeSingleScreenTest = value;
        _ = Settings.SaveAsync();
        RefreshKaraokeSingleScreenTestLabel();
        RefreshKaraokeStatusUi();
        StatusMessage = value
            ? "Karaoke Test 1 màn: ON — OUTPUT mở cửa sổ trên cùng màn"
            : "Karaoke Test 1 màn: OFF — OUTPUT fullscreen màn đã chọn";
    }

    private void RefreshKaraokeSingleScreenTestLabel()
    {
        KaraokeSingleScreenTestLabel = IsKaraokeSingleScreenTest ? "Test 1 màn: ON" : "Test 1 màn: OFF";
    }

    [RelayCommand]
    private void ToggleKaraokeSingleScreenTest()
    {
        if (GuardIfLocked("change Karaoke screen mode")) return;
        IsKaraokeSingleScreenTest = !IsKaraokeSingleScreenTest;
    }

    partial void OnKaraokeSessionIdChanged(string value)
    {
        RebuildKaraokeUrls();
        Settings.Current.KaraokeSessionId = value?.Trim() ?? string.Empty;
        if (IsUsingDefaultSession)
            Settings.Current.KaraokeDefaultSessionId = Settings.Current.KaraokeSessionId;
        _ = Settings.SaveDebouncedAsync();
        RefreshKaraokeStatusUi();
    }

    partial void OnKaraokeSessionPasswordChanged(string value)
    {
        var pwd = value?.Trim() ?? string.Empty;
        Settings.Current.KaraokeSessionPassword = pwd;
        if (IsUsingDefaultSession)
            Settings.Current.KaraokeDefaultPassword = pwd;
        _ = Settings.SaveDebouncedAsync();
        RebuildKaraokeUrls();
        if (IsKaraokeOutputOn)
            StatusMessage = "Đã thay đổi mã PIN · bấm SYNC để áp dụng lên màn chiếu";
    }

    partial void OnKaraokeDefaultSessionIdChanged(string value)
    {
        Settings.Current.KaraokeDefaultSessionId = value?.Trim() ?? "MIXH88";
        _ = Settings.SaveDebouncedAsync();
    }

    partial void OnKaraokeDefaultPasswordChanged(string value)
    {
        Settings.Current.KaraokeDefaultPassword = value?.Trim() ?? "1234";
        _ = Settings.SaveDebouncedAsync();
    }

    private void RebuildKaraokeUrls(bool commitToHub = false)
    {
        bool useLocal = Settings.Current.UseEmbeddedKaraokeServer && _localServer.IsRunning;
        var baseRemote = useLocal
            ? $"{_localServer.LocalBaseUrl}/remote?session="
            : (string.IsNullOrWhiteSpace(Settings.Current.KaraokeRemoteBaseUrl)
                ? "https://huy.sale/remote?session="
                : Settings.Current.KaraokeRemoteBaseUrl);
        var playerBase = useLocal
            ? $"{_localServer.LocalBaseUrl}/player"
            : (string.IsNullOrWhiteSpace(Settings.Current.KaraokePlayerUrl)
                ? "https://huy.sale/player"
                : Settings.Current.KaraokePlayerUrl.Trim());

        var session = (KaraokeSessionId ?? string.Empty).Trim();
        // Cho phép dán full URL remote — tách session
        if (session.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var sid = ExtractSessionFromUrl(session);
            if (!string.IsNullOrEmpty(sid) && !string.Equals(sid, KaraokeSessionId, StringComparison.Ordinal))
            {
                KaraokeSessionId = sid;
                return;
            }
            if (!string.IsNullOrEmpty(sid))
                session = sid;
        }

        var remoteBase = StripQueryParams(
            baseRemote,
            "session", "token", "op", "operator", "host", "embed", "ui", "layout", "autonext", "pwd", "pin");
        KaraokeRemoteUrl = AppendOrReplaceQuery(remoteBase, "session", session);

        // Operator desk flags — KTV remote ẩn QR/share khi embed ShowCue
        if (!string.IsNullOrEmpty(session))
        {
            KaraokeRemoteUrl = AppendOrReplaceQuery(KaraokeRemoteUrl, "op", "1");
            KaraokeRemoteUrl = AppendOrReplaceQuery(KaraokeRemoteUrl, "host", "showcue");
            KaraokeRemoteUrl = AppendOrReplaceQuery(KaraokeRemoteUrl, "embed", "1");
        }

        // UI layout remote: phone (mobile) | pc (desktop)
        KaraokeRemoteUrl = AppendOrReplaceQuery(KaraokeRemoteUrl, "ui", "pc");
        KaraokeRemoteUrl = AppendOrReplaceQuery(KaraokeRemoteUrl, "autonext", KaraokeAutoNextEnabled ? "1" : "0");

        var pwd = (KaraokeSessionPassword ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(pwd))
        {
            // Tự động chuyển mật khẩu vào URL remote của operator để người dùng PC không phải gõ lại
            KaraokeRemoteUrl = AppendOrReplaceQuery(KaraokeRemoteUrl, "pwd", pwd);
        }

        // Chỉ tạo một player master cho PROGRAM; Mixer PREVIEW không chạy WebView.
        var player = StripQueryParams(playerBase, "session", "token", "embed", "host", "master", "preview", "pwd", "pin");
        if (!string.IsNullOrEmpty(session))
        {
            player = AppendOrReplaceQuery(player, "session", session);
            player = AppendOrReplaceQuery(player, "embed", "1");
            player = AppendOrReplaceQuery(player, "host", "showcue");
        }
        KaraokePlayerUrl = AppendOrReplaceQuery(player, "master", "1");
        KaraokePlayerUrl = AppendOrReplaceQuery(KaraokePlayerUrl, "autonext", KaraokeAutoNextEnabled ? "1" : "0");
        if (!string.IsNullOrEmpty(pwd))
        {
            KaraokePlayerUrl = AppendOrReplaceQuery(KaraokePlayerUrl, "pwd", pwd);
        }

        var operatorKey = EnsureKaraokeOperatorKey();

        // Build clean Guest & Full share URLs using one shared builder
        if (useLocal && !string.IsNullOrEmpty(session))
        {
            if (commitToHub)
                _localServer.EnsureSessionRegistered(session, pwd);
            var preferTunnel = IsTunnelRunning && !string.IsNullOrWhiteSpace(KaraokeTunnelPublicUrl);
            var lanHost = preferTunnel
                ? KaraokeTunnelPublicUrl!
                : (string.IsNullOrWhiteSpace(_localServer.LanBaseUrl)
                    ? _localServer.LocalBaseUrl
                    : _localServer.LanBaseUrl);
            KaraokeShareUrl = BuildShareUrl(lanHost, session, pwd, embedPin: true, isFullPermission: false, operatorKey: null);
            KaraokeFullShareUrl = BuildShareUrl(lanHost, session, pwd, embedPin: true, isFullPermission: true, operatorKey: operatorKey);
            ConnectedRemoteCount = _localServer.GetRemoteClientCount(session);
        }
        else
        {
            var baseHost = StripRemotePath(remoteBase);
            KaraokeShareUrl = BuildShareUrl(baseHost, session, pwd, embedPin: true, isFullPermission: false, operatorKey: null);
            KaraokeFullShareUrl = BuildShareUrl(baseHost, session, pwd, embedPin: true, isFullPermission: true, operatorKey: operatorKey);
            ConnectedRemoteCount = 0;
        }
    }

    private static string StripRemotePath(string remoteUrl)
    {
        if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri))
            return uri.GetLeftPart(UriPartial.Authority);
        return remoteUrl;
    }

    internal static string BuildShareUrl(
        string baseUrl,
        string sessionId,
        string? pinCode,
        bool embedPin,
        bool isFullPermission,
        string? operatorKey)
    {
        var cleanBase = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (cleanBase.EndsWith("/remote", StringComparison.OrdinalIgnoreCase))
            cleanBase = cleanBase[..^7];

        var url = AppendOrReplaceQuery($"{cleanBase}/remote", "session", sessionId?.Trim() ?? string.Empty);
        url = StripQueryParams(url, "guest", "op", "operator", "adminKey", "opKey", "pwd", "pin");
        if (isFullPermission && !string.IsNullOrWhiteSpace(operatorKey))
        {
            url = AppendOrReplaceQuery(url, "op", "1");
            url = AppendOrReplaceQuery(url, "adminKey", operatorKey.Trim());
        }
        else
        {
            url = AppendOrReplaceQuery(url, "guest", "1");
        }

        if (embedPin && !string.IsNullOrWhiteSpace(pinCode))
            url = AppendOrReplaceQuery(url, "pwd", pinCode.Trim());

        return url;
    }

    /// <summary>
    /// Ensure session + rebuild URLs + save — without navigating WebViews.
    /// Used when opening output so we can order: player master → remote.
    /// </summary>
    public void PrepareKaraokeSessionSilent()
    {
        EnsureKaraokeSessionId();
        RebuildKaraokeUrls(commitToHub: true);
        Settings.Current.KaraokeSessionId = KaraokeSessionId?.Trim() ?? string.Empty;
        _ = Settings.SaveAsync();
        RefreshKaraokeStatusUi();
        StatusMessage = string.IsNullOrWhiteSpace(KaraokeSessionId)
            ? "Karaoke: chưa có session"
            : $"Karaoke session: {KaraokeSessionId} · chuẩn bị player…";
    }

    /// <summary>Cập nhật state khi bật/tắt màn OUTPUT karaoke (gọi từ MainWindow).</summary>
    public void SetKaraokeOutputOn(bool on)
    {
        IsKaraokeOutputOn = on;
        OnPropertyChanged(nameof(CanTurnOffExternalOutput));
        if (!on)
        {
            IsMixerKaraokeProgram = false;
            KaraokeMasterReady = false;
            KaraokeNowTitle = "—";
            KaraokePlaybackVisualState = "Idle";
        }
        RefreshKaraokeStatusUi();
        StatusMessage = on
            ? $"Karaoke ON · session {KaraokeSessionId}"
            : "Karaoke OFF";
        if (on)
            _videoPlayer.EnsureOutputArmed();
        else
            _videoPlayer.SetOutputEnabled(IsVideoOutputEnabled);
    }

    /// <summary>Marks header playback state as stopped/idle when stopping the current track.</summary>
    public void SetKaraokeStoppedState()
    {
        KaraokeNowTitle = "Idle";
        KaraokePlaybackVisualState = "Idle";
        RefreshKaraokeStatusUi();
    }

    /// <summary>Bridge từ player: ready / playing / idle / paused.</summary>
    public void ApplyKaraokeBridgeState(string? action, string? title)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        var a = action.Trim();

        if (a.Equals("ready", StringComparison.OrdinalIgnoreCase))
        {
            KaraokeMasterReady = true;
            if (string.IsNullOrWhiteSpace(KaraokeNowTitle) || KaraokeNowTitle == "—")
                KaraokeNowTitle = "Sẵn sàng";
            KaraokePlaybackVisualState = "Idle";
        }
        else if (a.Equals("playing", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("play", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("resumed", StringComparison.OrdinalIgnoreCase))
        {
            KaraokeMasterReady = true;
            if (!string.IsNullOrWhiteSpace(title))
                KaraokeNowTitle = title.Trim();
            else if (KaraokeNowTitle.StartsWith("⏸", StringComparison.Ordinal))
                KaraokeNowTitle = KaraokeNowTitle.TrimStart('⏸', ' ');
            KaraokePlaybackVisualState = "Playing";
        }
        else if (a.Equals("paused", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("pause", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(title))
                KaraokeNowTitle = title.Trim();
            else if (KaraokeNowTitle != "—" && !KaraokeNowTitle.StartsWith("⏸"))
                KaraokeNowTitle = $"⏸ {KaraokeNowTitle}";
            KaraokePlaybackVisualState = "Paused";
        }
        else if (a.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("ended", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("stopped", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
                 a.Equals("empty", StringComparison.OrdinalIgnoreCase))
        {
            KaraokeNowTitle = "Idle";
            KaraokePlaybackVisualState = "Idle";
        }

        RefreshKaraokeStatusUi();
    }

    public void RefreshProgramTally()
    {
        if (!IsKaraokeOutputOn && !_videoPlayer.IsOutputArmed)
        {
            ProgramTallyText = "● OFFLINE";
            ProgramTallyState = "OFF";
            ProgramOutputTargetState = "OFF";
            return;
        }

        var liveTag = ActiveProgramSource switch
        {
            ShowProgramSourceKind.LocalVideo => "VIDEO · ",
            ShowProgramSourceKind.Slide => "SLIDE · ",
            _ => "LIVE · "
        };
        var previewPrefix = ActiveProgramSource switch
        {
            ShowProgramSourceKind.LocalVideo => "VIDEO · ",
            ShowProgramSourceKind.Slide => "SLIDE · ",
            _ => string.Empty
        };

        if (_videoPlayer.IsPreviewOnlyOutput)
        {
            ProgramTallyText = $"● {previewPrefix}PREVIEW";
            ProgramTallyState = "PREVIEW";
            ProgramOutputTargetState = "PREVIEW";
            return;
        }

        if (_videoPlayer.IsWindowedOutput)
        {
            ProgramTallyText = $"● {liveTag}CỬA SỔ";
            ProgramTallyState = "LIVE";
            ProgramOutputTargetState = "WINDOWED";
            return;
        }

        var screenShort = SelectedVideoScreen?.ShortName;
        if (string.IsNullOrWhiteSpace(screenShort))
            screenShort = "M2";
        ProgramTallyText = $"● {liveTag}{screenShort} FULL";
        ProgramTallyState = "LIVE";
        ProgramOutputTargetState = "FULLSCREEN";
    }

    public void RefreshKaraokeStatusUi()
    {
        var session = string.IsNullOrWhiteSpace(KaraokeSessionId) ? "—" : KaraokeSessionId.Trim();
        var output = IsKaraokeOutputOn ? "PROGRAM LIVE" : "PROGRAM OFF";
        var master = !IsKaraokeOutputOn
            ? "chưa mở"
            : (KaraokeMasterReady ? "player sẵn sàng" : "đang tải…");
        var autoNext = KaraokeAutoNextEnabled ? "AUTO ON" : "AUTO OFF";
        var apiTag = Settings.Current.UseEmbeddedKaraokeServer && _localServer.IsRunning
            ? $"API:{_localServer.Port}"
            : "RemoteAPI";
        KaraokeStatusText = $"Phòng {session} · {output} ({master}) · {autoNext} · {apiTag}";
        KaraokeOnOffLabel = IsKaraokeOutputOn ? "KARAOKE OFF" : "KARAOKE ON";
        KaraokeOnOffIsDanger = IsKaraokeOutputOn;
        KaraokeAutoNextLabel = KaraokeAutoNextEnabled ? "AUTO: ON" : "AUTO: OFF";
        OnPropertyChanged(nameof(CanTurnOffExternalOutput));
        RefreshProgramTally();
        RefreshKaraokeSingleScreenTestLabel();
    }

    [RelayCommand]
    private void ToggleKaraokeAutoNext()
    {
        if (GuardIfLocked("change Karaoke auto-next")) return;
        KaraokeAutoNextEnabled = !KaraokeAutoNextEnabled;
        KaraokeAutoNextLabel = KaraokeAutoNextEnabled ? "AUTO: ON" : "AUTO: OFF";
        Settings.Current.KaraokeAutoNextEnabled = KaraokeAutoNextEnabled;
        _ = Settings.SaveAsync();
        RebuildKaraokeUrls();
        RefreshKaraokeStatusUi();
        KaraokeAutoNextChanged?.Invoke(this, EventArgs.Empty);
        StatusMessage = KaraokeAutoNextEnabled
            ? "WebView: tự động chuyển bài ON"
            : "WebView: tự động chuyển bài OFF";
    }

    /// <summary>Đảm bảo session và mật khẩu hợp lệ (ShowCue + KTV chung mã).</summary>
    public string EnsureKaraokeSessionId()
    {
        var session = (KaraokeSessionId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(session) || session.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            if (session.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                var sid = ExtractSessionFromUrl(session);
                if (!string.IsNullOrEmpty(sid))
                {
                    KaraokeSessionId = sid;
                    return sid;
                }
            }

            if (Settings.Current.KaraokeUseDefaultSession)
            {
                IsUsingDefaultSession = true;
                KaraokeSessionId = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultSessionId) ? "MIXH88" : Settings.Current.KaraokeDefaultSessionId;
                KaraokeSessionPassword = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultPassword) ? "1234" : Settings.Current.KaraokeDefaultPassword;
                return KaraokeSessionId;
            }

            KaraokeSessionId = GenerateKaraokeSessionId();
            KaraokeSessionPassword = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultPassword) ? "1234" : Settings.Current.KaraokeDefaultPassword;
            return KaraokeSessionId;
        }
        return session;
    }

    private static string GenerateKaraokeSessionId()
    {
        const string chars = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        Span<char> span = stackalloc char[6];
        for (var i = 0; i < span.Length; i++)
            span[i] = chars[Random.Shared.Next(chars.Length)];
        return new string(span);
    }

    private static string StripQueryParams(string url, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(url) || keys.Length == 0) return url;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return url;
            var parts = (uri.Query.TrimStart('?'))
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(p =>
                {
                    var name = p.Split('=', 2)[0];
                    return !keys.Any(k => name.Equals(k, StringComparison.OrdinalIgnoreCase));
                })
                .ToList();
            var ub = new UriBuilder(uri) { Query = parts.Count == 0 ? "" : string.Join("&", parts) };
            // UriBuilder may leave trailing '?' — normalize
            var s = ub.Uri.ToString();
            return s.EndsWith('?') ? s.TrimEnd('?') : s;
        }
        catch
        {
            return url;
        }
    }

    private static string AppendOrReplaceQuery(string url, string key, string value)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                var sep = url.Contains('?') ? '&' : '?';
                return $"{url}{sep}{key}={Uri.EscapeDataString(value ?? "")}";
            }
            var parts = (uri.Query.TrimStart('?'))
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith($"{key}=", StringComparison.OrdinalIgnoreCase))
                .ToList();
            parts.Add($"{key}={Uri.EscapeDataString(value ?? "")}");
            var ub = new UriBuilder(uri) { Query = string.Join("&", parts) };
            return ub.Uri.ToString();
        }
        catch
        {
            var sep = url.Contains('?') ? '&' : '?';
            return $"{url}{sep}{key}={Uri.EscapeDataString(value ?? "")}";
        }
    }

    private static string? ExtractSessionFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            var q = uri.Query.TrimStart('?');
            foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && kv[0].Equals("session", StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(kv[1]);
            }
        }
        catch { /* ignore */ }
        return null;
    }

    [RelayCommand]
    private void ApplyKaraokeSession()
    {
        if (GuardIfLocked("change Karaoke session")) return;
        if (RejectKaraokeSourceChangeWhileFrozen()) return;

        EnsureKaraokeSessionId();
        RebuildKaraokeUrls(commitToHub: true);
        Settings.Current.KaraokeSessionId = KaraokeSessionId?.Trim() ?? string.Empty;
        Settings.Current.KaraokeSessionPassword = KaraokeSessionPassword?.Trim() ?? string.Empty;
        _ = Settings.SaveAsync();
        KaraokeUrlsChanged?.Invoke(this, EventArgs.Empty);
        RefreshKaraokeStatusUi();
        StatusMessage = string.IsNullOrWhiteSpace(KaraokeSessionId)
            ? "Karaoke: chưa có session — bấm KARAOKE ON"
            : $"Karaoke session: {KaraokeSessionId} · đã đồng bộ URL (operator)";
    }

    /// <summary>Chuyển sang session mặc định đã cấu hình sẵn kèm mật khẩu bảo vệ.</summary>
    [RelayCommand]
    private void UseDefaultKaraokeSession()
    {
        if (GuardIfLocked("change Karaoke session")) return;
        if (RejectKaraokeSourceChangeWhileFrozen()) return;

        IsUsingDefaultSession = true;
        Settings.Current.KaraokeUseDefaultSession = true;
        KaraokeSessionId = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultSessionId) ? "MIXH88" : Settings.Current.KaraokeDefaultSessionId;
        KaraokeSessionPassword = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultPassword) ? "1234" : Settings.Current.KaraokeDefaultPassword;
        KaraokeMasterReady = false;
        KaraokeNowTitle = "—";
        KaraokePlaybackVisualState = "Idle";
        RebuildKaraokeUrls(commitToHub: true);
        Settings.Current.KaraokeSessionId = KaraokeSessionId;
        Settings.Current.KaraokeSessionPassword = KaraokeSessionPassword;
        _ = Settings.SaveAsync();
        KaraokeUrlsChanged?.Invoke(this, EventArgs.Empty);
        RefreshKaraokeStatusUi();
        StatusMessage = $"Session mặc định: {KaraokeSessionId} · PIN: {KaraokeSessionPassword}";
    }

    /// <summary>Tạo session ngẫu nhiên mới (operator). Không share link.</summary>
    [RelayCommand]
    private void NewKaraokeSession()
    {
        if (GuardIfLocked("create Karaoke session")) return;
        if (RejectKaraokeSourceChangeWhileFrozen()) return;

        IsUsingDefaultSession = false;
        Settings.Current.KaraokeUseDefaultSession = false;
        KaraokeSessionId = GenerateKaraokeSessionId();
        KaraokeSessionPassword = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultPassword) ? "1234" : Settings.Current.KaraokeDefaultPassword;
        KaraokeMasterReady = false;
        KaraokeNowTitle = "—";
        KaraokePlaybackVisualState = "Idle";
        RebuildKaraokeUrls(commitToHub: true);
        Settings.Current.KaraokeSessionId = KaraokeSessionId;
        Settings.Current.KaraokeSessionPassword = KaraokeSessionPassword;
        _ = Settings.SaveAsync();
        KaraokeUrlsChanged?.Invoke(this, EventArgs.Empty);
        RefreshKaraokeStatusUi();
        StatusMessage = $"Session ngẫu nhiên mới: {KaraokeSessionId} · PIN: {KaraokeSessionPassword}";
    }

    private bool RejectKaraokeSourceChangeWhileFrozen()
    {
        if (!_videoPlayer.IsFrozen) return false;
        StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi đổi Karaoke session";
        return true;
    }

    /// <summary>1 nút: bật/tắt full karaoke desk (session + màn + remote).</summary>
    [RelayCommand]
    private void ToggleKaraokeOnOff()
    {
        KaraokeToggleOutputRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CopyKaraokeRemoteUrl()
    {
        // Operator only — không khuyến khích share khách
        try
        {
            System.Windows.Clipboard.SetText(KaraokeRemoteUrl);
            StatusMessage = "⚠ Đã copy link operator — KHÔNG gửi khách";
        }
        catch { StatusMessage = "Không copy được clipboard"; }
    }

    /// <summary>
    /// Karaoke-only startup. Legacy media playlists remain loadable for data compatibility.
    /// </summary>
    private void EnsureDefaultPlaylists()
    {
        var karaoke = EnsureKaraokeTab(select: false);
        SelectedPlaylist = karaoke;
        ActiveWorkspace = WorkspaceMode.Show;
    }

    /// <summary>Create Karaoke Web playlist tab if missing.</summary>
    private PlaylistViewModel EnsureKaraokeTab(bool select)
    {
        var existing = Playlists.FirstOrDefault(p => p.Type == PlaylistType.Karaoke);
        if (existing is null)
        {
            existing = new PlaylistViewModel(new PlaylistModel
            {
                Name = "🌐 Karaoke Web",
                Type = PlaylistType.Karaoke
            });
            Playlists.Add(existing);
        }

        if (select)
            SelectedPlaylist = existing;

        return existing;
    }

    public void StopLocalVideosForKaraoke()
    {
        foreach (var cue in Playlists.SelectMany(p => p.Cues))
        {
            if (!cue.IsVideo || MetadataService.IsImageFormat(cue.Model.FilePath)) continue;
            if (cue.IsPlaying || cue.IsPaused)
                _ = cue.StopCommand.ExecuteAsync(null);
        }
    }
}
