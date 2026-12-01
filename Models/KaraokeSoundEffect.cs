using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json.Serialization;

namespace ShowCuePlayer.Models;

/// <summary>Một nút âm thanh tùy chỉnh trên soundboard Karaoke.</summary>
public sealed partial class KaraokeSoundEffect : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private string _name = "Hiệu ứng";

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private bool _loop;

    /// <summary>Per-effect gain (0..1), multiplied by the Karaoke master volume.</summary>
    [ObservableProperty]
    private double _volume = 1.0;

    /// <summary>Global hotkey in OBS-style format, for example Ctrl+Shift+F1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotkeyDisplay))]
    [NotifyPropertyChangedFor(nameof(HotkeyBadgeText))]
    private string _hotkeyText = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(DurationDisplay))]
    private bool _isPlaying;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(DurationDisplay))]
    private bool _isPaused;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(DurationDisplay))]
    private double _durationSeconds;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(DurationDisplay))]
    private double _positionSeconds;

    [ObservableProperty]
    [property: JsonIgnore]
    private double _playbackProgress;

    [JsonIgnore]
    public string HotkeyDisplay => string.IsNullOrWhiteSpace(HotkeyText)
        ? string.Empty
        : $"⌨ {HotkeyText}";

    [JsonIgnore]
    public string HotkeyBadgeText => string.IsNullOrWhiteSpace(HotkeyText)
        ? string.Empty
        : HotkeyText.Trim();

    [JsonIgnore]
    public string DurationDisplay
    {
        get
        {
            if (DurationSeconds <= 0 || !double.IsFinite(DurationSeconds))
                return "--:--";

            if (IsPlaying || IsPaused)
            {
                var pos = Math.Clamp(double.IsFinite(PositionSeconds) ? PositionSeconds : 0, 0, DurationSeconds);
                return $"{FormatCompactTime(pos)} / {FormatCompactTime(DurationSeconds)}";
            }

            return FormatCompactTime(DurationSeconds);
        }
    }

    public static double ComputePlaybackProgress(double positionSeconds, double durationSeconds)
    {
        if (!double.IsFinite(positionSeconds) || !double.IsFinite(durationSeconds) || durationSeconds <= 0)
            return 0.0;

        return Math.Clamp(positionSeconds / durationSeconds, 0.0, 1.0);
    }

    public void UpdatePlaybackProgress(double positionSeconds, double durationSeconds)
    {
        var safeDuration = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 0.0;
        var safePosition = safeDuration > 0 && double.IsFinite(positionSeconds) && positionSeconds > 0
            ? Math.Clamp(positionSeconds, 0.0, safeDuration)
            : 0.0;

        DurationSeconds = safeDuration;
        PositionSeconds = safePosition;
        PlaybackProgress = ComputePlaybackProgress(safePosition, safeDuration);
    }

    private static string FormatCompactTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}
