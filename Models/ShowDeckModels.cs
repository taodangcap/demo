using CommunityToolkit.Mvvm.ComponentModel;
using ShowCuePlayer.Services;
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
/// persisted inside .7zyx project files with live countdown/progress, optional trim range, and hotkey state.
/// </summary>
public sealed partial class ShowStageCueItem : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty]
    private string _name = "Cue mới";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CategoryDisplay))]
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
    [NotifyPropertyChangedFor(nameof(HasTrimRange))]
    [NotifyPropertyChangedFor(nameof(TrimDisplay))]
    [NotifyPropertyChangedFor(nameof(RemainingDisplay))]
    private double _startSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrimRange))]
    [NotifyPropertyChangedFor(nameof(TrimDisplay))]
    [NotifyPropertyChangedFor(nameof(RemainingDisplay))]
    private double _endSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAccentColor))]
    private string _accentColorHex = string.Empty;

    [ObservableProperty]
    private string _notes = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHotkey))]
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
    public string KindLabel => Kind == ShowCueKind.Video ? "VIDEO" : "AUDIO";

    [JsonIgnore]
    public string CategoryDisplay => string.IsNullOrWhiteSpace(Category)
        ? KindLabel
        : Category.Trim().ToUpperInvariant();

    [JsonIgnore]
    public bool HasAccentColor => !string.IsNullOrWhiteSpace(AccentColorHex);

    [JsonIgnore]
    public bool HasHotkey => !string.IsNullOrWhiteSpace(HotkeyText);

    [JsonIgnore]
    public bool HasTrimRange => StartSeconds > 0.05 || (EndSeconds > StartSeconds + 0.05);

    [JsonIgnore]
    public string TrimDisplay
    {
        get
        {
            if (!HasTrimRange) return string.Empty;
            var startStr = FormatCompactTime(Math.Max(0, StartSeconds));
            var endStr = EndSeconds > StartSeconds + 0.05 ? FormatCompactTime(EndSeconds) : "Hết";
            return $"{startStr} → {endStr}";
        }
    }

    [JsonIgnore]
    public string StateBadgeText => IsPlaying
        ? "LIVE"
        : IsPaused
            ? "PAUSE"
            : "READY";

    [JsonIgnore]
    public double EffectiveEndSeconds
    {
        get
        {
            if (EndSeconds > StartSeconds + 0.05)
                return DurationSeconds > 0 ? Math.Min(EndSeconds, DurationSeconds) : EndSeconds;
            return DurationSeconds;
        }
    }

    [JsonIgnore]
    public double EffectiveSegmentDurationSeconds
    {
        get
        {
            var end = EffectiveEndSeconds;
            if (end <= 0) return DurationSeconds;
            return Math.Max(0, end - Math.Max(0, StartSeconds));
        }
    }

    [JsonIgnore]
    public string RemainingDisplay
    {
        get
        {
            var end = EffectiveEndSeconds;
            if (end <= 0 || !double.IsFinite(end))
                return "--:--";

            if (IsPlaying || IsPaused)
            {
                var remaining = Math.Max(0, end - Math.Clamp(PositionSeconds, 0, end));
                return $"-{FormatCompactTime(remaining)}";
            }

            return FormatCompactTime(Math.Max(0, EffectiveSegmentDurationSeconds));
        }
    }

    [JsonIgnore]
    public string TimeDisplay
    {
        get
        {
            var end = EffectiveEndSeconds;
            if (end <= 0 || !double.IsFinite(end))
                return "--:--";

            if (IsPlaying || IsPaused)
            {
                var pos = Math.Clamp(double.IsFinite(PositionSeconds) ? PositionSeconds : 0, 0, end);
                var rem = Math.Max(0, end - pos);
                return $"{FormatCompactTime(pos)} / {FormatCompactTime(end)} · -{FormatCompactTime(rem)}";
            }

            return FormatCompactTime(Math.Max(0, EffectiveSegmentDurationSeconds));
        }
    }

    public void UpdatePlaybackProgress(double positionSeconds, double durationSeconds)
    {
        var safeDuration = double.IsFinite(durationSeconds) && durationSeconds > 0 ? durationSeconds : 0.0;
        DurationSeconds = safeDuration;

        var start = Math.Max(0.0, StartSeconds);
        var effectiveEnd = EffectiveEndSeconds;
        if (effectiveEnd <= 0)
        {
            PositionSeconds = 0;
            PlaybackProgress = 0;
            return;
        }

        var safePosition = double.IsFinite(positionSeconds) && positionSeconds > 0
            ? Math.Clamp(positionSeconds, 0.0, effectiveEnd)
            : 0.0;

        var window = Math.Max(0.1, effectiveEnd - start);
        PositionSeconds = safePosition;
        PlaybackProgress = Math.Clamp((safePosition - start) / window, 0.0, 1.0);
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
            StartSeconds = Math.Max(0, StartSeconds),
            EndSeconds = Math.Max(0, EndSeconds),
            AccentColorHex = AccentColorHex,
            Notes = Notes,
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
        StartSeconds = double.IsFinite(StartSeconds) && StartSeconds > 0 ? StartSeconds : 0;
        EndSeconds = double.IsFinite(EndSeconds) && EndSeconds > StartSeconds + 0.05 ? EndSeconds : 0;
        AccentColorHex = AccentColorHex?.Trim() ?? string.Empty;
        Notes = Notes?.Trim() ?? string.Empty;
        HotkeyText = HotkeyText?.Trim() ?? string.Empty;
        OnPropertyChanged(nameof(FileExists));
        OnPropertyChanged(nameof(CategoryDisplay));
        OnPropertyChanged(nameof(HasTrimRange));
        OnPropertyChanged(nameof(TrimDisplay));
        OnPropertyChanged(nameof(HasHotkey));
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

/// <summary>A single image or short video slide inside the Program Slideshow Deck.</summary>
public sealed partial class ShowSlideItem : ObservableObject
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [ObservableProperty]
    private string _title = "Slide";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileExists))]
    [NotifyPropertyChangedFor(nameof(IsVideoSlide))]
    private string _filePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCaption))]
    private string _caption = string.Empty;

    /// <summary>Optional custom duration (seconds) for image slides. 0 uses deck IntervalSeconds.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDurationOverride))]
    [NotifyPropertyChangedFor(nameof(OverrideBadgeText))]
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

    [JsonIgnore]
    public bool IsVideoSlide => !string.IsNullOrWhiteSpace(FilePath) && MetadataService.IsVideoOnlyFormat(FilePath);

    [JsonIgnore]
    public bool HasCaption => !string.IsNullOrWhiteSpace(Caption);

    [JsonIgnore]
    public bool HasDurationOverride => !IsVideoSlide && DurationOverrideSeconds > 0;

    [JsonIgnore]
    public string OverrideBadgeText => HasDurationOverride ? $"{DurationOverrideSeconds:0.#}s" : string.Empty;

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
        Caption = Caption?.Trim() ?? string.Empty;
        DurationOverrideSeconds = double.IsFinite(DurationOverrideSeconds)
            ? Math.Clamp(DurationOverrideSeconds, 0, 3600)
            : 0;
        OnPropertyChanged(nameof(FileExists));
        OnPropertyChanged(nameof(IsVideoSlide));
        OnPropertyChanged(nameof(HasCaption));
        OnPropertyChanged(nameof(HasDurationOverride));
        OnPropertyChanged(nameof(OverrideBadgeText));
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

    [ObservableProperty]
    private Guid? _linkedAudioCueId;

    [ObservableProperty]
    private double _videoSlideVolume = 1.0;

    [ObservableProperty]
    private bool _showCaptionsOnProgram = true;

    public void Normalize()
    {
        IntervalSeconds = double.IsFinite(IntervalSeconds)
            ? Math.Clamp(IntervalSeconds, 1.0, 300.0)
            : 5.0;
        VideoSlideVolume = double.IsFinite(VideoSlideVolume)
            ? Math.Clamp(VideoSlideVolume, 0.0, 1.0)
            : 1.0;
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
            ReturnToKaraokeOnEnd = ReturnToKaraokeOnEnd,
            LinkedAudioCueId = LinkedAudioCueId,
            VideoSlideVolume = VideoSlideVolume,
            ShowCaptionsOnProgram = ShowCaptionsOnProgram
        };
    }
}
