using System.Text.Json;

namespace ShowCuePlayer.Models;

/// <summary>Application-wide settings persisted in SQLite and embedded in project files.</summary>
public class AppSettings
{
    private static readonly JsonSerializerOptions CloneJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
    // Audio
    public int AudioDeviceIndex { get; set; } = -1;   // -1 = default
    public string AudioDeviceName { get; set; } = "Default";
    /// <summary>Windows render endpoint used by the Karaoke WebView and external mixer.</summary>
    public string KaraokeAudioEndpointId { get; set; } = string.Empty;
    public string KaraokeAudioEndpointName { get; set; } = string.Empty;
    public double MasterVolume { get; set; } = 1.0;
    public double AudioBusVolume { get; set; } = 1.0;
    public double VideoBusVolume { get; set; } = 1.0;
    public double KaraokeBusVolume { get; set; } = 1.0;
    public double CrossfadeSeconds { get; set; } = 2.0;
    public int AudioBufferMs { get; set; } = 100;
    public bool UseWasapi { get; set; }

    // UI
    public string AccentColorHex { get; set; } = "#6C63FF";
    public bool ShowCardArtwork { get; set; } = true;
    public int CardColumns { get; set; }               // 0 = auto
    public bool EditModeEnabled { get; set; }

    // Project
    public bool AutoSaveEnabled { get; set; } = true;
    public int AutoSaveIntervalSeconds { get; set; } = 30;
    public string DefaultImportFolder { get; set; } = string.Empty;
    public string LastProjectPath { get; set; } = string.Empty;
    public List<string> RecentProjects { get; set; } = new List<string>();

    // Playback
    public bool PreloadNextCue { get; set; } = true;
    public bool StopAllOnEscape { get; set; } = true;
    public string Language { get; set; } = "en";

    // Dual-monitor video output (event / stage)
    /// <summary>DeviceName of preferred output monitor (e.g. \\.\DISPLAY2).</summary>
    public string VideoOutputDeviceName { get; set; } = string.Empty;
    /// <summary>Prefer non-primary screen as output when no saved preference.</summary>
    public bool PreferSecondaryOutput { get; set; } = true;
    /// <summary>Keep black fullscreen on projector when media stops (never flash desktop).</summary>

    // LED event output
    public string LedOutputProfileId { get; set; } = "full-hd";
    public string LedCustomProfileName { get; set; } = "Custom LED";
    public int LedCustomCanvasWidth { get; set; } = 1920;
    public int LedCustomCanvasHeight { get; set; } = 1080;
    public LedScalingMode LedCustomScalingMode { get; set; } = LedScalingMode.Fit;
    public string EmergencySafeSceneImagePath { get; set; } = string.Empty;

