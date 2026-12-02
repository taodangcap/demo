using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Helpers;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;

namespace ShowCuePlayer.ViewModels;

public sealed record SettingChoice<T>(string Label, T Value);

public sealed record HealthCheckIndicator(
    string Key,
    string Label,
    string StatusText,
    bool IsHealthy)
{
    private static readonly System.Windows.Media.SolidColorBrush HealthyDotBrush = CreateFrozenBrush(0x22, 0xC5, 0x5E);
    private static readonly System.Windows.Media.SolidColorBrush HealthyBgBrush = CreateFrozenBrush(0x11, 0x2B, 0x1D);
    private static readonly System.Windows.Media.SolidColorBrush HealthyBorderBrush = CreateFrozenBrush(0x1E, 0x56, 0x35);
    private static readonly System.Windows.Media.SolidColorBrush UnhealthyDotBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
    private static readonly System.Windows.Media.SolidColorBrush UnhealthyBgBrush = CreateFrozenBrush(0x2D, 0x14, 0x18);
    private static readonly System.Windows.Media.SolidColorBrush UnhealthyBorderBrush = CreateFrozenBrush(0x5E, 0x23, 0x28);

    public System.Windows.Media.Brush DotBrush => IsHealthy ? HealthyDotBrush : UnhealthyDotBrush;
    public System.Windows.Media.Brush BadgeBackground => IsHealthy ? HealthyBgBrush : UnhealthyBgBrush;
    public System.Windows.Media.Brush BadgeBorderBrush => IsHealthy ? HealthyBorderBrush : UnhealthyBorderBrush;

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed partial class WebViewExtensionItem : ObservableObject
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    [ObservableProperty] private bool _isEnabled = true;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IAudioEngine _audio;
    private readonly ILocalKaraokeServer? _localServer;
    private bool _loadingFromSettings;
    private bool _masterVolumeModified;

    [ObservableProperty] private int _selectedTabIndex;

    // Audio & MC
    [ObservableProperty] private double _masterVolume;

    partial void OnMasterVolumeChanged(double value)
    {
        if (!_loadingFromSettings)
            _masterVolumeModified = true;
    }
    [ObservableProperty] private double _crossfadeSeconds;
    [ObservableProperty] private AudioDeviceInfo? _selectedDevice;
    [ObservableProperty] private bool _useSafeStartupVolume;
    [ObservableProperty] private int _safeStartupVolumePercent = 75;
    [ObservableProperty] private int _mcTalkoverVolumePercent = 18;
    [ObservableProperty] private int _mcTalkoverFadeMs = 500;

    // Stage & Display
    [ObservableProperty] private string _tvIdleTitle = "Chưa có bài hát nào cả";
    [ObservableProperty] private string _tvIdleSubtitle = "Đang chờ chọn bài hát để phát";
    [ObservableProperty] private string _tvIdleLogoPath = string.Empty;
    [ObservableProperty] private bool _showStandbyQr = true;
    [ObservableProperty] private bool _autoFullscreenSecondaryOnStartup;
    [ObservableProperty] private bool _autoOpenSecondaryOnPlay = true;
    [ObservableProperty] private bool _useCapturePreviewFallback;
    [ObservableProperty] private bool _showUpNextBannerOnTv = true;
    [ObservableProperty] private string _emergencySafeSceneImagePath = string.Empty;
    [ObservableProperty] private string _eventBackdropStretchMode = "Uniform";
    [ObservableProperty] private string _eventMarqueeSpeed = "normal";
    [ObservableProperty] private string _eventMarqueeSize = "medium";

    // Network & Karaoke
    [ObservableProperty] private bool _useEmbeddedKaraokeServer;
    [ObservableProperty] private int _embeddedKaraokePort = 19191;
    [ObservableProperty] private bool _allowLanRemoteAccess;
    [ObservableProperty] private bool _autoStartKaraokeTunnel;
    [ObservableProperty] private bool _guestModeRestrictControls = true;
    [ObservableProperty] private int _guestMaxQueuedSongs = 3;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthCheckSummary))]
    private string _queueMode = "fifo";
    [ObservableProperty] private string _karaokeSessionId = "MIXH88";
    [ObservableProperty] private string _karaokeSessionPassword = "1234";
    [ObservableProperty] private bool _autoOpenKaraokeOnStartup;

    // Hotkeys & System
    [ObservableProperty] private bool _stopAllOnEscape;
    [ObservableProperty] private bool _keepAwakeDuringShow = true;
    [ObservableProperty] private bool _autoSaveEnabled;
    [ObservableProperty] private bool _preloadNextCue;
    [ObservableProperty] private string _accentColorHex = "#6C63FF";
    [ObservableProperty] private string _defaultImportFolder = string.Empty;
    [ObservableProperty] private HotkeyBindingItem? _capturingItem;
    [ObservableProperty] private string _systemActionStatus = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsExtensionIdle))]
    private bool _isExtensionBusy;
    public bool IsExtensionIdle => !IsExtensionBusy;
    [ObservableProperty] private string _extensionStatus = string.Empty;
    [ObservableProperty] private bool _hasInstalledExtensions;

    public ObservableCollection<WebViewExtensionItem> InstalledExtensions { get; } = new();
    public ObservableCollection<HealthCheckIndicator> HealthCheckIndicators { get; } = new();

    public string EmbeddedServerStatusText => _localServer?.IsRunning == true
        ? (_localServer.AllowLanAccess
            ? $"Đang chạy LAN · {_localServer.LanBaseUrl ?? _localServer.LocalBaseUrl}"
            : $"Chỉ máy chủ · {_localServer.LocalBaseUrl}")
        : "Chưa khởi chạy";

    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = new();
    public ObservableCollection<HotkeyBindingItem> HotkeyBindings { get; } = new();

    public IReadOnlyList<SettingChoice<string>> BackdropStretchOptions { get; } = new[]
    {
        new SettingChoice<string>("Vừa khung (Fit — không cắt ảnh)", "Uniform"),
        new SettingChoice<string>("Tràn viền (Fill — không dải đen)", "UniformToFill")
    };

    public IReadOnlyList<SettingChoice<string>> MarqueeSpeedOptions { get; } = new[]
    {
        new SettingChoice<string>("Chậm (dễ đọc từ xa)", "slow"),
        new SettingChoice<string>("Vừa (mặc định)", "normal"),
        new SettingChoice<string>("Nhanh (sôi động)", "fast")
    };

    public IReadOnlyList<SettingChoice<string>> MarqueeSizeOptions { get; } = new[]
    {
        new SettingChoice<string>("Nhỏ (22px)", "small"),
        new SettingChoice<string>("Vừa (28px)", "medium"),
        new SettingChoice<string>("Lớn (36px)", "large")
    };

    public IReadOnlyList<SettingChoice<int>> McFadeSpeedOptions { get; } = new[]
    {
        new SettingChoice<int>("Nhanh (0.3 giây)", 300),
        new SettingChoice<int>("Mượt (0.5 giây · mặc định)", 500),
        new SettingChoice<int>("Êm dịu (1.0 giây)", 1000)
    };

    public IReadOnlyList<SettingChoice<string>> QueueModeOptions { get; } = new[]
    {
        new SettingChoice<string>("FIFO (Ai chọn trước hát trước · mặc định)", "fifo"),
        new SettingChoice<string>("Xoay vòng công bằng theo Ca sĩ / Bàn (Round-Robin)", "round_robin")
    };

    public IReadOnlyList<SettingChoice<int>> GuestMaxQueuedOptions { get; } = new[]
    {
        new SettingChoice<int>("Tối đa 2 bài / điện thoại", 2),
        new SettingChoice<int>("Tối đa 3 bài / điện thoại (mặc định)", 3),
        new SettingChoice<int>("Tối đa 5 bài / điện thoại", 5),
        new SettingChoice<int>("Tối đa 10 bài / điện thoại", 10),
        new SettingChoice<int>("Không giới hạn số bài", 0)
    };

    public double[] CrossfadeOptions { get; } = new double[] { 0, 0.5, 1, 2, 3, 5, 10 };

    public SettingsViewModel(
        ISettingsService settings,
        IAudioEngine audio,
        ILocalKaraokeServer? localServer = null)
    {
        _settings = settings;
        _audio = audio;
        _localServer = localServer;
        LoadFromSettings();
        LoadDevices();
        LoadHotkeys();
        RefreshHealthCheck();
    }

    [RelayCommand]
    private void SelectTab(string indexText)
    {
        if (int.TryParse(indexText, out var idx))
            SelectedTabIndex = Math.Clamp(idx, 0, 4);
    }

    private void LoadFromSettings()
    {
        _loadingFromSettings = true;
        try
        {
            var s = _settings.Current;
            s.Validate();
            s.EnsureHotkeys();

            MasterVolume = WindowsAudioOutputService.TryGetEndpointVolume(
                s.KaraokeAudioEndpointId, out var liveSysVol, out _)
                ? liveSysVol
                : s.MasterVolume;
            _masterVolumeModified = false;
            CrossfadeSeconds = s.CrossfadeSeconds;
            UseSafeStartupVolume = s.UseSafeStartupVolume;
            SafeStartupVolumePercent = Math.Clamp(s.SafeStartupVolumePercent, 10, 100);
            McTalkoverVolumePercent = Math.Clamp(s.McTalkoverVolumePercent, 5, 50);
            McTalkoverFadeMs = s.McTalkoverFadeMs switch
            {
                <= 350 => 300,
                >= 800 => 1000,
                _ => 500
            };

            TvIdleTitle = string.IsNullOrWhiteSpace(s.TvIdleTitle) ? "Chưa có bài hát nào cả" : s.TvIdleTitle;
            TvIdleSubtitle = s.TvIdleSubtitle ?? string.Empty;
            TvIdleLogoPath = s.TvIdleLogoPath ?? string.Empty;
            ShowStandbyQr = s.ShowStandbyQr;
            AutoFullscreenSecondaryOnStartup = s.AutoFullscreenSecondaryOnStartup;
            AutoOpenSecondaryOnPlay = s.AutoOpenSecondaryOnPlay;
            UseCapturePreviewFallback = s.UseCapturePreviewFallback;
            ShowUpNextBannerOnTv = s.ShowUpNextBannerOnTv;
            EmergencySafeSceneImagePath = s.EmergencySafeSceneImagePath ?? string.Empty;
            EventBackdropStretchMode = s.EventBackdropStretchMode;
            EventMarqueeSpeed = s.EventMarqueeSpeed;
            EventMarqueeSize = s.EventMarqueeSize;

            UseEmbeddedKaraokeServer = s.UseEmbeddedKaraokeServer;
            EmbeddedKaraokePort = s.EmbeddedKaraokePort;
            AllowLanRemoteAccess = s.AllowLanRemoteAccess;
            AutoStartKaraokeTunnel = s.AutoStartKaraokeTunnel;
            GuestModeRestrictControls = s.GuestModeRestrictControls;
            GuestMaxQueuedSongs = s.GuestMaxQueuedSongs is 0 or 2 or 3 or 5 or 10 ? s.GuestMaxQueuedSongs : 3;
            QueueMode = KaraokeSessionHub.NormalizeQueueMode(s.QueueMode);
            KaraokeSessionId = string.IsNullOrWhiteSpace(s.KaraokeSessionId)
                ? (string.IsNullOrWhiteSpace(s.KaraokeDefaultSessionId) ? "MIXH88" : s.KaraokeDefaultSessionId)
                : s.KaraokeSessionId;
            KaraokeSessionPassword = s.KaraokeSessionPassword ?? string.Empty;
            AutoOpenKaraokeOnStartup = s.AutoOpenKaraokeOnStartup;

            StopAllOnEscape = s.StopAllOnEscape;
            KeepAwakeDuringShow = s.KeepAwakeDuringShow;
            AutoSaveEnabled = s.AutoSaveEnabled;
            PreloadNextCue = s.PreloadNextCue;
            AccentColorHex = s.AccentColorHex;
            DefaultImportFolder = s.DefaultImportFolder;
        }
        finally
        {
            _loadingFromSettings = false;
        }
    }

    private void LoadDevices()
    {
        OutputDevices.Clear();
        foreach (var d in _audio.GetOutputDevices())
            OutputDevices.Add(d);
        var savedIndex = _settings.Current.AudioDeviceIndex;
        var savedName = _settings.Current.AudioDeviceName;
        SelectedDevice = OutputDevices.FirstOrDefault(d => d.Index == savedIndex)
                         ?? (!string.IsNullOrWhiteSpace(savedName)
                             ? OutputDevices.FirstOrDefault(d => string.Equals(d.Name, savedName, StringComparison.OrdinalIgnoreCase))
                             : null)
                         ?? OutputDevices.FirstOrDefault(d => d.IsDefault)
                         ?? OutputDevices.FirstOrDefault();
    }

    private void LoadHotkeys()
    {
        var s = _settings.Current;
        s.EnsureHotkeys();
        HotkeyBindings.Clear();
        CapturingItem = null;

        foreach (var (id, category, name) in HotkeyActions.Catalog)
        {
            s.Hotkeys.TryGetValue(id, out var text);
            var item = new HotkeyBindingItem(id, category, name, text ?? string.Empty);
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(HotkeyBindingItem.IsCapturing) && item.IsCapturing)
                {
                    foreach (var other in HotkeyBindings)
                        if (!ReferenceEquals(other, item))
                            other.CancelCapture();
                    CapturingItem = item;
                }
                else if (e.PropertyName == nameof(HotkeyBindingItem.IsCapturing) && !item.IsCapturing
                         && ReferenceEquals(CapturingItem, item))
                {
                    CapturingItem = null;
                }
            };
            HotkeyBindings.Add(item);
        }
    }

    /// <summary>Called from Settings window PreviewKeyDown while capturing.</summary>
    public bool TryCaptureKey(Key key, ModifierKeys modifiers)
    {
        if (CapturingItem is null) return false;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.System)
            return true;

        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            CapturingItem.CancelCapture();
            CapturingItem = null;
            return true;
        }

        var text = HotkeyUtil.Format(key, modifiers);
        if (string.IsNullOrEmpty(text)) return true;

        var conflict = HotkeyBindings.FirstOrDefault(h =>
            !ReferenceEquals(h, CapturingItem)
            && !string.IsNullOrEmpty(h.HotkeyText)
            && string.Equals(h.HotkeyText, text, StringComparison.OrdinalIgnoreCase));

        if (conflict is not null)
        {
            System.Windows.MessageBox.Show(
                $"Phím '{text}' đã gán cho:\n{conflict.DisplayName}",
                "Trùng hotkey",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
            return true;
        }

        CapturingItem.ApplyCapture(text);
        CapturingItem = null;
        return true;
    }

    [RelayCommand]
    private void ResetTvIdleText()
    {
        TvIdleTitle = "Chưa có bài hát nào cả";
        TvIdleSubtitle = "Đang chờ chọn bài hát để phát";
    }

    [RelayCommand]
    private void BrowseTvIdleLogo()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn Logo sự kiện cho màn hình chờ TV",
            Filter = "File ảnh|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|Tất cả file|*.*",
            FileName = TvIdleLogoPath
        };
        if (dlg.ShowDialog() == true)
            TvIdleLogoPath = dlg.FileName;
    }

    [RelayCommand]
    private void ClearTvIdleLogo()
        => TvIdleLogoPath = string.Empty;

    [RelayCommand]
    private void ResetHotkeys()
    {
        var defaults = HotkeyActions.CreateDefaults();
        foreach (var item in HotkeyBindings)
        {
            defaults.TryGetValue(item.ActionId, out var text);
            item.HotkeyText = text ?? string.Empty;
            item.CancelCapture();
        }
        CapturingItem = null;
    }

    public void RefreshHealthCheck()
    {
        var serverRunning = _localServer?.IsRunning == true;
        var port = serverRunning ? _localServer!.Port : (EmbeddedKaraokePort > 0 ? EmbeddedKaraokePort : 19191);
        var token = string.IsNullOrWhiteSpace(KaraokeSessionId)
            ? _settings.Current.KaraokeSessionId
            : KaraokeSessionId;
        var playerConnected = serverRunning && _localServer!.HasAuthenticatedPlayer(token);
        var remoteCount = serverRunning ? _localServer!.GetRemoteClientCount(token) : 0;
        var uboEnabled = InstalledExtensions.Any(x =>
            x.IsEnabled &&
            (x.Name.Contains("uBlock", StringComparison.OrdinalIgnoreCase) ||
             x.Name.Contains("uBO", StringComparison.OrdinalIgnoreCase)));

        int screenCount = 0;
        try { screenCount = System.Windows.Forms.Screen.AllScreens.Length; } catch { /* headless */ }

        bool outputReady = false;
        string displayTag = screenCount > 1 ? "M1/M2" : (screenCount == 1 ? "M1" : "M1/M2");
        string outputStatus = "Chưa mở màn hình Output";
        try
        {
            var mainWin = System.Windows.Application.Current?.MainWindow as ShowCuePlayer.MainWindow;
            var mainVm = mainWin?.ViewModel;
            if (mainVm is not null)
            {
                outputReady = mainVm.IsKaraokeOutputOn && mainVm.VideoPlayer.OutputWindow is { IsLoaded: true };
                if (mainVm.VideoPlayer.IsPreviewOnlyOutput)
                {
                    displayTag = screenCount > 1 ? "M1/M2 · Preview" : "M1 · Preview";
                    outputStatus = outputReady ? "Đang chạy ở chế độ Preview nội bộ" : "Preview chưa sẵn sàng";
                }
                else if (mainVm.VideoPlayer.TargetScreen is { } targetScreen)
                {
                    var matched = mainVm.VideoScreens.FirstOrDefault(s =>
                        string.Equals(s.DeviceName, targetScreen.DeviceName, StringComparison.OrdinalIgnoreCase));
                    displayTag = matched?.ShortName ?? (screenCount > 1 ? "M2" : "M1");
                    outputStatus = outputReady
                        ? $"Đang xuất hình ra {displayTag} ({targetScreen.Bounds.Width}×{targetScreen.Bounds.Height})"
                        : $"Màn {displayTag} chưa mở";
                }
                else if (outputReady)
                {
                    displayTag = screenCount > 1 ? "M2" : "M1";
                    outputStatus = $"Output đang hoạt động ({displayTag})";
                }
            }
        }
        catch { /* headless / test environment */ }

        HealthCheckIndicators.Clear();
        HealthCheckIndicators.Add(new HealthCheckIndicator(
            "local_server",
            $"Local :{port}",
            serverRunning
                ? (_localServer!.AllowLanAccess ? $"Đang chạy LAN tại cổng {port}" : $"Đang chạy cục bộ tại 127.0.0.1:{port}")
                : "Embedded Karaoke server chưa khởi chạy",
            serverRunning));
        HealthCheckIndicators.Add(new HealthCheckIndicator(
            "ws_player",
            "WebSocket Player",
            playerConnected ? "Player trên TV đã kết nối & xác thực WebSocket" : "Chưa có Player kết nối WebSocket",
            playerConnected));
        HealthCheckIndicators.Add(new HealthCheckIndicator(
            "remote_clients",
            $"Khách kết nối ({remoteCount})",
            remoteCount > 0 ? $"Đang có {remoteCount} điện thoại / bảng chọn bài kết nối" : "Chưa có thiết bị khách kết nối",
            remoteCount > 0));
        HealthCheckIndicators.Add(new HealthCheckIndicator(
            "ubo_lite",
            "uBlock Origin Lite",
            uboEnabled ? "uBlock Origin Lite MV3 đang bật trong WebView2" : "uBlock Origin Lite chưa bật hoặc chưa cài",
            uboEnabled));
        HealthCheckIndicators.Add(new HealthCheckIndicator(
            "output_display",
            $"Output Display ({displayTag})",
            outputStatus,
            outputReady));

        OnPropertyChanged(nameof(HealthCheckSummary));
    }

    public string HealthCheckSummary
    {
        get
        {
            var srv = _localServer?.IsRunning == true
                ? $"Server OK (:{_localServer.Port})"
                : "Server: chưa chạy";
            var extCount = InstalledExtensions.Count(x => x.IsEnabled);
            var ext = extCount > 0 ? $"Chặn QC: BẬT ({extCount})" : "Chặn QC: Chưa cài";
            var qMode = string.Equals(QueueMode, "round_robin", StringComparison.OrdinalIgnoreCase)
                ? "Xoay vòng"
                : "FIFO";
            return $"{srv}  ·  {ext}  ·  Hàng chờ: {qMode}";
        }
    }

    [RelayCommand]
    private async Task RecoverKaraokePlayerAsync()
    {
        if (System.Windows.Application.Current?.MainWindow is MainWindow mw)
        {
            var ok = await mw.RecoverKaraokePlayerKeepQueueAsync();
            SystemActionStatus = ok
                ? "✓ Đã khôi phục Karaoke Player thành công (giữ nguyên hàng chờ)."
                : "⚠ Không thể khôi phục Player — hãy thử lại.";
            RefreshHealthCheck();
        }
    }

    [RelayCommand]
    private async Task OpenFirewallRuleAsync()
    {
        var port = Math.Clamp(EmbeddedKaraokePort, 1024, 65535);
        try
        {
            var args = $"advfirewall firewall delete rule name=\"7zyx Media Karaoke LAN\" & " +
                       $"netsh advfirewall firewall add rule name=\"7zyx Media Karaoke LAN\" dir=in action=allow protocol=TCP localport={port} profile=any";
            var psi = new ProcessStartInfo("cmd.exe", $"/c netsh {args}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                SystemActionStatus = "⚠ Không thể khởi chạy lệnh cấu hình Windows Firewall.";
                return;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                System.Windows.MessageBox.Show(
                    "Lệnh cấu hình Firewall quá thời gian chờ. Hãy kiểm tra lại hộp thoại UAC rồi thử lại.",
                    "Windows Firewall",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                return;
            }

            if (proc.ExitCode == 0)
            {
                System.Windows.MessageBox.Show(
                    $"Đã mở cổng TCP {port} trên Windows Firewall thành công!",
                    "Windows Firewall",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
            }
            else
            {
                System.Windows.MessageBox.Show(
                    $"Không xác nhận được cấu hình Firewall (mã thoát {proc.ExitCode}). Hãy đảm bảo bấm Yes khi Windows hỏi quyền quản trị.",
                    "Windows Firewall",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }
        }
        catch (System.ComponentModel.Win32Exception) { /* UAC cancelled */ }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Lỗi mở Firewall: {ex.Message}",
                "Windows Firewall", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task ExportSettingsAsync()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Xuất file sao lưu cài đặt & Soundboard",
            Filter = "7zyx Settings Backup (*.json)|*.json",
            FileName = $"7zyx-backup-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            await SaveCoreAsync(persistToDb: true, applyVolumeToOs: false);
            await _settings.ExportToFileAsync(dlg.FileName);
            SystemActionStatus = $"✓ Đã sao lưu cấu hình vào {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            SystemActionStatus = $"⚠ Lỗi xuất file: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportSettingsAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Nhập cấu hình từ file sao lưu (.json)",
            Filter = "7zyx Settings Backup (*.json)|*.json|All Files|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var confirm = System.Windows.MessageBox.Show(
            "Nhập file sao lưu sẽ ghi đè cấu hình hiện tại (gồm Soundboard, mẫu chữ chạy, phím tắt, cài đặt sự kiện). Tiếp tục?",
            "Khôi phục cấu hình",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);
        if (confirm != System.Windows.MessageBoxResult.Yes) return;

        try
        {
            if (await _settings.ImportFromFileAsync(dlg.FileName))
            {
                LoadFromSettings();
                LoadDevices();
                LoadHotkeys();
                // Apply imported BASS device & buffer immediately without blasting OS volume
                _audio.ConfigureBuffer(_settings.Current.AudioBufferMs);
                if (SelectedDevice is not null && _audio.CurrentDeviceIndex != SelectedDevice.Index)
                    _audio.SwitchDevice(SelectedDevice.Index);
                OnPropertyChanged(nameof(EmbeddedServerStatusText));
                _ = Task.Delay(700).ContinueWith(_ =>
                    System.Windows.Application.Current?.Dispatcher?.BeginInvoke(() =>
                        OnPropertyChanged(nameof(EmbeddedServerStatusText))));
                SystemActionStatus = $"✓ Đã khôi phục cài đặt từ {Path.GetFileName(dlg.FileName)}";
            }
            else
            {
                SystemActionStatus = "⚠ File sao lưu không hợp lệ.";
            }
        }
        catch (Exception ex)
        {
            SystemActionStatus = $"⚠ Lỗi nhập file: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ClearWebViewCacheAsync()
    {
        SystemActionStatus = "Đang dọn bộ nhớ đệm WebView2…";
        try
        {
            var mainWin = System.Windows.Application.Current?.MainWindow as ShowCuePlayer.MainWindow;
            var activeCore = mainWin?.ViewModel?.VideoPlayer.OutputWindow?.PlayerWebView?.CoreWebView2
                ?? mainWin?.OperatorControlWebViewCore;
            SystemActionStatus = "✓ " + await WebView2Performance.ClearCacheAsync(activeCore);
        }
        catch (Exception ex)
        {
            SystemActionStatus = $"⚠ Lỗi dọn cache: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenLogsFolder()
    {
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ShowCuePlayer",
                "Logs");
            Directory.CreateDirectory(logDir);
            Process.Start(new ProcessStartInfo("explorer.exe", logDir) { UseShellExecute = true });
            SystemActionStatus = "✓ Đã mở thư mục Logs.";
        }
        catch (Exception ex)
        {
            SystemActionStatus = $"⚠ Không mở được thư mục Logs: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
        => await SaveCoreAsync(persistToDb: true, applyVolumeToOs: true);

    private async Task SaveCoreAsync(bool persistToDb, bool applyVolumeToOs)
    {
        var s = _settings.Current;
        if (_masterVolumeModified)
        {
            s.MasterVolume = Math.Clamp(MasterVolume, 0, 1);
            if (applyVolumeToOs)
                WindowsAudioOutputService.TrySetEndpointVolume(
                    s.KaraokeAudioEndpointId, s.MasterVolume, unmuteIfPositive: false);
            _masterVolumeModified = false;
        }
        s.CrossfadeSeconds = CrossfadeSeconds;
        s.UseSafeStartupVolume = UseSafeStartupVolume;
        s.SafeStartupVolumePercent = Math.Clamp(SafeStartupVolumePercent, 10, 100);
        SafeStartupVolumePercent = s.SafeStartupVolumePercent;
        s.McTalkoverVolumePercent = Math.Clamp(McTalkoverVolumePercent, 5, 50);
        McTalkoverVolumePercent = s.McTalkoverVolumePercent;
        s.McTalkoverFadeMs = Math.Clamp(McTalkoverFadeMs, 150, 2000);

        s.TvIdleTitle = string.IsNullOrWhiteSpace(TvIdleTitle) ? "Chưa có bài hát nào cả" : TvIdleTitle.Trim();
        TvIdleTitle = s.TvIdleTitle;
        s.TvIdleSubtitle = TvIdleSubtitle?.Trim() ?? string.Empty;
        s.TvIdleLogoPath = TvIdleLogoPath?.Trim() ?? string.Empty;
        s.ShowStandbyQr = ShowStandbyQr;
        s.AutoFullscreenSecondaryOnStartup = AutoFullscreenSecondaryOnStartup;
        s.AutoOpenSecondaryOnPlay = AutoOpenSecondaryOnPlay;
        s.UseCapturePreviewFallback = UseCapturePreviewFallback;
        s.YouTubePlaybackMode = "Embed";
        s.ShowUpNextBannerOnTv = ShowUpNextBannerOnTv;
        s.EmergencySafeSceneImagePath = EmergencySafeSceneImagePath?.Trim() ?? string.Empty;
        s.EventBackdropStretchMode = EventBackdropStretchMode;
        s.EventMarqueeSpeed = EventMarqueeSpeed;
        s.EventMarqueeSize = EventMarqueeSize;

        s.UseEmbeddedKaraokeServer = UseEmbeddedKaraokeServer;
        s.EmbeddedKaraokePort = Math.Clamp(EmbeddedKaraokePort, 1024, 65535);
        EmbeddedKaraokePort = s.EmbeddedKaraokePort;
        s.AllowLanRemoteAccess = AllowLanRemoteAccess;
        s.AutoStartKaraokeTunnel = AutoStartKaraokeTunnel;
        s.GuestModeRestrictControls = GuestModeRestrictControls;
        s.GuestMaxQueuedSongs = Math.Clamp(GuestMaxQueuedSongs, 0, 20);
        s.QueueMode = KaraokeSessionHub.NormalizeQueueMode(QueueMode);
        QueueMode = s.QueueMode;
        var cleanSession = KaraokeSessionId?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(cleanSession))
        {
            s.KaraokeSessionId = cleanSession;
            if (s.KaraokeUseDefaultSession)
                s.KaraokeDefaultSessionId = cleanSession;
            KaraokeSessionId = cleanSession;
        }
        var cleanPin = KaraokeSessionPassword?.Trim() ?? string.Empty;
        s.KaraokeSessionPassword = cleanPin;
        if (s.KaraokeUseDefaultSession)
            s.KaraokeDefaultPassword = cleanPin;
        KaraokeSessionPassword = cleanPin;
        s.AutoOpenKaraokeOnStartup = AutoOpenKaraokeOnStartup;

        s.StopAllOnEscape = StopAllOnEscape;
        s.KeepAwakeDuringShow = KeepAwakeDuringShow;
        s.AutoSaveEnabled = AutoSaveEnabled;
        s.PreloadNextCue = PreloadNextCue;
        s.AccentColorHex = AccentColorHex;
        s.DefaultImportFolder = DefaultImportFolder;

        if (SelectedDevice is not null)
        {
            s.AudioDeviceIndex = SelectedDevice.Index;
            s.AudioDeviceName = SelectedDevice.Name;
            if (_audio.CurrentDeviceIndex != SelectedDevice.Index)
                _audio.SwitchDevice(SelectedDevice.Index);
        }

        _audio.ConfigureBuffer(s.AudioBufferMs);
        _audio.SetMasterVolume(1.0);

        s.EnsureHotkeys();
        foreach (var item in HotkeyBindings)
            s.Hotkeys[item.ActionId] = item.HotkeyText ?? string.Empty;

        s.Validate();
        if (persistToDb)
            await _settings.SaveAsync();
        RefreshHealthCheck();
    }

    [RelayCommand]
    private void BrowseImportFolder()
    {
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Default Import Folder",
            UseDescriptionForTitle = true,
            SelectedPath = DefaultImportFolder
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            DefaultImportFolder = dlg.SelectedPath;
    }

    [RelayCommand]
    private void BrowseEmergencySafeSceneImage()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn ảnh nền sự kiện (Backdrop)",
            Filter = "File ảnh|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|Tất cả file|*.*",
            FileName = EmergencySafeSceneImagePath
        };
        if (dlg.ShowDialog() == true)
            EmergencySafeSceneImagePath = dlg.FileName;
    }

    [RelayCommand]
    private void ClearEmergencySafeSceneImage()
        => EmergencySafeSceneImagePath = string.Empty;

    [RelayCommand]
    private async Task RefreshExtensionsAsync()
    {
        if (IsExtensionBusy) return;
        IsExtensionBusy = true;
        try
        {
            var items = await WebViewExtensionService.GetInstalledExtensionsAsync();
            InstalledExtensions.Clear();
            foreach (var ext in items)
            {
                InstalledExtensions.Add(new WebViewExtensionItem
                {
                    Id = ext.Id,
                    Name = ext.Name,
                    IsEnabled = ext.IsEnabled
                });
            }
            HasInstalledExtensions = InstalledExtensions.Count > 0;
            if (WebView2Performance.IsUsingFallbackUserDataFolder)
            {
                ExtensionStatus = "⚠ Phiên WebView2 đang chạy profile tạm (do tiến trình cũ khóa thư mục) · đóng hết app rồi mở lại để lưu extension vĩnh viễn.";
            }
            else if (InstalledExtensions.Count == 0)
            {
                ExtensionStatus = "Chưa cài extension nào · bấm 'Cài uBlock Origin Lite' để chặn quảng cáo YouTube trong WebView2.";
            }
            else
            {
                var enabledCount = InstalledExtensions.Count(x => x.IsEnabled);
                ExtensionStatus = $"✓ Đang có {InstalledExtensions.Count} extension ({enabledCount} đang bật) · tự động nạp mỗi lần mở app.";
            }
        }
        catch (Exception ex)
        {
            ExtensionStatus = $"⚠ Không đọc được danh sách extension: {ex.Message}";
        }
        finally
        {
            IsExtensionBusy = false;
            RefreshHealthCheck();
        }
    }

    [RelayCommand]
    private async Task InstallUBOLiteAsync()
    {
        if (IsExtensionBusy) return;
        IsExtensionBusy = true;
        ExtensionStatus = "Đang chuẩn bị tải uBlock Origin Lite (MV3)…";
        try
        {
            var progress = new Progress<string>(msg => ExtensionStatus = msg);
            var (ext, tag) = await WebViewExtensionService.InstallUBOLiteFromGitHubAsync(progress);
            IsExtensionBusy = false;
            await RefreshExtensionsAsync();
            ReloadActiveOutputAfterExtensionChange();
            ExtensionStatus = $"✓ Đã cài & bật {ext.Name} ({tag}) ở chế độ Optimal · đã tự tải lại màn PROGRAM!";
        }
        catch (Exception ex)
        {
            ExtensionStatus = $"⚠ Cài uBlock Origin Lite thất bại: {ex.Message}";
        }
        finally
        {
            IsExtensionBusy = false;
            RefreshHealthCheck();
        }
    }

    [RelayCommand]
    private async Task AddExtensionFromFolderAsync()
    {
        if (IsExtensionBusy) return;
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Chọn thư mục Extension đã giải nén (có chứa manifest.json)",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return;

        await InstallExtensionFromPathAsync(dlg.SelectedPath);
    }

    [RelayCommand]
    private async Task AddExtensionFromZipAsync()
    {
        if (IsExtensionBusy) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn file .zip Extension (MV3, VD: uBOLite_*.chromium.mv3.zip)",
            Filter = "Gói Extension (*.zip)|*.zip|Tất cả file|*.*"
        };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
            return;

        await InstallExtensionFromPathAsync(dlg.FileName);
    }

    private async Task InstallExtensionFromPathAsync(string sourcePath)
    {
        IsExtensionBusy = true;
        ExtensionStatus = "Đang sao chép & nạp extension vào WebView2…";
        try
        {
            var ext = await WebViewExtensionService.InstallFromFolderOrZipAsync(sourcePath);
            IsExtensionBusy = false;
            await RefreshExtensionsAsync();
            ReloadActiveOutputAfterExtensionChange();
            ExtensionStatus = $"✓ Đã cài & bật '{ext.Name}' · lưu vĩnh viễn trong WebView2.";
        }
        catch (Exception ex)
        {
            ExtensionStatus = $"⚠ Không thể cài extension: {ex.Message}";
        }
        finally
        {
            IsExtensionBusy = false;
            RefreshHealthCheck();
        }
    }

    [RelayCommand]
    private async Task ToggleExtensionAsync(WebViewExtensionItem? item)
    {
        if (item is null || IsExtensionBusy) return;
        IsExtensionBusy = true;
        try
        {
            var ok = await WebViewExtensionService.SetExtensionEnabledAsync(item.Id, item.IsEnabled);
            if (ok)
            {
                ReloadActiveOutputAfterExtensionChange();
                ExtensionStatus = item.IsEnabled
                    ? $"✓ Đã bật '{item.Name}' · áp dụng ngay trên màn PROGRAM."
                    : $"✓ Đã tạm tắt '{item.Name}'.";
            }
            else
            {
                item.IsEnabled = !item.IsEnabled;
                ExtensionStatus = "⚠ Không tìm thấy extension trong profile hiện tại.";
            }
        }
        catch (Exception ex)
        {
            item.IsEnabled = !item.IsEnabled;
            ExtensionStatus = $"⚠ Không đổi được trạng thái: {ex.Message}";
        }
        finally
        {
            IsExtensionBusy = false;
            RefreshHealthCheck();
        }
    }

    [RelayCommand]
    private async Task RemoveExtensionAsync(WebViewExtensionItem? item)
    {
        if (item is null || IsExtensionBusy) return;
        IsExtensionBusy = true;
        try
        {
            var removedName = item.Name;
            var ok = await WebViewExtensionService.RemoveExtensionAsync(item.Id);
            IsExtensionBusy = false;
            await RefreshExtensionsAsync();
            if (ok)
            {
                ReloadActiveOutputAfterExtensionChange();
                ExtensionStatus = $"✓ Đã gỡ '{removedName}'.";
            }
        }
        catch (Exception ex)
        {
            ExtensionStatus = $"⚠ Không gỡ được extension: {ex.Message}";
        }
        finally
        {
            IsExtensionBusy = false;
            RefreshHealthCheck();
        }
    }

    private static void ReloadActiveOutputAfterExtensionChange()
    {
        try
        {
            var mainWin = System.Windows.Application.Current?.MainWindow as ShowCuePlayer.MainWindow;
            var output = mainWin?.ViewModel?.VideoPlayer.OutputWindow;
            output?.ReloadActiveMediaForExtensions();
        }
        catch { /* best effort */ }
    }
}
