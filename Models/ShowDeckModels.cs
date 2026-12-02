using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace ShowCuePlayer.Models;

/// <summary>Active visual source currently occupying the PROGRAM output.</summary>
public enum ShowProgramSourceKind
{
    Karaoke,
    LocalVideo,
    Slide
}

/// <summary>Kind of cue inside the operator Show Cue &amp; Video/Audio Deck.</summary>
public enum ShowCueKind
{
    Video,
    Audio
}

/// <summary>
/// A single Video or Audio Show Cue item (Intro, Sponsor Clip, Jingle, Voice-off, Event BGM)
/// persisted inside .7zyx project files with live countdown/progress state.
/// </summary>
public sealed partial class ShowStageCueItem : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty]
    private string _name = "Cue mới";

    [ObservableProperty]
    private string _category = "VIDEO";

    public ShowCueKind Kind { get; set; } = ShowCueKind.Video;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileExists))]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private double _volume = 1.0;

    [ObservableProperty]
    private bool _loop;

    [ObservableProperty]
    private double _fadeInSeconds = 0.35;

    [ObservableProperty]
    private double _fadeOutSeconds = 0.4;

    [ObservableProperty]
    private bool _returnToKaraokeOnEnd = true;

    [ObservableProperty]
    private string _hotkeyText = string.Empty;

    public int SortOrder { get; set; }

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    [NotifyPropertyChangedFor(nameof(RemainingDisplay))]
    [NotifyPropertyChangedFor(nameof(StateBadgeText))]
    private bool _isPlaying;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    [NotifyPropertyChangedFor(nameof(RemainingDisplay))]
    [NotifyPropertyChangedFor(nameof(StateBadgeText))]
    private bool _isPaused;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    [NotifyPropertyChangedFor(nameof(RemainingDisplay))]
    private double _durationSeconds;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(TimeDisplay))]
    [NotifyPropertyChangedFor(nameof(RemainingDisplay))]
    private double _positionSeconds;

    [ObservableProperty]
    [property: JsonIgnore]
    private double _playbackProgress;

    [JsonIgnore]
    public bool FileExists => !string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath);

    [JsonIgnore]
    public bool IsVideoCue => Kind == ShowCueKind.Video;

    [JsonIgnore]
    public bool IsAudioCue => Kind == ShowCueKind.Audio;

    [JsonIgnore]
    public string KindLabel => Kind == ShowCueKind.Video ? "🎬 VIDEO" : "🔊 AUDIO";

    [JsonIgnore]
    public string StateBadgeText => IsPlaying
        ? "▶ LIVE"
        : IsPaused
            ? "⏸ PAUSE"
            : "● READY";

    [JsonIgnore]
    public string RemainingDisplay
    {
        get
        {
            if (DurationSeconds <= 0 || !double.IsFinite(DurationSeconds))
                return "--:--";

            if (IsPlaying || IsPaused)
            {
                var remaining = Math.Max(0, DurationSeconds - Math.Clamp(PositionSeconds, 0, DurationSeconds));
                return $"-{FormatCompactTime(remaining)}";
            }

            return FormatCompactTime(DurationSeconds);
        }
    }

    [JsonIgnore]
    public string TimeDisplay
    {
        get
        {
            if (DurationSeconds <= 0 || !double.IsFinite(DurationSeconds))
                return "--:--";

            if (IsPlaying || IsPaused)
            {
                var pos = Math.Clamp(double.IsFinite(PositionSeconds) ? PositionSeconds : 0, 0, DurationSeconds);
                var rem = Math.Max(0, DurationSeconds - pos);
                return $"{FormatCompactTime(pos)} / {FormatCompactTime(DurationSeconds)} · -{FormatCompactTime(rem)}";
            }

            return FormatCompactTime(DurationSeconds);
        }
    }

    public void UpdatePlaybackProgress(double positionSeconds, double durationSeconds)
    {
        var safeDuration = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 0.0;
        var safePosition = safeDuration > 0 && double.IsFinite(positionSeconds) && positionSeconds > 0
            ? Math.Clamp(positionSeconds, 0.0, safeDuration)
            : 0.0;

        DurationSeconds = safeDuration;
        PositionSeconds = safePosition;
        PlaybackProgress = safeDuration > 0 ? Math.Clamp(safePosition / safeDuration, 0.0, 1.0) : 0.0;
    }

    public void ResetPlaybackState()
    {
        IsPlaying = false;
        IsPaused = false;
        PositionSeconds = 0;
        PlaybackProgress = 0;
    }

    public ShowStageCueItem Clone()
    {
        return new ShowStageCueItem
        {
            Id = Id == Guid.Empty ? Guid.NewGuid() : Id,
            Name = Name,
            Category = Category,
            Kind = Kind,
            FilePath = FilePath,
            Volume = Math.Clamp(Volume, 0, 1),
            Loop = Loop,
            FadeInSeconds = Math.Clamp(FadeInSeconds, 0, 5),
            FadeOutSeconds = Math.Clamp(FadeOutSeconds, 0, 5),
            ReturnToKaraokeOnEnd = ReturnToKaraokeOnEnd,
            HotkeyText = HotkeyText,
            SortOrder = SortOrder,
            DurationSeconds = DurationSeconds
        };
    }

    public void Normalize()
    {
        if (Id == Guid.Empty) Id = Guid.NewGuid();
        Name = string.IsNullOrWhiteSpace(Name)
            ? (string.IsNullOrWhiteSpace(FilePath) ? "Cue mới" : Path.GetFileNameWithoutExtension(FilePath))
            : Name.Trim();
        Category = string.IsNullOrWhiteSpace(Category)
            ? (Kind == ShowCueKind.Video ? "VIDEO" : "AUDIO")
            : Category.Trim().ToUpperInvariant();
        FilePath ??= string.Empty;
        Volume = double.IsFinite(Volume) ? Math.Clamp(Volume, 0, 1) : 1.0;
        FadeInSeconds = double.IsFinite(FadeInSeconds) ? Math.Clamp(FadeInSeconds, 0, 5) : 0.35;
        FadeOutSeconds = double.IsFinite(FadeOutSeconds) ? Math.Clamp(FadeOutSeconds, 0, 5) : 0.4;
        HotkeyText = HotkeyText?.Trim() ?? string.Empty;
        OnPropertyChanged(nameof(FileExists));
    }

    public static string FormatCompactTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
            seconds = 0;

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}

