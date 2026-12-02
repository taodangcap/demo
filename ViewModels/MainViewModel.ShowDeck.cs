using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ShowCuePlayer.ViewModels;

public sealed partial class MainViewModel
{
    private readonly Guid _slideProgramOwnerId = Guid.NewGuid();
    private readonly Dictionary<Guid, int> _activeShowAudioHandles = new();
    private readonly Dictionary<int, Guid> _showAudioHandleToCueId = new();
    private readonly SemaphoreSlim _showDeckMediaGate = new(1, 1);
    private readonly Random _slideShuffleRandom = new();
    private readonly List<int> _slideRecentHistory = new();
    private System.Windows.Threading.DispatcherTimer? _showDeckTicker;
    private CancellationTokenSource? _showMetadataCts;
    private long _slideOperationVersion;
    private bool _showDeckInitialized;
    private double _slideDurationSecondsForCurrent = 5.0;
    private DateTimeOffset _lastSlideTickUtc = DateTimeOffset.UtcNow;
    private double _showDuckMultiplier = 1.0;

    public ObservableCollection<ShowStageCueItem> ShowStageCues { get; } = new();
    public ObservableCollection<ShowStageCueItem> FilteredShowCues { get; } = new();
    public ObservableCollection<ShowSlideItem> SlideItems { get; } = new();

    public IReadOnlyList<double> SlideIntervalPresets { get; } = new double[] { 3, 5, 8, 10, 15, 30 };