    // Karaoke (embedded local server or huy.sale HTTPS)
    public bool UseEmbeddedKaraokeServer { get; set; } = true;
    public int EmbeddedKaraokePort { get; set; } = 19191;
    /// <summary>False (mặc định): chỉ máy chủ 127.0.0.1 điều khiển, khóa khách trên Wi-Fi.</summary>
    public bool AllowLanRemoteAccess { get; set; } = false;
    public bool AutoOpenKaraokeOnStartup { get; set; } = true;
    /// <summary>Mức âm lượng khi bật nút 🎤 MC NÓI (5..50%, mặc định 18%).</summary>
    public int McTalkoverVolumePercent { get; set; } = 18;
    /// <summary>Thời gian hạ/nâng mượt khi bật MC NÓI (ms: 300 / 500 / 1000).</summary>
    public int McTalkoverFadeMs { get; set; } = 500;
    /// <summary>Đặt âm lượng về mức an toàn mỗi khi khởi động app.</summary>
    public bool UseSafeStartupVolume { get; set; } = false;
    /// <summary>Mức âm lượng khởi động an toàn (10..100%, mặc định 75%).</summary>
    public int SafeStartupVolumePercent { get; set; } = 75;
    /// <summary>Tiêu đề màn hình chờ TV khi chưa có bài hát.</summary>
    public string TvIdleTitle { get; set; } = "Chưa có bài hát nào cả";
    /// <summary>Dòng phụ màn hình chờ TV khi chưa có bài hát.</summary>
    public string TvIdleSubtitle { get; set; } = "Đang chờ chọn bài hát để phát";
    /// <summary>Đường dẫn logo riêng cho màn hình chờ TV (để trống = logo mặc định).</summary>
    public string TvIdleLogoPath { get; set; } = string.Empty;
    /// <summary>Tự bung Fullscreen ra màn phụ (M2/LED) ngay khi khởi động app.</summary>
    public bool AutoFullscreenSecondaryOnStartup { get; set; } = false;
    /// <summary>Tự bung Fullscreen ra màn phụ (M2/LED) khi bấm Phát bài hát (1 màn vẫn giữ gọn trong PROGRAM).</summary>
    public bool AutoOpenSecondaryOnPlay { get; set; } = true;
    /// <summary>Kiểu phát YouTube trên PROGRAM: luôn dùng Embed (1920x1080 Full HD, điều khiển tua/play/pause đầy đủ).</summary>
    public string YouTubePlaybackMode { get; set; } = "Embed";
    /// <summary>Dùng PrintWindow chụp trực tiếp Preview PROGRAM (Bgr32, sửa preview mờ/xám trên một số GPU/DWM).</summary>
    public bool UseCapturePreviewFallback { get; set; } = false;
    /// <summary>Chế độ sắp xếp hàng chờ Karaoke: fifo (mặc định) | round_robin (xoay vòng công bằng theo ca sĩ/bàn).</summary>
    public string QueueMode { get; set; } = "fifo";
    /// <summary>Hiện mã QR kết nối trên màn hình chờ TV khi chưa có bài hát.</summary>
    public bool ShowStandbyQr { get; set; } = true;
    /// <summary>Hiện thanh "Bài tiếp theo" + Tên ca sĩ / Số bàn trên màn hình TV.</summary>
    public bool ShowUpNextBannerOnTv { get; set; } = true;
    /// <summary>Chế độ Khách an toàn: điện thoại LAN chỉ được chọn bài vào hàng chờ, chặn Phát đè / Next / Dừng / Xóa bài người khác.</summary>
    public bool GuestModeRestrictControls { get; set; } = true;
    /// <summary>Số bài tối đa mỗi điện thoại khách được đặt trong hàng chờ cùng lúc (0 = không giới hạn).</summary>
    public int GuestMaxQueuedSongs { get; set; } = 3;
    /// <summary>Chế độ hiển thị ảnh nền Backdrop: Uniform (Vừa khung) | UniformToFill (Tràn viền).</summary>
    public string EventBackdropStretchMode { get; set; } = "Uniform";
    /// <summary>Tốc độ chữ chạy Marquee: slow | normal | fast.</summary>
    public string EventMarqueeSpeed { get; set; } = "normal";
    /// <summary>Cỡ chữ chạy Marquee: small | medium | large.</summary>
    public string EventMarqueeSize { get; set; } = "medium";
    /// <summary>Giữ Windows không tự tắt màn hình / ngủ (Sleep) suốt lúc chạy show.</summary>
    public bool KeepAwakeDuringShow { get; set; } = true;
    /// <summary>Các mẫu chữ chạy nhanh lên màn LED sự kiện.</summary>
    public List<string> EventMarqueePresets { get; set; } = CreateDefaultMarqueePresets();

    public static List<string> CreateDefaultMarqueePresets() => new()
    {
        "🎉 Chào mừng quý khách tham dự chương trình!",
        "🥂 Kính mời quý vị cùng nâng ly chúc mừng!",
        "🎂 Chúc mừng sinh nhật thật nhiều niềm vui và hạnh phúc!",
        "🚗 Thông báo: Vui lòng di chuyển xe trước cổng sự kiện."
    };
    public string KaraokeSessionId { get; set; } = string.Empty;
    public string KaraokeDefaultSessionId { get; set; } = "MIXH88";
    public string KaraokeDefaultPassword { get; set; } = "1234";
    public string KaraokeSessionPassword { get; set; } = "1234";
    /// <summary>Khóa bí mật dùng cho link Share quyền FULL điều khiển (kể cả qua LAN/Tunnel).</summary>
    public string KaraokeOperatorKey { get; set; } = string.Empty;
    /// <summary>Tự bật Tunnel Internet (Cloudflare Quick Tunnel) khi khởi động máy chủ Karaoke nội bộ.</summary>
    public bool AutoStartKaraokeTunnel { get; set; } = false;
    public bool KaraokeUseDefaultSession { get; set; } = true;
    public string KaraokeRemoteBaseUrl { get; set; } = "https://huy.sale/remote?session=";
    public string KaraokePlayerUrl { get; set; } = "https://huy.sale/player";
    /// <summary>Remote WebView layout: phone | pc</summary>
    public string KaraokeRemoteUiMode { get; set; } = "phone";
    /// <summary>Automatically advance to the next queued karaoke song.</summary>
    public bool KaraokeAutoNextEnabled { get; set; }
    /// <summary>One-time migration marker for the safer manual-TAKE karaoke default.</summary>
    public bool KaraokeSafeTakeDefaultsApplied { get; set; }
    /// <summary>Test 1 màn: OUTPUT karaoke dạng cửa sổ trên cùng màn control (không fullscreen màn 2).</summary>
    public bool KaraokeSingleScreenTest { get; set; } = true;
    /// <summary>Các nút âm thanh tùy chỉnh của soundboard Karaoke.</summary>
    public List<KaraokeSoundEffect> KaraokeSoundEffects { get; set; } = new();

    /// <summary>OBS-style hotkeys: actionId → "Ctrl+Shift+A". Empty = unbound.</summary>
    public Dictionary<string, string> Hotkeys { get; set; } = HotkeyActions.CreateDefaults();