/// <summary>A single image slide inside the Program Slideshow Deck.</summary>
public sealed partial class ShowSlideItem : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty]
    private string _title = "Slide";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileExists))]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private string _caption = string.Empty;

    /// <summary>Optional custom duration (seconds). 0 uses deck IntervalSeconds.</summary>
    [ObservableProperty]
    private double _durationOverrideSeconds;

    public int SortOrder { get; set; }

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isActive;

    [ObservableProperty]
    [property: JsonIgnore]
    private int _slideNumber;

    [ObservableProperty]
    [property: JsonIgnore]
    private ImageSource? _thumbnail;

    [JsonIgnore]
    public bool FileExists => !string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath);

    public ShowSlideItem Clone()
    {
        return new ShowSlideItem
        {
            Id = Id == Guid.Empty ? Guid.NewGuid() : Id,
            Title = Title,
            FilePath = FilePath,
            Caption = Caption,
            DurationOverrideSeconds = DurationOverrideSeconds,
            SortOrder = SortOrder
        };
    }

    public void Normalize()
    {
        if (Id == Guid.Empty) Id = Guid.NewGuid();
        FilePath ??= string.Empty;
        Title = string.IsNullOrWhiteSpace(Title)
            ? (string.IsNullOrWhiteSpace(FilePath) ? "Slide" : Path.GetFileNameWithoutExtension(FilePath))
            : Title.Trim();
        Caption ??= string.Empty;
        DurationOverrideSeconds = double.IsFinite(DurationOverrideSeconds)
            ? Math.Clamp(DurationOverrideSeconds, 0, 3600)
            : 0;
        OnPropertyChanged(nameof(FileExists));
    }
}

/// <summary>Slideshow deck playback configuration saved inside .7zyx.</summary>
public sealed partial class ShowSlideDeckSettings : ObservableObject
{
    [ObservableProperty]
    private double _intervalSeconds = 5.0;

    [ObservableProperty]
    private bool _autoAdvance = true;

    [ObservableProperty]
    private bool _loop = true;

    [ObservableProperty]
    private bool _shuffle;

    [ObservableProperty]
    private bool _stretchFill;

    [ObservableProperty]
    private bool _returnToKaraokeOnEnd;

    public void Normalize()
    {
        IntervalSeconds = double.IsFinite(IntervalSeconds)
            ? Math.Clamp(IntervalSeconds, 1.0, 300.0)
            : 5.0;
    }

    public ShowSlideDeckSettings Clone()
    {
        Normalize();
        return new ShowSlideDeckSettings
        {
            IntervalSeconds = IntervalSeconds,
            AutoAdvance = AutoAdvance,
            Loop = Loop,
            Shuffle = Shuffle,
            StretchFill = StretchFill,
            ReturnToKaraokeOnEnd = ReturnToKaraokeOnEnd
        };
    }
}