    [ObservableProperty]
    private ShowSlideDeckSettings _slideSettings = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKaraokeDeckTab))]
    [NotifyPropertyChangedFor(nameof(IsShowMediaDeckTab))]
    private int _leftDeckTabIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowCueFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsShowCueFilterVideo))]
    [NotifyPropertyChangedFor(nameof(IsShowCueFilterAudio))]
    private string _showCueFilterMode = "ALL";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKaraokeActiveOnProgram))]
    [NotifyPropertyChangedFor(nameof(IsNonKaraokeOnProgram))]
    [NotifyPropertyChangedFor(nameof(IsLocalVideoOnProgram))]
    [NotifyPropertyChangedFor(nameof(IsSlideOnProgram))]
    private ShowProgramSourceKind _activeProgramSource = ShowProgramSourceKind.Karaoke;

    [ObservableProperty]
    private ShowStageCueItem? _activeVideoCue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideStatusSummaryText))]
    private ShowSlideItem? _activeSlideItem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideStatusSummaryText))]
    private bool _isSlidePlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideStatusSummaryText))]
    private bool _isSlidePaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideStatusSummaryText))]
    private int _currentSlideIndex = -1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideStatusSummaryText))]
    private double _slideCountdownRemainingSeconds;

    [ObservableProperty]
    private double _programMediaPositionSeconds;

    [ObservableProperty]
    private double _programMediaDurationSeconds;

    [ObservableProperty]
    private string _programMediaElapsedDisplay = "0:00";

    [ObservableProperty]
    private string _programMediaDurationDisplay = "0:00";

    [ObservableProperty]
    private string _programActiveTitle = "KARAOKE";

    [ObservableProperty]
    private string _programCountdownBadgeText = string.Empty;

    public bool IsKaraokeDeckTab => LeftDeckTabIndex == 0;
    public bool IsShowMediaDeckTab => LeftDeckTabIndex == 1;

    public bool IsShowCueFilterAll => string.Equals(ShowCueFilterMode, "ALL", StringComparison.OrdinalIgnoreCase);
    public bool IsShowCueFilterVideo => string.Equals(ShowCueFilterMode, "VIDEO", StringComparison.OrdinalIgnoreCase);
    public bool IsShowCueFilterAudio => string.Equals(ShowCueFilterMode, "AUDIO", StringComparison.OrdinalIgnoreCase);

    public bool IsKaraokeActiveOnProgram => ActiveProgramSource == ShowProgramSourceKind.Karaoke;
    public bool IsNonKaraokeOnProgram => ActiveProgramSource != ShowProgramSourceKind.Karaoke;
    public bool IsLocalVideoOnProgram => ActiveProgramSource == ShowProgramSourceKind.LocalVideo;
    public bool IsSlideOnProgram => ActiveProgramSource == ShowProgramSourceKind.Slide;

    public bool HasShowStageCues => ShowStageCues.Count > 0;
    public string ShowStageCueCountText => $"{ShowStageCues.Count}";
    public bool HasSlideItems => SlideItems.Count > 0;
    public string SlideCountText => $"{SlideItems.Count}";

    public string SlideStatusSummaryText
    {
        get
        {
            if (SlideItems.Count == 0)
                return "Chưa có ảnh slide";
            if (!IsSlidePlaying || CurrentSlideIndex < 0 || CurrentSlideIndex >= SlideItems.Count)
                return $"Sẵn sàng · {SlideItems.Count} ảnh";
            var ordinal = $"{CurrentSlideIndex + 1}/{SlideItems.Count}";
            if (IsSlidePaused)
                return $"Tạm dừng · Slide {ordinal}";
            if (!SlideSettings.AutoAdvance)
                return $"Thủ công · Slide {ordinal}";
            var sec = Math.Max(0, (int)Math.Ceiling(SlideCountdownRemainingSeconds));
            return $"Đang chạy Slide {ordinal} · -{sec}s";
        }
    }

    private void InitializeShowDeck()
    {
        if (_showDeckInitialized) return;
        _showDeckInitialized = true;

        SlideSettings.PropertyChanged += OnSlideSettingsPropertyChanged;
        _videoPlayer.MediaEnded += OnShowPlayerMediaEnded;
        _audio.ChannelEnded += OnShowAudioChannelEnded;

        _showDeckTicker = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _showDeckTicker.Tick += OnShowDeckTicker;
        _showDeckTicker.Start();
    }

    private void DisposeShowDeck()
    {
        _showDeckTicker?.Stop();
        _showDeckTicker = null;
        Interlocked.Exchange(ref _showMetadataCts, null)?.Cancel();
        SlideSettings.PropertyChanged -= OnSlideSettingsPropertyChanged;
        _videoPlayer.MediaEnded -= OnShowPlayerMediaEnded;
        _audio.ChannelEnded -= OnShowAudioChannelEnded;
        StopAllShowAudioCuesImmediate();
        _showDeckMediaGate.Dispose();
    }

    private void OnSlideSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        SlideSettings.Normalize();
        if (e.PropertyName == nameof(ShowSlideDeckSettings.StretchFill))
        {
            _videoPlayer.SetImageStretchMode(SlideSettings.StretchFill ? Stretch.UniformToFill : Stretch.Uniform);
        }
        else if (e.PropertyName == nameof(ShowSlideDeckSettings.AutoAdvance)
                 || e.PropertyName == nameof(ShowSlideDeckSettings.IntervalSeconds))
        {
            if (ActiveSlideItem is not null && ActiveSlideItem.DurationOverrideSeconds <= 0)
            {
                _slideDurationSecondsForCurrent = SlideSettings.IntervalSeconds;
                SlideCountdownRemainingSeconds = Math.Min(SlideCountdownRemainingSeconds, SlideSettings.IntervalSeconds);
            }
            _lastSlideTickUtc = DateTimeOffset.UtcNow;
        }
        OnPropertyChanged(nameof(SlideStatusSummaryText));
        ScheduleProjectAutoSave();
    }

    [RelayCommand]
    private void SelectKaraokeTab() => LeftDeckTabIndex = 0;

    [RelayCommand]
    private void SelectShowMediaTab() => LeftDeckTabIndex = 1;

    [RelayCommand]
    private void SetShowCueFilter(string? filter)
    {
        ShowCueFilterMode = (filter?.Trim().ToUpperInvariant()) switch
        {
            "VIDEO" => "VIDEO",
            "AUDIO" => "AUDIO",
            _ => "ALL"
        };
        RebuildFilteredShowCues();
    }

    private void RebuildFilteredShowCues()
    {
        FilteredShowCues.Clear();
        foreach (var cue in ShowStageCues)
        {
            if (ShowCueFilterMode == "VIDEO" && cue.Kind != ShowCueKind.Video) continue;
            if (ShowCueFilterMode == "AUDIO" && cue.Kind != ShowCueKind.Audio) continue;
            FilteredShowCues.Add(cue);
        }
        OnPropertyChanged(nameof(HasShowStageCues));
        OnPropertyChanged(nameof(ShowStageCueCountText));
    }

    // ─── Add / Manage Video & Audio Cues ──────────────────────────

    [RelayCommand]
    private async Task AddShowVideoFilesAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn Video để phát lên PROGRAM / Show Cue",
            Multiselect = true,
            Filter = "Tất cả Video (*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.m4v;*.webm)|*.mp4;*.mkv;*.mov;*.avi;*.wmv;*.m4v;*.webm|Tất cả tệp (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        var added = await AddShowCuesFromPathsAsync(dialog.FileNames, ShowCueKind.Video, "VIDEO");
        StatusMessage = added > 0
            ? $"Đã thêm {added} Video Cue vào danh sách phát PROGRAM"
            : "Không có tệp video hợp lệ được thêm";
    }

    [RelayCommand]
    private async Task AddShowAudioFilesAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn Audio / Jingle / Voice-off / Nhạc nền Sự kiện",
            Multiselect = true,
            Filter = "Tệp Âm thanh (*.mp3;*.wav;*.flac;*.aac;*.m4a;*.ogg;*.opus;*.wma)|*.mp3;*.wav;*.flac;*.aac;*.m4a;*.ogg;*.opus;*.wma|Tất cả tệp (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        var added = await AddShowCuesFromPathsAsync(dialog.FileNames, ShowCueKind.Audio, "AUDIO");
        StatusMessage = added > 0
            ? $"Đã thêm {added} Audio Show Cue (tự động lưu .7zyx)"
            : "Không có tệp âm thanh hợp lệ được thêm";
    }

    public async Task<int> AddShowCuesFromPathsAsync(
        IEnumerable<string> filePaths,
        ShowCueKind? forcedKind = null,
        string? category = null)
    {
        var created = new List<ShowStageCueItem>();
        foreach (var rawPath in filePaths ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath)) continue;
            var fullPath = Path.GetFullPath(rawPath);
            var kind = forcedKind ?? (MetadataService.IsAudioFormat(fullPath) ? ShowCueKind.Audio : ShowCueKind.Video);
            if (kind == ShowCueKind.Video && !MetadataService.IsVideoOnlyFormat(fullPath)) continue;
            if (kind == ShowCueKind.Audio && !MetadataService.IsAudioFormat(fullPath)) continue;

            var item = new ShowStageCueItem
            {
                Id = Guid.NewGuid(),
                Name = Path.GetFileNameWithoutExtension(fullPath),
                Category = !string.IsNullOrWhiteSpace(category)
                    ? category.Trim().ToUpperInvariant()
                    : (kind == ShowCueKind.Video ? "VIDEO" : "NHẠC NỀN"),
                Kind = kind,
                FilePath = fullPath,
                Volume = 1.0,
                FadeInSeconds = kind == ShowCueKind.Audio ? 0.4 : 0.35,
                FadeOutSeconds = 0.4,
                ReturnToKaraokeOnEnd = kind == ShowCueKind.Video,
                SortOrder = ShowStageCues.Count + created.Count
            };
            item.Normalize();
            AttachShowStageCueTracking(item);
            ShowStageCues.Add(item);
            created.Add(item);
        }

        if (created.Count == 0) return 0;
        RenumberShowCues();
        RebuildFilteredShowCues();
        ScheduleProjectAutoSave();
        await PopulateMissingShowCueDurationsAsync(created);
        return created.Count;
    }

    [RelayCommand]
    private void RemoveShowCue(ShowStageCueItem? cue)
    {
        if (cue is null) return;
        if (ReferenceEquals(ActiveVideoCue, cue))
        {
            _ = ReturnToKaraokeAsync(useFade: false);
        }
        else if (cue.Kind == ShowCueKind.Audio)
        {
            StopShowAudioCueImmediate(cue);
        }

        DetachShowStageCueTracking(cue);
        ShowStageCues.Remove(cue);
        RenumberShowCues();
        RebuildFilteredShowCues();
        ScheduleProjectAutoSave();
    }

    [RelayCommand]
    private void MoveShowCueUp(ShowStageCueItem? cue) => MoveShowCue(cue, -1);

    [RelayCommand]
    private void MoveShowCueDown(ShowStageCueItem? cue) => MoveShowCue(cue, 1);

    public void MoveShowCue(ShowStageCueItem? cue, int offset)
    {
        if (cue is null) return;
        var idx = ShowStageCues.IndexOf(cue);
        var next = idx + offset;
        if (idx < 0 || next < 0 || next >= ShowStageCues.Count) return;
        ShowStageCues.Move(idx, next);
        RenumberShowCues();
        RebuildFilteredShowCues();
        ScheduleProjectAutoSave();
    }

    private void RenumberShowCues()
    {
        for (int i = 0; i < ShowStageCues.Count; i++)
            ShowStageCues[i].SortOrder = i;
    }

    public async Task PopulateMissingShowCueDurationsAsync(IEnumerable<ShowStageCueItem>? specific = null)
    {
        var list = (specific ?? ShowStageCues)
            .Where(c => c.DurationSeconds <= 0 && !string.IsNullOrWhiteSpace(c.FilePath) && File.Exists(c.FilePath))
            .ToArray();
        if (list.Length == 0) return;

        var prev = Interlocked.Exchange(ref _showMetadataCts, new CancellationTokenSource());
        prev?.Cancel();
        prev?.Dispose();
        var token = _showMetadataCts!.Token;

        var metadata = _services.GetService<IMetadataService>() ?? new MetadataService();
        try
        {
            foreach (var cue in list)
            {
                if (token.IsCancellationRequested) return;
                var meta = await metadata.ReadAsync(cue.FilePath).ConfigureAwait(false);
                if (token.IsCancellationRequested || meta.DurationSeconds <= 0) continue;

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (cue.DurationSeconds <= 0)
                            cue.DurationSeconds = meta.DurationSeconds;
                    });
                }
                else if (cue.DurationSeconds <= 0)
                {
                    cue.DurationSeconds = meta.DurationSeconds;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { /* metadata probe is best-effort */ }
    }

    // ─── Video & Audio Show Cue Playback ──────────────────────────

    [RelayCommand]
    private Task PlayShowCueCutAsync(ShowStageCueItem? cue)
        => cue is null ? Task.CompletedTask : PlayShowCueAsync(cue, useFade: false);

    [RelayCommand]
    private Task PlayShowCueFadeAsync(ShowStageCueItem? cue)
        => cue is null ? Task.CompletedTask : PlayShowCueAsync(cue, useFade: true);

    [RelayCommand]
    private async Task ToggleShowCueAsync(ShowStageCueItem? cue)
    {
        if (cue is null) return;
        if (cue.Kind == ShowCueKind.Audio)
        {
            await ToggleShowAudioCueAsync(cue);
            return;
        }

        if (ReferenceEquals(ActiveVideoCue, cue) && ActiveProgramSource == ShowProgramSourceKind.LocalVideo)
        {
            ToggleActiveProgramPlayPause();
            return;
        }

        await PlayShowCueAsync(cue, useFade: true);
    }

    public async Task<bool> PlayShowCueAsync(ShowStageCueItem cue, bool useFade = false)
    {
        if (cue.Kind == ShowCueKind.Audio)
            return await StartShowAudioCueAsync(cue, useFade);

        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi phát Video lên PROGRAM";
            return false;
        }

        if (string.IsNullOrWhiteSpace(cue.FilePath) || !File.Exists(cue.FilePath))
        {
            StatusMessage = $"Không tìm thấy file Video: {cue.Name}";
            return false;
        }

        await _showDeckMediaGate.WaitAsync();
        try
        {
            EnsureOutputWindowReadyForShowMedia();
            StopSlideshowInternal(clearActiveSource: false);

            var prevVideo = ActiveVideoCue;
            if (prevVideo is not null && !ReferenceEquals(prevVideo, cue))
                prevVideo.ResetPlaybackState();

            var halfFadeSec = useFade ? Math.Clamp(cue.FadeOutSeconds, 0.15, 2.0) : 0;
            if (useFade)
                await _videoPlayer.FadeProgramMaskAsync(true, halfFadeSec);

            bool started = await _videoPlayer.PlayAsync(cue.Id, cue.FilePath, cue.Volume, cue.Loop);
            if (!started)
            {
                if (useFade) _videoPlayer.ClearProgramTransitionMask();
                cue.ResetPlaybackState();
                StatusMessage = $"Không phát được Video: {cue.Name}";
                return false;
            }

            ActiveVideoCue = cue;
            ActiveProgramSource = ShowProgramSourceKind.LocalVideo;
            IsKaraokeOutputOn = true;

            var dur = _videoPlayer.GetDuration();
            if (dur > 0) cue.DurationSeconds = dur;
            cue.PositionSeconds = 0;
            cue.IsPaused = false;
            cue.IsPlaying = true;

            if (useFade)
                await _videoPlayer.FadeProgramMaskAsync(false, Math.Clamp(cue.FadeInSeconds, 0.15, 2.0));

            UpdateActiveProgramTransportDisplay();
            RefreshProgramTally();
            StatusMessage = $"▶ VIDEO PROGRAM → {cue.Name}";
            return true;
        }
        finally
        {
            _showDeckMediaGate.Release();
        }
    }

    [RelayCommand]
    private void ToggleActiveProgramPlayPause()
    {
        if (ActiveProgramSource == ShowProgramSourceKind.Slide)
        {
            ToggleSlidePause();
            return;
        }

        if (ActiveProgramSource != ShowProgramSourceKind.LocalVideo || ActiveVideoCue is null)
            return;

        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = "OUTPUT FROZEN · không thể Pause/Resume khi đang đóng băng";
            return;
        }

        if (ActiveVideoCue.IsPlaying)
        {
            _videoPlayer.Pause();
            ActiveVideoCue.IsPlaying = false;
            ActiveVideoCue.IsPaused = true;
            StatusMessage = $"⏸ Tạm dừng Video: {ActiveVideoCue.Name}";
        }
        else
        {
            _videoPlayer.Resume();
            ActiveVideoCue.IsPlaying = true;
            ActiveVideoCue.IsPaused = false;
            StatusMessage = $"▶ Tiếp tục Video: {ActiveVideoCue.Name}";
        }
        UpdateActiveProgramTransportDisplay();
    }

    public void SeekActiveLocalVideo(double positionSeconds)
    {
        if (ActiveProgramSource != ShowProgramSourceKind.LocalVideo || ActiveVideoCue is null)
            return;

        _videoPlayer.Seek(positionSeconds);
        ActiveVideoCue.UpdatePlaybackProgress(positionSeconds, Math.Max(ActiveVideoCue.DurationSeconds, _videoPlayer.GetDuration()));
        UpdateActiveProgramTransportDisplay();
    }

    [RelayCommand]
    private async Task NextVideoCueAsync()
    {
        var videos = ShowStageCues.Where(c => c.Kind == ShowCueKind.Video).ToList();
        if (videos.Count == 0) return;

        int nextIdx = 0;
        if (ActiveVideoCue is not null)
        {
            var curIdx = videos.IndexOf(ActiveVideoCue);
            if (curIdx >= 0)
                nextIdx = (curIdx + 1) % videos.Count;
        }
        await PlayShowCueAsync(videos[nextIdx], useFade: true);
    }

    [RelayCommand]
    private async Task PrevVideoCueAsync()
    {
        var videos = ShowStageCues.Where(c => c.Kind == ShowCueKind.Video).ToList();
        if (videos.Count == 0) return;

        int prevIdx = videos.Count - 1;
        if (ActiveVideoCue is not null)
        {
            var curIdx = videos.IndexOf(ActiveVideoCue);
            if (curIdx >= 0)
                prevIdx = (curIdx - 1 + videos.Count) % videos.Count;
        }
        await PlayShowCueAsync(videos[prevIdx], useFade: true);
    }

    [RelayCommand]
    private Task NextProgramMediaAsync()
        => ActiveProgramSource == ShowProgramSourceKind.Slide
            ? NextSlideAsync()
            : NextVideoCueAsync();

    [RelayCommand]
    private Task PrevProgramMediaAsync()
        => ActiveProgramSource == ShowProgramSourceKind.Slide
            ? PrevSlideAsync()
            : PrevVideoCueAsync();

    private async Task ToggleShowAudioCueAsync(ShowStageCueItem cue)
    {
        if (_activeShowAudioHandles.TryGetValue(cue.Id, out var handle))
        {
            if (_audio.IsPlaying(handle))
            {
                _audio.Pause(handle);
                cue.IsPlaying = false;
                cue.IsPaused = true;
                StatusMessage = $"⏸ Tạm dừng Audio Cue: {cue.Name}";
            }
            else
            {
                _audio.Resume(handle);
                cue.IsPlaying = true;
                cue.IsPaused = false;
                StatusMessage = $"▶ Tiếp tục Audio Cue: {cue.Name}";
            }
            return;
        }

        await StartShowAudioCueAsync(cue, useFade: true);
    }

    private async Task<bool> StartShowAudioCueAsync(ShowStageCueItem cue, bool useFade)
    {
        if (string.IsNullOrWhiteSpace(cue.FilePath) || !File.Exists(cue.FilePath))
        {
            StatusMessage = $"Không tìm thấy file Audio: {cue.Name}";
            return false;
        }

        EnsureShowAudioEngineInitialized();
        StopShowAudioCueImmediate(cue);

        var handle = await _audio.LoadAsync(cue.FilePath);
        if (handle is 0 or -1)
        {
            StatusMessage = $"Không phát được Audio Cue: {cue.Name}";
            return false;
        }

        var targetVolume = GetEffectiveShowAudioCueVolume(cue);
        var duration = _audio.GetDuration(handle);
        if (duration > 0) cue.DurationSeconds = duration;

        _activeShowAudioHandles[cue.Id] = handle;
        _showAudioHandleToCueId[handle] = cue.Id;
        _audio.SetLoop(handle, cue.Loop);

        var fade = _services.GetService<IFadeEngine>();
        if (useFade && cue.FadeInSeconds > 0.05 && fade is not null)
        {
            _audio.SetVolume(handle, 0.0);
            _audio.Play(handle);
            _ = fade.FadeInAsync(handle, 0.0, targetVolume, cue.FadeInSeconds);
        }
        else
        {
            _audio.SetVolume(handle, targetVolume);
            _audio.Play(handle);
        }

        cue.PositionSeconds = 0;
        cue.PlaybackProgress = 0;
        cue.IsPaused = false;
        cue.IsPlaying = true;
        StatusMessage = $"🔊 AUDIO CUE → {cue.Name}";
        return true;
    }

    [RelayCommand]
    private async Task StopShowCueAsync(ShowStageCueItem? cue)
    {
        if (cue is null) return;
        if (cue.Kind == ShowCueKind.Audio)
        {
            await StopShowAudioCueAsync(cue, fadeOut: true);
            return;
        }

        if (ReferenceEquals(ActiveVideoCue, cue))
            await ReturnToKaraokeAsync(useFade: true);
    }

    [RelayCommand]
    private async Task StopAllShowAudioCuesAsync()
    {
        var active = ShowStageCues
            .Where(c => c.Kind == ShowCueKind.Audio && _activeShowAudioHandles.ContainsKey(c.Id))
            .ToArray();
        foreach (var cue in active)
            await StopShowAudioCueAsync(cue, fadeOut: true);
        if (active.Length > 0)
            StatusMessage = $"Đã dừng {active.Length} Audio Show Cue";
    }

    public async Task StopShowAudioCueAsync(ShowStageCueItem cue, bool fadeOut)
    {
        if (!_activeShowAudioHandles.TryGetValue(cue.Id, out var handle))
        {
            cue.ResetPlaybackState();
            return;
        }

        var fade = _services.GetService<IFadeEngine>();
        if (fadeOut && cue.FadeOutSeconds > 0.05 && fade is not null && _audio.IsPlaying(handle))
        {
            await fade.FadeOutAsync(handle, GetEffectiveShowAudioCueVolume(cue), cue.FadeOutSeconds);
        }
        StopShowAudioCueImmediate(cue);
    }

    private void StopShowAudioCueImmediate(ShowStageCueItem cue)
    {
        if (_activeShowAudioHandles.Remove(cue.Id, out var handle))
        {
            _showAudioHandleToCueId.Remove(handle);
            try { _services.GetService<IFadeEngine>()?.CancelFade(handle); } catch { /* ignore */ }
            try { _audio.Stop(handle); } catch { /* ignore */ }
        }
        cue.ResetPlaybackState();
    }

    private void StopAllShowAudioCuesImmediate()
    {
        foreach (var pair in _activeShowAudioHandles.ToArray())
        {
            try { _services.GetService<IFadeEngine>()?.CancelFade(pair.Value); } catch { /* ignore */ }
            try { _audio.Stop(pair.Value); } catch { /* ignore */ }
        }
        _activeShowAudioHandles.Clear();
        _showAudioHandleToCueId.Clear();
        foreach (var cue in ShowStageCues)
        {
            if (cue.Kind == ShowCueKind.Audio)
                cue.ResetPlaybackState();
        }
    }

    private double GetEffectiveShowAudioCueVolume(ShowStageCueItem cue)
    {
        var baseVol = Math.Clamp(cue.Volume * AudioBusVolume, 0, 1);
        return Math.Clamp(baseVol * _showDuckMultiplier, 0, 1);
    }

    public void ApplyShowCueDuckMultiplier(double multiplier)
    {
        _showDuckMultiplier = double.IsFinite(multiplier) ? Math.Clamp(multiplier, 0.05, 1.0) : 1.0;

        if (ActiveProgramSource == ShowProgramSourceKind.LocalVideo && ActiveVideoCue is { } vCue)
            _videoPlayer.SetVolume(Math.Clamp(vCue.Volume * _showDuckMultiplier, 0, 1));

        foreach (var pair in _activeShowAudioHandles)
        {
            var cue = ShowStageCues.FirstOrDefault(c => c.Id == pair.Key);
            if (cue is not null)
                _audio.SetVolume(pair.Value, GetEffectiveShowAudioCueVolume(cue));
        }
    }

    private void AttachShowStageCueTracking(ShowStageCueItem cue)
    {
        cue.PropertyChanged -= OnShowStageCuePropertyChanged;
        cue.PropertyChanged += OnShowStageCuePropertyChanged;
    }

    private void DetachShowStageCueTracking(ShowStageCueItem cue)
        => cue.PropertyChanged -= OnShowStageCuePropertyChanged;

    private void OnShowStageCuePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not ShowStageCueItem cue) return;
        if (e.PropertyName is nameof(ShowStageCueItem.Volume))
        {
            if (ReferenceEquals(ActiveVideoCue, cue) && ActiveProgramSource == ShowProgramSourceKind.LocalVideo)
                _videoPlayer.SetVolume(Math.Clamp(cue.Volume * _showDuckMultiplier, 0, 1));
            else if (_activeShowAudioHandles.TryGetValue(cue.Id, out var handle))
                _audio.SetVolume(handle, GetEffectiveShowAudioCueVolume(cue));
            ScheduleProjectAutoSave();
        }
        else if (e.PropertyName is nameof(ShowStageCueItem.Loop))
        {
            if (ReferenceEquals(ActiveVideoCue, cue) && ActiveProgramSource == ShowProgramSourceKind.LocalVideo)
                _videoPlayer.SetLoop(cue.Loop);
            else if (_activeShowAudioHandles.TryGetValue(cue.Id, out var handle))
                _audio.SetLoop(handle, cue.Loop);
            ScheduleProjectAutoSave();
        }
        else if (e.PropertyName is nameof(ShowStageCueItem.ReturnToKaraokeOnEnd)
                 or nameof(ShowStageCueItem.Name)
                 or nameof(ShowStageCueItem.Category)
                 or nameof(ShowStageCueItem.HotkeyText))
        {
            ScheduleProjectAutoSave();
        }
    }

    private void EnsureShowAudioEngineInitialized()
    {
        if (_audio.CurrentDeviceIndex > 0) return;
        _audio.ConfigureBuffer(Settings.Current.AudioBufferMs);
        _audio.Initialize(Settings.Current.AudioDeviceIndex);
    }

    // ─── Slideshow Deck ───────────────────────────────────────────

    [RelayCommand]
    private void AddSlideFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn ảnh để chạy Slide lên PROGRAM",
            Multiselect = true,
            Filter = "Tệp Hình Ảnh (*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif)|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.gif|Tất cả tệp (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        var count = AddSlideImagesFromPaths(dialog.FileNames);
        StatusMessage = count > 0
            ? $"Đã thêm {count} ảnh vào Slide Deck"
            : "Không có tệp ảnh hợp lệ được chọn";
    }

    [RelayCommand]
    private void AddSlideFolder()
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Chọn thư mục chứa bộ ảnh sự kiện / đám cưới để chạy Slide",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || !Directory.Exists(dialog.SelectedPath))
            return;

        var files = Directory.EnumerateFiles(dialog.SelectedPath)
            .Where(MetadataService.IsImageFormat)
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var count = AddSlideImagesFromPaths(files);
        StatusMessage = count > 0
            ? $"Đã nạp {count} ảnh slide từ thư mục"
            : "Thư mục không chứa ảnh hợp lệ (.jpg, .png, .webp, .bmp, .gif)";
    }

    public int AddSlideImagesFromPaths(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var raw in paths ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw) || !MetadataService.IsImageFormat(raw))
                continue;

            var fullPath = Path.GetFullPath(raw);
            var slide = new ShowSlideItem
            {
                Id = Guid.NewGuid(),
                Title = Path.GetFileNameWithoutExtension(fullPath),
                FilePath = fullPath,
                SortOrder = SlideItems.Count,
                SlideNumber = SlideItems.Count + 1
            };
            slide.Normalize();
            LoadSlideThumbnailSafe(slide);
            SlideItems.Add(slide);
            added++;
        }

        if (added == 0) return 0;
        RenumberSlides();
        OnPropertyChanged(nameof(HasSlideItems));
        OnPropertyChanged(nameof(SlideCountText));
        OnPropertyChanged(nameof(SlideStatusSummaryText));
        ScheduleProjectAutoSave();
        return added;
    }

    [RelayCommand]
    private async Task StartSlideshowAsync()
    {
        if (SlideItems.Count == 0)
        {
            StatusMessage = "Chưa có ảnh nào trong Slide Deck · hãy bấm + ẢNH SLIDE";
            return;
        }

        int targetIdx = CurrentSlideIndex >= 0 && CurrentSlideIndex < SlideItems.Count
            ? CurrentSlideIndex
            : 0;
        await ShowSlideAtIndexAsync(targetIdx, useFade: true);
    }

    [RelayCommand]
    private async Task JumpToSlideAsync(ShowSlideItem? slide)
    {
        if (slide is null) return;
        int idx = SlideItems.IndexOf(slide);
        if (idx >= 0)
            await ShowSlideAtIndexAsync(idx, useFade: false);
    }

    [RelayCommand]
    private async Task NextSlideAsync()
    {
        if (SlideItems.Count == 0) return;
        int nextIdx = ComputeNextSlideIndex();
        if (nextIdx < 0)
        {
            if (SlideSettings.ReturnToKaraokeOnEnd)
                await ReturnToKaraokeAsync(useFade: true);
            else
            {
                IsSlidePaused = true;
                SlideCountdownRemainingSeconds = 0;
                StatusMessage = "Đã chạy hết bộ Slide cuối";
            }
            return;
        }
        await ShowSlideAtIndexAsync(nextIdx, useFade: false);
    }

    [RelayCommand]
    private async Task PrevSlideAsync()
    {
        if (SlideItems.Count == 0) return;
        int current = CurrentSlideIndex >= 0 ? CurrentSlideIndex : 0;
        int prev = (current - 1 + SlideItems.Count) % SlideItems.Count;
        await ShowSlideAtIndexAsync(prev, useFade: false);
    }

    [RelayCommand]
    private void ToggleSlidePause()
    {
        if (!IsSlidePlaying || ActiveProgramSource != ShowProgramSourceKind.Slide)
        {
            _ = StartSlideshowAsync();
            return;
        }

        IsSlidePaused = !IsSlidePaused;
        _lastSlideTickUtc = DateTimeOffset.UtcNow;
        OnPropertyChanged(nameof(SlideStatusSummaryText));
        UpdateActiveProgramTransportDisplay();
        StatusMessage = IsSlidePaused
            ? $"⏸ Tạm dừng chuyển Slide (đang giữ ảnh {CurrentSlideIndex + 1}/{SlideItems.Count})"
            : $"▶ Tiếp tục tự chạy Slide ({CurrentSlideIndex + 1}/{SlideItems.Count})";
    }

    [RelayCommand]
    private void RemoveSlideItem(ShowSlideItem? slide)
    {
        if (slide is null) return;
        var idx = SlideItems.IndexOf(slide);
        if (idx < 0) return;
        bool wasActive = ReferenceEquals(ActiveSlideItem, slide);
        SlideItems.RemoveAt(idx);
        RenumberSlides();

        if (SlideItems.Count == 0)
        {
            CurrentSlideIndex = -1;
            ActiveSlideItem = null;
            if (ActiveProgramSource == ShowProgramSourceKind.Slide)
                _ = ReturnToKaraokeAsync(useFade: false);
        }
        else if (wasActive)
        {
            CurrentSlideIndex = Math.Clamp(idx, 0, SlideItems.Count - 1);
            if (ActiveProgramSource == ShowProgramSourceKind.Slide)
                _ = ShowSlideAtIndexAsync(CurrentSlideIndex, useFade: false);
        }
        else if (idx < CurrentSlideIndex)
        {
            CurrentSlideIndex--;
        }

        OnPropertyChanged(nameof(HasSlideItems));
        OnPropertyChanged(nameof(SlideCountText));
        OnPropertyChanged(nameof(SlideStatusSummaryText));
        ScheduleProjectAutoSave();
    }

    [RelayCommand]
    private void MoveSlideUp(ShowSlideItem? slide) => MoveSlideItem(slide, -1);

    [RelayCommand]
    private void MoveSlideDown(ShowSlideItem? slide) => MoveSlideItem(slide, 1);

    public void MoveSlideItem(ShowSlideItem? slide, int offset)
    {
        if (slide is null) return;
        var idx = SlideItems.IndexOf(slide);
        var next = idx + offset;
        if (idx < 0 || next < 0 || next >= SlideItems.Count) return;

        bool wasActive = ReferenceEquals(ActiveSlideItem, slide);
        SlideItems.Move(idx, next);
        RenumberSlides();
        if (wasActive)
            CurrentSlideIndex = next;
        else if (ActiveSlideItem is not null)
            CurrentSlideIndex = SlideItems.IndexOf(ActiveSlideItem);

        OnPropertyChanged(nameof(SlideStatusSummaryText));
        ScheduleProjectAutoSave();
    }

    [RelayCommand]
    private void ClearSlideItems()
    {
        if (ActiveProgramSource == ShowProgramSourceKind.Slide)
            _ = ReturnToKaraokeAsync(useFade: false);
        SlideItems.Clear();
        _slideRecentHistory.Clear();
        CurrentSlideIndex = -1;
        ActiveSlideItem = null;
        OnPropertyChanged(nameof(HasSlideItems));
        OnPropertyChanged(nameof(SlideCountText));
        OnPropertyChanged(nameof(SlideStatusSummaryText));
        ScheduleProjectAutoSave();
    }

    public async Task<bool> ShowSlideAtIndexAsync(int index, bool useFade = false)
    {
        if (index < 0 || index >= SlideItems.Count) return false;
        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi chạy Slide";
            return false;
        }

        var slide = SlideItems[index];
        if (!slide.FileExists)
        {
            StatusMessage = $"Không tìm thấy ảnh slide: {slide.Title}";
            return false;
        }

        var opVersion = Interlocked.Increment(ref _slideOperationVersion);
        await _showDeckMediaGate.WaitAsync();
        try
        {
            if (opVersion != Volatile.Read(ref _slideOperationVersion))
                return false;

            EnsureOutputWindowReadyForShowMedia();
            ActiveVideoCue?.ResetPlaybackState();
            ActiveVideoCue = null;

            if (useFade)
                await _videoPlayer.FadeProgramMaskAsync(true, 0.25);

            _videoPlayer.SetImageStretchMode(SlideSettings.StretchFill ? Stretch.UniformToFill : Stretch.Uniform);
            bool started = await _videoPlayer.PlayAsync(_slideProgramOwnerId, slide.FilePath, volume: 0, loop: true);
            if (!started)
            {
                if (useFade) _videoPlayer.ClearProgramTransitionMask();
                StatusMessage = $"Không hiển thị được ảnh slide: {slide.Title}";
                return false;
            }

            foreach (var item in SlideItems)
                item.IsActive = ReferenceEquals(item, slide);

            ActiveSlideItem = slide;
            CurrentSlideIndex = index;
            IsSlidePlaying = true;
            ActiveProgramSource = ShowProgramSourceKind.Slide;
            IsKaraokeOutputOn = true;

            _slideDurationSecondsForCurrent = slide.DurationOverrideSeconds > 0
                ? slide.DurationOverrideSeconds
                : SlideSettings.IntervalSeconds;
            SlideCountdownRemainingSeconds = _slideDurationSecondsForCurrent;
            _lastSlideTickUtc = DateTimeOffset.UtcNow;

            if (!_slideRecentHistory.Contains(index))
                _slideRecentHistory.Add(index);
            if (_slideRecentHistory.Count > SlideItems.Count)
                _slideRecentHistory.RemoveAt(0);

            if (useFade)
                await _videoPlayer.FadeProgramMaskAsync(false, 0.25);

            UpdateActiveProgramTransportDisplay();
            RefreshProgramTally();
            StatusMessage = $"🖼 SLIDE {index + 1}/{SlideItems.Count} · {slide.Title}";
            return true;
        }
        finally
        {
            _showDeckMediaGate.Release();
        }
    }

    private int ComputeNextSlideIndex()
    {
        if (SlideItems.Count == 0) return -1;
        if (SlideItems.Count == 1)
            return SlideSettings.Loop ? 0 : -1;

        if (!SlideSettings.Shuffle)
        {
            int next = CurrentSlideIndex + 1;
            if (next >= SlideItems.Count)
                return SlideSettings.Loop ? 0 : -1;
            return next;
        }

        var unseen = Enumerable.Range(0, SlideItems.Count)
            .Where(i => i != CurrentSlideIndex && !_slideRecentHistory.Contains(i))
            .ToList();
        if (unseen.Count == 0)
        {
            if (!SlideSettings.Loop) return -1;
            _slideRecentHistory.Clear();
            unseen = Enumerable.Range(0, SlideItems.Count).Where(i => i != CurrentSlideIndex).ToList();
        }
        return unseen[_slideShuffleRandom.Next(unseen.Count)];
    }

    private void RenumberSlides()
    {
        for (int i = 0; i < SlideItems.Count; i++)
        {
            SlideItems[i].SortOrder = i;
            SlideItems[i].SlideNumber = i + 1;
        }
    }

    private static void LoadSlideThumbnailSafe(ShowSlideItem slide)
    {
        if (Application.Current is null || string.IsNullOrWhiteSpace(slide.FilePath) || !File.Exists(slide.FilePath))
            return;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 180;
            bmp.UriSource = new Uri(slide.FilePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            slide.Thumbnail = bmp;
        }
        catch { /* corrupt or unsupported image codec */ }
    }

    // ─── Return to Karaoke & Handoff ──────────────────────────────

    [RelayCommand]
    private Task ReturnToKaraokeCommandAsync() => ReturnToKaraokeAsync(useFade: true);

    public async Task ReturnToKaraokeAsync(bool useFade = false)
    {
        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi quay về Karaoke";
            return;
        }

        await _showDeckMediaGate.WaitAsync();
        try
        {
            if (useFade)
                await _videoPlayer.FadeProgramMaskAsync(true, 0.22);

            StopSlideshowInternal(clearActiveSource: false);
            ActiveVideoCue?.ResetPlaybackState();
            ActiveVideoCue = null;

            _videoPlayer.ShowKaraokeProgram(autoResumeMedia: false);
            ActiveProgramSource = ShowProgramSourceKind.Karaoke;

            if (useFade)
                await _videoPlayer.FadeProgramMaskAsync(false, 0.22);

            UpdateActiveProgramTransportDisplay();
            RefreshProgramTally();
            StatusMessage = "↩ Đã trả màn PROGRAM về Karaoke";
        }
        finally
        {
            _showDeckMediaGate.Release();
        }
    }

    private void StopSlideshowInternal(bool clearActiveSource)
    {
        Interlocked.Increment(ref _slideOperationVersion);
        IsSlidePlaying = false;
        IsSlidePaused = false;
        SlideCountdownRemainingSeconds = 0;
        ActiveSlideItem = null;
        CurrentSlideIndex = -1;
        foreach (var item in SlideItems)
            item.IsActive = false;
        if (clearActiveSource && ActiveProgramSource == ShowProgramSourceKind.Slide)
            ActiveProgramSource = ShowProgramSourceKind.Karaoke;
    }

    private void EnsureOutputWindowReadyForShowMedia()
    {
        if (!_videoPlayer.IsOutputArmed)
            _videoPlayer.SetPreviewOnlyOutput();
        _videoPlayer.EnsureOutputArmed();
    }

    // ─── Ticker & End Events ──────────────────────────────────────

    private void OnShowDeckTicker(object? sender, EventArgs e)
    {
        if (_disposed) return;

        // 1. Update active Video Cue live progress
        if (ActiveProgramSource == ShowProgramSourceKind.LocalVideo && ActiveVideoCue is { } videoCue)
        {
            var pos = Math.Max(0, _videoPlayer.GetPosition());
            var dur = Math.Max(videoCue.DurationSeconds, _videoPlayer.GetDuration());
            videoCue.UpdatePlaybackProgress(pos, dur);
            UpdateActiveProgramTransportDisplay();
        }

        // 2. Update all active Audio Show Cues live countdowns
        foreach (var pair in _activeShowAudioHandles.ToArray())
        {
            var cue = ShowStageCues.FirstOrDefault(c => c.Id == pair.Key);
            if (cue is null) continue;
            var pos = Math.Max(0, _audio.GetPosition(pair.Value));
            var dur = Math.Max(cue.DurationSeconds, _audio.GetDuration(pair.Value));
            cue.UpdatePlaybackProgress(pos, dur);
        }

        // 3. Advance Slide Deck countdown when AutoAdvance is active
        var now = DateTimeOffset.UtcNow;
        var dt = Math.Clamp((now - _lastSlideTickUtc).TotalSeconds, 0, 1.0);
        _lastSlideTickUtc = now;

        if (ActiveProgramSource == ShowProgramSourceKind.Slide
            && IsSlidePlaying
            && !IsSlidePaused
            && SlideSettings.AutoAdvance
            && _slideDurationSecondsForCurrent > 0)
        {
            SlideCountdownRemainingSeconds = Math.Max(0, SlideCountdownRemainingSeconds - dt);
            UpdateActiveProgramTransportDisplay();
            if (SlideCountdownRemainingSeconds <= 0.01)
            {
                SlideCountdownRemainingSeconds = _slideDurationSecondsForCurrent;
                _ = NextSlideAsync();
            }
        }
    }

    private void OnShowPlayerMediaEnded(object? sender, Guid ownerId)
    {
        void Handle()
        {
            var cue = ActiveVideoCue;
            if (cue is null || cue.Id != ownerId) return;
            if (cue.Loop) return;

            cue.ResetPlaybackState();
            if (cue.ReturnToKaraokeOnEnd)
            {
                _ = ReturnToKaraokeAsync(useFade: true);
            }
            else
            {
                StatusMessage = $"Video đã phát hết · {cue.Name} (giữ khung hình cuối trên PROGRAM)";
                UpdateActiveProgramTransportDisplay();
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(Handle);
        else
            Handle();
    }

    private void OnShowAudioChannelEnded(object? sender, int handle)
    {
        if (!_showAudioHandleToCueId.TryGetValue(handle, out var cueId))
            return;

        void Handle()
        {
            _showAudioHandleToCueId.Remove(handle);
            if (_activeShowAudioHandles.TryGetValue(cueId, out var current) && current == handle)
                _activeShowAudioHandles.Remove(cueId);
            var cue = ShowStageCues.FirstOrDefault(c => c.Id == cueId);
            cue?.ResetPlaybackState();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
            dispatcher.BeginInvoke(Handle);
        else
            Handle();
    }

    private void UpdateActiveProgramTransportDisplay()
    {
        switch (ActiveProgramSource)
        {
            case ShowProgramSourceKind.LocalVideo when ActiveVideoCue is { } v:
                var vDur = Math.Max(0, v.DurationSeconds);
                var vPos = vDur > 0 ? Math.Clamp(v.PositionSeconds, 0, vDur) : 0;
                ProgramActiveTitle = v.Name;
                ProgramMediaDurationSeconds = vDur > 0 ? vDur : 1;
                ProgramMediaPositionSeconds = vPos;
                ProgramMediaElapsedDisplay = ShowStageCueItem.FormatCompactTime(vPos);
                ProgramMediaDurationDisplay = vDur > 0 ? ShowStageCueItem.FormatCompactTime(vDur) : "--:--";
                ProgramCountdownBadgeText = vDur > 0
                    ? $"🎬 VIDEO · -{ShowStageCueItem.FormatCompactTime(Math.Max(0, vDur - vPos))}"
                    : "🎬 VIDEO";
                break;

            case ShowProgramSourceKind.Slide when ActiveSlideItem is { } s:
                var totalSlide = Math.Max(1, _slideDurationSecondsForCurrent);
                var elapsedSlide = Math.Clamp(totalSlide - SlideCountdownRemainingSeconds, 0, totalSlide);
                ProgramActiveTitle = $"Slide {CurrentSlideIndex + 1}/{SlideItems.Count} · {s.Title}";
                ProgramMediaDurationSeconds = totalSlide;
                ProgramMediaPositionSeconds = elapsedSlide;
                ProgramMediaElapsedDisplay = ShowStageCueItem.FormatCompactTime(elapsedSlide);
                ProgramMediaDurationDisplay = ShowStageCueItem.FormatCompactTime(totalSlide);
                ProgramCountdownBadgeText = SlideSettings.AutoAdvance && !IsSlidePaused
                    ? $"🖼 SLIDE {CurrentSlideIndex + 1}/{SlideItems.Count} · -{Math.Max(0, (int)Math.Ceiling(SlideCountdownRemainingSeconds))}s"
                    : $"🖼 SLIDE {CurrentSlideIndex + 1}/{SlideItems.Count}";
                break;

            default:
                ProgramActiveTitle = string.IsNullOrWhiteSpace(KaraokeNowTitle) ? "KARAOKE" : KaraokeNowTitle;
                ProgramCountdownBadgeText = string.Empty;
                break;
        }
    }

    // ─── .7zyx Sync ───────────────────────────────────────────────

    private void SyncShowDeckToProject()
    {
        _project.Current.ShowStageCues = ShowStageCues
            .Select(c => c.Clone())
            .ToList();
        _project.Current.SlideItems = SlideItems
            .Select(s => s.Clone())
            .ToList();
        _project.Current.SlideSettings = SlideSettings.Clone();
    }

    private void LoadShowDeckFromProject(ProjectModel project)
    {
        StopAllShowAudioCuesImmediate();
        StopSlideshowInternal(clearActiveSource: true);
        ActiveVideoCue = null;

        foreach (var oldCue in ShowStageCues)
            DetachShowStageCueTracking(oldCue);
        ShowStageCues.Clear();
        if (project.ShowStageCues is not null)
        {
            foreach (var cue in project.ShowStageCues.OrderBy(c => c.SortOrder))
            {
                if (cue is null) continue;
                var clone = cue.Clone();
                clone.Normalize();
                AttachShowStageCueTracking(clone);
                ShowStageCues.Add(clone);
            }
        }
        RenumberShowCues();
        RebuildFilteredShowCues();

        SlideItems.Clear();
        if (project.SlideItems is not null)
        {
            foreach (var slide in project.SlideItems.OrderBy(s => s.SortOrder))
            {
                if (slide is null) continue;
                var clone = slide.Clone();
                clone.Normalize();
                LoadSlideThumbnailSafe(clone);
                SlideItems.Add(clone);
            }
        }
        RenumberSlides();

        SlideSettings.PropertyChanged -= OnSlideSettingsPropertyChanged;
        SlideSettings = (project.SlideSettings ?? new ShowSlideDeckSettings()).Clone();
        SlideSettings.PropertyChanged += OnSlideSettingsPropertyChanged;
        _videoPlayer.SetImageStretchMode(SlideSettings.StretchFill ? Stretch.UniformToFill : Stretch.Uniform);

        OnPropertyChanged(nameof(HasShowStageCues));
        OnPropertyChanged(nameof(ShowStageCueCountText));
        OnPropertyChanged(nameof(HasSlideItems));
        OnPropertyChanged(nameof(SlideCountText));
        OnPropertyChanged(nameof(SlideStatusSummaryText));

        _ = PopulateMissingShowCueDurationsAsync();
    }
}