    /// <summary>Keep only Karaoke actions and merge defaults for new installs/upgrades.</summary>
    public void EnsureHotkeys()
    {
        var defaults = HotkeyActions.CreateDefaults();
        Hotkeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var legacyAction in Hotkeys.Keys
                     .Where(action => !HotkeyActions.SupportedIds.Contains(action))
                     .ToArray())
            Hotkeys.Remove(legacyAction);
        foreach (var kv in defaults)
        {
            if (!Hotkeys.ContainsKey(kv.Key))
                Hotkeys[kv.Key] = kv.Value;
        }
    }

    public void Validate()
    {
        MasterVolume = ClampVolume(MasterVolume);
        AudioBusVolume = ClampVolume(AudioBusVolume);
        VideoBusVolume = ClampVolume(VideoBusVolume);
        KaraokeBusVolume = ClampVolume(KaraokeBusVolume);
        CrossfadeSeconds = double.IsFinite(CrossfadeSeconds) ? Math.Clamp(CrossfadeSeconds, 0, 60) : 2;
        AudioBufferMs = Math.Clamp(AudioBufferMs, 5, 5000);
        EmbeddedKaraokePort = Math.Clamp(EmbeddedKaraokePort, 1024, 65535);
        McTalkoverVolumePercent = Math.Clamp(McTalkoverVolumePercent, 5, 50);
        McTalkoverFadeMs = Math.Clamp(McTalkoverFadeMs, 150, 2000);
        SafeStartupVolumePercent = Math.Clamp(SafeStartupVolumePercent, 10, 100);
        TvIdleTitle = string.IsNullOrWhiteSpace(TvIdleTitle) ? "Chưa có bài hát nào cả" : TvIdleTitle.Trim();
        TvIdleSubtitle = TvIdleSubtitle?.Trim() ?? string.Empty;
        TvIdleLogoPath = TvIdleLogoPath?.Trim() ?? string.Empty;
        YouTubePlaybackMode = "Embed";
        QueueMode = string.Equals(QueueMode?.Trim(), "round_robin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(QueueMode?.Trim(), "round-robin", StringComparison.OrdinalIgnoreCase)
            ? "round_robin"
            : "fifo";
        GuestMaxQueuedSongs = Math.Clamp(GuestMaxQueuedSongs, 0, 20);
        EventBackdropStretchMode = string.Equals(EventBackdropStretchMode, "UniformToFill", StringComparison.OrdinalIgnoreCase)
            ? "UniformToFill"
            : "Uniform";
        EventMarqueeSpeed = EventMarqueeSpeed?.Trim().ToLowerInvariant() switch
        {
            "slow" => "slow",
            "fast" => "fast",
            _ => "normal"
        };
        EventMarqueeSize = EventMarqueeSize?.Trim().ToLowerInvariant() switch
        {
            "small" => "small",
            "large" => "large",
            _ => "medium"
        };
        EventMarqueePresets = (EventMarqueePresets ?? CreateDefaultMarqueePresets())
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();
        if (EventMarqueePresets.Count == 0)
            EventMarqueePresets = CreateDefaultMarqueePresets();
        KaraokeAudioEndpointId = KaraokeAudioEndpointId?.Trim() ?? string.Empty;
        KaraokeAudioEndpointName = KaraokeAudioEndpointName?.Trim() ?? string.Empty;
        AutoSaveIntervalSeconds = Math.Clamp(AutoSaveIntervalSeconds, 5, 3600);
        RecentProjects ??= new List<string>();
        RecentProjects = RecentProjects.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
        KaraokeSoundEffects ??= new List<KaraokeSoundEffect>();
        var soundEffectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        KaraokeSoundEffects = KaraokeSoundEffects
            .Where(effect => effect is not null && !string.IsNullOrWhiteSpace(effect.FilePath))
            .Take(200)
            .Select(effect =>
            {
                effect.Id = string.IsNullOrWhiteSpace(effect.Id) || !soundEffectIds.Add(effect.Id)
                    ? Guid.NewGuid().ToString("N")
                    : effect.Id;
                soundEffectIds.Add(effect.Id);
                effect.Name = string.IsNullOrWhiteSpace(effect.Name)
                    ? Path.GetFileNameWithoutExtension(effect.FilePath)
                    : effect.Name.Trim();
                effect.HotkeyText = effect.HotkeyText?.Trim() ?? string.Empty;
                effect.Volume = ClampVolume(effect.Volume);
                return effect;
            })
            .ToList();
        EnsureHotkeys();
    }

    private static double ClampVolume(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;

    /// <summary>Creates a deep validated copy of all persisted settings.</summary>
    public AppSettings Clone()
    {
        var json = JsonSerializer.Serialize(this, CloneJsonOptions);
        var copy = JsonSerializer.Deserialize<AppSettings>(json, CloneJsonOptions) ?? new AppSettings();
        copy.Validate();
        return copy;
    }
}
