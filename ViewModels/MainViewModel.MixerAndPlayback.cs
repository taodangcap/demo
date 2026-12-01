using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using System.Collections.ObjectModel;

namespace ShowCuePlayer.ViewModels;

public sealed partial class MainViewModel
{
    // ─── Mixer Preview/Program & Live Cue Playback ────────────────
    public ObservableCollection<CueCardViewModel> MixerInputs { get; } = new();
    public IReadOnlyList<int> MixerTransitionDurations { get; } = new[] { 100, 250, 500, 1000 };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShowWorkspace))]
    [NotifyPropertyChangedFor(nameof(IsMixerWorkspace))]
    private WorkspaceMode _activeWorkspace = WorkspaceMode.Show;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MixerPreviewTitle))]
    private CueCardViewModel? _mixerPreviewInput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MixerPreviewTitle))]
    private bool _isMixerKaraokePreview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MixerProgramTitle))]
    private bool _isMixerKaraokeProgram;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MixerProgramTitle))]
    private CueCardViewModel? _mixerProgramInput;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MixerProgramTitle))]
    private bool _isMixerFadeToBlack;

    [ObservableProperty] private int _mixerTransitionDurationMs = 250;
    [ObservableProperty] private bool _isMixerProgramMuted;

    public bool IsShowWorkspace => ActiveWorkspace == WorkspaceMode.Show;
    public bool IsMixerWorkspace => ActiveWorkspace == WorkspaceMode.Mixer;

    public string MixerPreviewTitle => IsMixerKaraokePreview
        ? $"Karaoke · {(string.IsNullOrWhiteSpace(KaraokeNowTitle) ? "Ready" : KaraokeNowTitle)}"
        : MixerPreviewInput?.Title ?? "No input";

    public string MixerProgramTitle
    {
        get
        {
            if (!_videoPlayer.IsOutputArmed) return "OUTPUT OFF";
            if (IsMixerFadeToBlack) return "FADE TO BLACK";
            if (_videoPlayer.IsBlackout) return "BLACKOUT";
            if (_videoPlayer.IsSafeScene) return "SAFE SCENE";
            if (_videoPlayer.ActiveTestPattern is LedTestPattern pattern) return $"TEST · {pattern}";
            if (_videoPlayer.IsFrozen) return $"FREEZE · {(IsMixerKaraokeProgram ? "Karaoke" : MixerProgramInput?.Title ?? "Program")}";
            if (_videoPlayer.IsStandby) return "STANDBY";
            if (IsMixerKaraokeProgram) return $"KARAOKE · {KaraokeNowTitle}";
            return MixerProgramInput?.Title ?? "PROGRAM READY";
        }
    }

    [RelayCommand]
    private void ShowWorkspace() => ActiveWorkspace = WorkspaceMode.Show;

    [RelayCommand]
    private void MixerWorkspace() => ActiveWorkspace = WorkspaceMode.Mixer;

    partial void OnActiveWorkspaceChanged(WorkspaceMode value)
    {
        if (value == WorkspaceMode.Mixer)
            EnsureMixerInputThumbnails();
    }

    [RelayCommand]
    private void SelectMixerPreview(CueCardViewModel? input)
    {
        if (input is null || !MixerInputs.Contains(input)) return;
        IsMixerKaraokePreview = false;
        MixerPreviewInput = input;
        StatusMessage = $"MIXER PREVIEW · {input.Title}";
    }

    [RelayCommand]
    private void SelectMixerKaraokePreview()
    {
        EnsureKaraokeTab(select: false);
        EnsureKaraokeSessionId();
        RebuildKaraokeUrls();
        MixerPreviewInput = null;
        IsMixerKaraokePreview = true;
        OnPropertyChanged(nameof(MixerPreviewTitle));
        StatusMessage = $"MIXER PREVIEW · Karaoke · session {KaraokeSessionId}";
    }

    [RelayCommand]
    private void RemoveMixerInput(CueCardViewModel? input)
    {
        if (input is null || !MixerInputs.Contains(input)) return;
        RemoveCue(input);
    }

    [RelayCommand]
    private void MoveMixerInputUp(CueCardViewModel? input) => MoveMixerInput(input, -1);

    [RelayCommand]
    private void MoveMixerInputDown(CueCardViewModel? input) => MoveMixerInput(input, 1);

    private void MoveMixerInput(CueCardViewModel? input, int offset)
    {
        if (GuardIfLocked("sắp xếp nguồn") || input is null || SelectedPlaylist is null) return;
        var oldIndex = SelectedPlaylist.Cues.IndexOf(input);
        var newIndex = oldIndex + offset;
        if (oldIndex < 0 || newIndex < 0 || newIndex >= SelectedPlaylist.Cues.Count) return;

        SelectedPlaylist.Cues.Move(oldIndex, newIndex);
        for (var i = 0; i < SelectedPlaylist.Cues.Count; i++)
            SelectedPlaylist.Cues[i].Model.SortOrder = i;
        RefreshFilter();
        MixerPreviewInput = input;
        StatusMessage = $"Đã sắp xếp nguồn: {input.Title}";
    }

    [RelayCommand]
    private void OpenMixerInputSettings(CueCardViewModel? input)
    {
        if (GuardIfLocked("mở thuộc tính nguồn") || input is null) return;
        var window = new Views.CueSettingsWindow
        {
            DataContext = new CueSettingsViewModel(input),
            Owner = Application.Current.MainWindow
        };
        window.ShowDialog();
    }

    partial void OnMixerPreviewInputChanged(CueCardViewModel? oldValue, CueCardViewModel? newValue)
    {
        oldValue?.SetMixerPreviewState(false);
        newValue?.SetMixerPreviewState(true);
    }

    partial void OnKaraokeNowTitleChanged(string value)
    {
        OnPropertyChanged(nameof(MixerPreviewTitle));
        OnPropertyChanged(nameof(MixerProgramTitle));
    }

    partial void OnMixerProgramInputChanged(CueCardViewModel? oldValue, CueCardViewModel? newValue)
    {
        oldValue?.SetMixerProgramState(false);
        newValue?.SetMixerProgramState(true);
        oldValue?.CancelMixerProgramSeek();
        if (ReferenceEquals(_mixerSeekingProgram, oldValue))
            _mixerSeekingProgram = null;
        if (ReferenceEquals(_mixerVolumeProgram, oldValue))
            _mixerVolumeProgram = null;
    }

    [RelayCommand]
    private async Task MixerCutAsync()
        => await ExecuteMixerCutAsync("CUT", swapPreviewAndProgram: false);

    [RelayCommand]
    private async Task MixerSwapAsync()
        => await ExecuteMixerCutAsync("SWAP", swapPreviewAndProgram: true);

    private async Task ExecuteMixerCutAsync(string transition, bool swapPreviewAndProgram)
    {
        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = $"MIXER {transition} blocked · OUTPUT FROZEN";
            return;
        }
        if (IsMixerKaraokePreview)
        {
            MixerKaraokeTakeRequested?.Invoke(transition);
            StatusMessage = $"MIXER {transition} → Karaoke";
            return;
        }
        var target = MixerPreviewInput;
        if (target is null)
        {
            StatusMessage = $"MIXER {transition} · no Preview input";
            return;
        }
        if (!await _mixerTakeGate.WaitAsync(0))
        {
            StatusMessage = "MIXER take already in progress";
            return;
        }
        var previousProgram = _videoPlayer.ActiveOwnerId is Guid ownerId
            ? Playlists.SelectMany(playlist => playlist.Cues)
                .FirstOrDefault(cue => cue.Model.Id == ownerId)
            : null;
        var takeVersion = Interlocked.Increment(ref _mixerTakeVersion);
        _mixerTakeTargetId = target.Model.Id;
        try
        {
            bool started = await StartMixerProgramAsync(transition, takeVersion, target);
            if (started && swapPreviewAndProgram && IsMixerTakeCurrent(takeVersion)
                && previousProgram is not null && !ReferenceEquals(previousProgram, target)
                && MixerInputs.Contains(previousProgram))
            {
                MixerPreviewInput = previousProgram;
                StatusMessage = $"MIXER SWAP · PVW {previousProgram.Title} · PGM {target.Title}";
            }
        }
        finally
        {
            if (_mixerTakeTargetId == target.Model.Id)
                _mixerTakeTargetId = null;
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private async Task MixerFadeAsync()
    {
        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = "MIXER FADE blocked · OUTPUT FROZEN";
            return;
        }
        if (IsMixerKaraokePreview)
        {
            MixerKaraokeTakeRequested?.Invoke("FADE");
            StatusMessage = "MIXER FADE → Karaoke";
            return;
        }
        var target = MixerPreviewInput;
        if (target is null)
        {
            StatusMessage = "MIXER FADE · no Preview input";
            return;
        }
        if (!await _mixerTakeGate.WaitAsync(0))
        {
            StatusMessage = "MIXER take already in progress";
            return;
        }
        var takeVersion = Interlocked.Increment(ref _mixerTakeVersion);
        _mixerTakeTargetId = target.Model.Id;
        double transitionPhaseSeconds = Math.Clamp(MixerTransitionDurationMs, 100, 2000) / 2000d;

        try
        {
            if (!await _videoPlayer.FadeProgramMaskAsync(true, transitionPhaseSeconds))
            {
                if (IsMixerTakeCurrent(takeVersion))
                    StatusMessage = "MIXER FADE blocked · OUTPUT unavailable";
                return;
            }
            await StartMixerProgramAsync("FADE", takeVersion, target);
        }
        catch
        {
            if (IsMixerTakeCurrent(takeVersion))
                StatusMessage = "MIXER FADE failed";
        }
        finally
        {
            if (IsMixerFadeToBlack)
            {
                _videoPlayer.ClearProgramTransitionMask();
            }
            else if (!await _videoPlayer.FadeProgramMaskAsync(false, transitionPhaseSeconds))
            {
                _videoPlayer.ClearProgramTransitionMask();
            }
            if (_mixerTakeTargetId == target.Model.Id)
                _mixerTakeTargetId = null;
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private async Task MixerToggleProgramPauseAsync()
    {
        var requestedProgram = GetActiveMixerProgram("PAUSE / RESUME");
        if (requestedProgram is null) return;
        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram))
            {
                StatusMessage = "MIXER PAUSE / RESUME cancelled - Program changed";
                return;
            }
            var program = GetActiveMixerProgram("PAUSE / RESUME");
            if (program is null) return;
            await program.TogglePlayPauseCommand.ExecuteAsync(null);
            StatusMessage = program.IsPaused
                ? $"MIXER PROGRAM paused · {program.Title}"
                : $"MIXER PROGRAM playing · {program.Title}";
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private async Task MixerRestartProgramAsync()
    {
        var requestedProgram = GetActiveMixerProgram("RESTART");
        if (requestedProgram is null) return;
        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram))
            {
                StatusMessage = "MIXER RESTART cancelled - Program changed";
                return;
            }
            var program = GetActiveMixerProgram("RESTART");
            if (program is null) return;
            bool restarted = program.RestartOnMixerProgram();
            StatusMessage = restarted
                ? $"MIXER PROGRAM restarted · {program.Title}"
                : $"MIXER RESTART failed · {program.Title}";
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private async Task MixerToggleProgramLoopAsync()
    {
        var requestedProgram = GetActiveMixerProgram("LOOP");
        if (requestedProgram is null) return;
        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram))
            {
                StatusMessage = "MIXER LOOP cancelled - Program changed";
                return;
            }
            var program = GetActiveMixerProgram("LOOP");
            if (program is null) return;
            program.ToggleLoopCommand.Execute(null);
            StatusMessage = program.IsMixerLoopEnabled
                ? $"MIXER LOOP ON · {program.Title}"
                : $"MIXER LOOP OFF · {program.Title}";
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private void MixerBeginProgramSeek()
    {
        CancelMixerProgramSeek();
        if (_mixerTakeGate.CurrentCount == 0) return;
        var program = GetActiveMixerProgram("SEEK");
        if (program is null) return;
        _mixerSeekingProgram = program;
        program.BeginMixerProgramSeek();
    }

    public void CancelMixerProgramSeek()
    {
        var program = _mixerSeekingProgram;
        _mixerSeekingProgram = null;
        program?.CancelMixerProgramSeek();
    }

    public async Task<bool> SeekMixerProgramAsync(double normalizedPosition)
    {
        var requestedProgram = _mixerSeekingProgram;
        _mixerSeekingProgram = null;
        if (requestedProgram is null) return false;

        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram))
                return false;
            var program = GetActiveMixerProgram("SEEK");
            return program is not null && program.SeekOnMixerProgram(normalizedPosition);
        }
        finally
        {
            requestedProgram.CancelMixerProgramSeek();
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private async Task MixerSkipBackwardAsync() => await MixerSkipProgramAsync(-5);

    [RelayCommand]
    private async Task MixerSkipForwardAsync() => await MixerSkipProgramAsync(5);

    private async Task MixerSkipProgramAsync(double seconds)
    {
        var requestedProgram = GetActiveMixerProgram("SKIP");
        if (requestedProgram is null) return;
        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram))
            {
                StatusMessage = "MIXER SKIP cancelled - Program changed";
                return;
            }
            var program = GetActiveMixerProgram("SKIP");
            if (program is null) return;
            if (program.SkipOnMixerProgram(seconds))
                StatusMessage = $"MIXER SKIP {(seconds < 0 ? "-" : "+")}{Math.Abs(seconds):0}s - {program.Title}";
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private async Task MixerToggleProgramMuteAsync()
    {
        var requestedProgram = GetActiveMixerProgram("MUTE");
        if (requestedProgram is null) return;
        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram))
            {
                StatusMessage = "MIXER MUTE cancelled - Program changed";
                return;
            }
            if (GetActiveMixerProgram("MUTE") is null) return;
            _videoPlayer.SetMuted(!_videoPlayer.IsMuted);
            IsMixerProgramMuted = _videoPlayer.IsMuted;
            StatusMessage = IsMixerProgramMuted
                ? $"MIXER PROGRAM muted - {requestedProgram.Title}"
                : $"MIXER PROGRAM audio on - {requestedProgram.Title}";
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    public async Task<bool> SetMixerProgramVolumeAsync(double volume)
    {
        var requestedProgram = _mixerVolumeProgram;
        _mixerVolumeProgram = null;
        if (requestedProgram is null) return false;
        await _mixerTakeGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(MixerProgramInput, requestedProgram)
                || GetActiveMixerProgram("VOLUME") is null)
                return false;
            requestedProgram.Volume = Math.Clamp(volume, 0, 1);
            return true;
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    public void BeginMixerProgramVolumeEdit()
    {
        CancelMixerProgramVolumeEdit();
        if (_mixerTakeGate.CurrentCount == 0) return;
        _mixerVolumeProgram = GetActiveMixerProgram("VOLUME");
    }

    public void CancelMixerProgramVolumeEdit()
        => _mixerVolumeProgram = null;

    [RelayCommand]
    private async Task MixerToggleFadeToBlackAsync()
    {
        bool toBlack = !IsMixerFadeToBlack;
        if (_videoPlayer.IsFrozen)
        {
            _videoPlayer.SetBlackout(toBlack);
            IsMixerFadeToBlack = toBlack;
            IsLedBlackout = _videoPlayer.IsBlackout;
            StatusMessage = toBlack
                ? "MIXER FTB · instant while OUTPUT FROZEN"
                : "MIXER FTB released · OUTPUT remains FROZEN";
            return;
        }

        if (toBlack && !await _mixerTakeGate.WaitAsync(0))
        {
            _videoPlayer.SetBlackout(true);
            IsMixerFadeToBlack = true;
            IsLedBlackout = _videoPlayer.IsBlackout;
            StatusMessage = "MIXER FTB · instant while TAKE completes behind black";
            return;
        }
        if (!toBlack)
            await _mixerTakeGate.WaitAsync();
        try
        {
            if (toBlack)
            {
                await _videoPlayer.FadeProgramMaskAsync(true, 0.35);
                _videoPlayer.SetBlackout(true);
                IsMixerFadeToBlack = true;
                IsLedBlackout = _videoPlayer.IsBlackout;
                _videoPlayer.ClearProgramTransitionMask();
                StatusMessage = "MIXER FTB · Program faded to black";
            }
            else
            {
                await _videoPlayer.FadeProgramMaskAsync(true, 0);
                _videoPlayer.SetBlackout(false);
                IsMixerFadeToBlack = false;
                IsLedBlackout = _videoPlayer.IsBlackout;
                if (!await _videoPlayer.FadeProgramMaskAsync(false, 0.35))
                    _videoPlayer.ClearProgramTransitionMask();
                StatusMessage = "MIXER FTB released";
            }
        }
        catch
        {
            _videoPlayer.ClearProgramTransitionMask();
            StatusMessage = "MIXER FTB failed";
        }
        finally
        {
            _mixerTakeGate.Release();
        }
    }

    private CueCardViewModel? GetActiveMixerProgram(string action)
    {
        var program = MixerProgramInput;
        if (!_videoPlayer.IsOutputArmed || program is null
            || _videoPlayer.ActiveOwnerId != program.Model.Id)
        {
            StatusMessage = $"MIXER {action} · no active Program";
            return null;
        }
        if (_videoPlayer.IsFrozen)
        {
            StatusMessage = $"MIXER {action} blocked · OUTPUT FROZEN";
            return null;
        }
        return program;
    }

    private async Task<bool> StartMixerProgramAsync(
        string transition,
        long takeVersion,
        CueCardViewModel target)
    {
        if (!IsMixerTakeCurrent(takeVersion)) return false;

        var previousOwnerId = _videoPlayer.ActiveOwnerId;
        var previous = previousOwnerId is Guid ownerId
            ? Playlists.SelectMany(playlist => playlist.Cues)
                .FirstOrDefault(cue => cue.Model.Id == ownerId)
            : null;
        double previousPosition = previous is not null ? _videoPlayer.GetPosition() : 0;

        if (!await target.PreparePlaybackAsync())
        {
            if (IsMixerTakeCurrent(takeVersion))
                StatusMessage = $"MIXER {transition} failed · {target.Title}";
            return false;
        }
        if (!IsMixerTakeCurrent(takeVersion)) return false;

        bool started = await StartPreparedMixerCueAsync(target);
        if (!IsMixerTakeCurrent(takeVersion)) return false;
        if (!started)
        {
            bool restored = false;
            if (previous is not null && !ReferenceEquals(previous, target) && !_videoPlayer.IsFrozen)
            {
                bool preparedPrevious = await previous.PreparePlaybackAsync();
                if (!IsMixerTakeCurrent(takeVersion)) return false;

                if (preparedPrevious)
                {
                    restored = await StartPreparedMixerCueAsync(previous);
                    if (!IsMixerTakeCurrent(takeVersion)) return false;
                }

                if (restored && previousPosition > 0.01)
                {
                    if (!IsMixerTakeCurrent(takeVersion)) return false;
                    _videoPlayer.Seek(previousPosition);
                    if (!IsMixerTakeCurrent(takeVersion)) return false;
                }
            }

            if (!IsMixerTakeCurrent(takeVersion)) return false;
            if (restored)
            {
                MixerProgramInput = previous;
                StatusMessage = $"MIXER {transition} failed · restored {previous!.Title}";
            }
            else if (!_videoPlayer.IsFrozen && !_videoPlayer.IsSafeScene &&
                     _videoPlayer.ActiveTestPattern is null)
            {
                _videoPlayer.ShowSafeScene(Settings.Current.EmergencySafeSceneImagePath);
                IsSafeScene = _videoPlayer.IsSafeScene;
                StatusMessage = $"MIXER {transition} failed · SAFE SCENE";
            }
            else
            {
                StatusMessage = $"MIXER {transition} failed · {target.Title}";
            }
            return false;
        }

        foreach (var other in Playlists.SelectMany(playlist => playlist.Cues)
                     .Where(cue => !ReferenceEquals(cue, target)
                         && (cue.IsPlaying || cue.IsPaused)).ToArray())
            other.MarkReplacedOnMixerProgram();

        MixerProgramInput = target;
        IsMixerKaraokeProgram = false;
        if (IsKaraokeOutputOn)
            SetKaraokeOutputOn(false);
        StatusMessage = $"MIXER {transition} → {target.Title}";
        return true;
    }

    public void SetMixerKaraokeProgramActive(bool active)
    {
        IsMixerKaraokeProgram = active;
        if (active)
        {
            foreach (var cue in Playlists.SelectMany(playlist => playlist.Cues)
                         .Where(cue => cue.IsPlaying || cue.IsPaused).ToArray())
                cue.MarkReplacedOnMixerProgram();
            MixerProgramInput = null;
            IsOutputPlaying = true;
        }
        OnPropertyChanged(nameof(MixerProgramTitle));
    }

    private bool IsMixerTakeCurrent(long takeVersion)
        => Volatile.Read(ref _mixerTakeVersion) == takeVersion && !_videoPlayer.IsFrozen;

    private async Task<bool> StartPreparedMixerCueAsync(CueCardViewModel cue)
    {
        _mixerStartingCueId = cue.Model.Id;
        try
        {
            return await cue.StartPreparedOnMixerProgramAsync();
        }
        finally
        {
            if (_mixerStartingCueId == cue.Model.Id)
                _mixerStartingCueId = null;
        }
    }

    private void InvalidateMixerTake()
    {
        Interlocked.Increment(ref _mixerTakeVersion);
        _videoPlayer.CancelPendingProgramStart();
    }

    public void CancelMixerTakeForExternalProgramChange()
        => InvalidateMixerTake();

    private void RefreshMixerInputs()
    {
        var inputs = (SelectedPlaylist?.Cues ?? Enumerable.Empty<CueCardViewModel>())
            .Where(cue => !string.IsNullOrWhiteSpace(cue.Model.FilePath)
                && File.Exists(cue.Model.FilePath))
            .ToList();
        if (MixerInputs.SequenceEqual(inputs))
        {
            if (IsMixerWorkspace) EnsureMixerInputThumbnails();
            return;
        }

        MixerInputs.Clear();
        foreach (var input in inputs)
            MixerInputs.Add(input);

        MixerPreviewInput ??= MixerInputs.FirstOrDefault();
        if (IsMixerWorkspace) EnsureMixerInputThumbnails();
    }

    private void EnsureMixerInputThumbnails()
    {
        foreach (var input in MixerInputs)
            input.EnsureMixerThumbnailLoaded();
    }

    // ─── Live GO / NEXT / PREV / số 1–9 ───────────────────────────

    /// <summary>Đưa một cue vào trạng thái chờ. GO luôn ưu tiên cue này.</summary>
    [RelayCommand]
    private void SelectCue(CueCardViewModel? cue)
    {
        if (cue is null || SelectedPlaylist is null || !SelectedPlaylist.Cues.Contains(cue))
            return;

        SelectedCue = cue;
        if (string.IsNullOrWhiteSpace(cue.Model.FilePath))
            StatusMessage = $"Cue chờ: {cue.Title} · chưa gán file";
        else if (cue.IsMediaMissing)
            StatusMessage = $"Cue chờ: {cue.Title} · ⚠ thiếu file";
        else
            StatusMessage = $"Cue chờ: {cue.Title} · nhấn Space để GO";
        RefreshNowNextBar();
    }

    partial void OnSelectedCueChanged(CueCardViewModel? oldValue, CueCardViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
        {
            newValue.IsSelected = true;
            _ = PrepareStandbyCueAsync(newValue);
        }
    }

    private async Task PrepareStandbyCueAsync(CueCardViewModel cue)
    {
        try
        {
            bool ready = await cue.PreparePlaybackAsync();
            if (!ready && ReferenceEquals(SelectedCue, cue))
                StatusMessage = $"Cue chờ '{cue.Title}' không load được";
        }
        catch
        {
            if (ReferenceEquals(SelectedCue, cue))
                StatusMessage = $"Cue chờ '{cue.Title}' không load được";
        }
    }

    /// <summary>Space / GO: phát cue chờ; nếu chưa chọn thì dùng cue hợp lệ đầu tiên.</summary>
    [RelayCommand]
    private async Task GoAsync()
    {
        if (SelectedPlaylist is null) return;

        if (SelectedPlaylist.IsKaraoke)
        {
            if (RejectKaraokeSourceChangeWhileFrozen()) return;

            ApplyKaraokeSession();
            KaraokeToggleOutputRequested?.Invoke(this, EventArgs.Empty);
            StatusMessage = "GO · Karaoke output";
            return;
        }

        var current = SelectedPlaylist.Cues.FirstOrDefault(c => c.IsPlaying || c.IsPaused);
        var target = ResolveStandbyCue(SelectedPlaylist, current);

        if (current is not null && ReferenceEquals(target, current))
        {
            if (current.IsPaused)
            {
                await current.PlayCommand.ExecuteAsync(null);
                if (!current.IsPlaying)
                {
                    StatusMessage = $"Không thể GO · '{current.Title}' không tiếp tục được";
                    return;
                }
                ClearTestPatternAfterLiveStart();
                StatusMessage = $"GO · tiếp tục: {current.Title}";
                return;
            }

            target = FindNextPlayableInPlaylist(SelectedPlaylist, current);
        }

        if (target is null)
        {
            StatusMessage = current is null
                ? "GO · tab chưa có media"
                : "GO · đã hết playlist";
            return;
        }
        if (target.IsMediaMissing)
        {
            StatusMessage = $"Không thể GO · cue '{target.Title}' đang thiếu file";
            return;
        }

        await TransitionToCueAsync(current, target, "GO");
    }

    [RelayCommand]
    private async Task GoNextAsync()
    {
        if (SelectedPlaylist is null || SelectedPlaylist.IsKaraoke)
        {
            StatusMessage = "NEXT · chọn tab audio/video";
            return;
        }

        var current = SelectedPlaylist.Cues.FirstOrDefault(c => c.IsPlaying || c.IsPaused);
        CueCardViewModel? next = current is not null
            ? FindNextPlayableInPlaylist(SelectedPlaylist, current)
            : ResolveStandbyCue(SelectedPlaylist, null);

        if (next is null)
        {
            StatusMessage = "NEXT · hết playlist";
            return;
        }

        await TransitionToCueAsync(current, next, "NEXT");
    }

    [RelayCommand]
    private async Task GoPreviousAsync()
    {
        if (SelectedPlaylist is null || SelectedPlaylist.IsKaraoke)
        {
            StatusMessage = "PREV · chọn tab audio/video";
            return;
        }

        var current = SelectedPlaylist.Cues.FirstOrDefault(c => c.IsPlaying || c.IsPaused);
        if (current is null)
        {
            CueCardViewModel? target = null;
            if (SelectedCue is not null && SelectedPlaylist.Cues.Contains(SelectedCue))
                target = FindPreviousPlayableInPlaylist(SelectedPlaylist, SelectedCue);
            if (target is null
                && _lastPlayedCue is not null
                && SelectedPlaylist.Cues.Contains(_lastPlayedCue))
            {
                target = _lastPlayedCue;
            }

            if (target is null)
            {
                StatusMessage = "PREV · chưa có cue trước đó";
                return;
            }

            await TransitionToCueAsync(null, target, "PREV");
            return;
        }

        var prev = FindPreviousPlayableInPlaylist(SelectedPlaylist, current);
        if (prev is null)
        {
            StatusMessage = "PREV · đang ở đầu playlist";
            return;
        }
        await TransitionToCueAsync(current, prev, "PREV");
    }

    /// <summary>Play cue theo số thứ tự 1–9 trong tab hiện tại.</summary>
    [RelayCommand]
    private async Task PlayCueByNumberAsync(int number)
    {
        if (SelectedPlaylist is null || SelectedPlaylist.IsKaraoke) return;
        if (number < 1) return;

        var playable = SelectedPlaylist.Cues
            .Where(IsCuePlayable)
            .ToList();
        if (number > playable.Count)
        {
            StatusMessage = $"Không có cue #{number}";
            return;
        }

        var target = playable[number - 1];
        SelectedCue = target;
        var current = SelectedPlaylist.Cues.FirstOrDefault(c => c.IsPlaying || c.IsPaused);
        await TransitionToCueAsync(current, target, $"Cue #{number}");
    }

    private CueCardViewModel? ResolveStandbyCue(PlaylistViewModel playlist, CueCardViewModel? current)
    {
        if (SelectedCue is not null
            && playlist.Cues.Contains(SelectedCue)
            && !string.IsNullOrWhiteSpace(SelectedCue.Model.FilePath))
            return SelectedCue;

        var candidate = current is null
            ? playlist.Cues.FirstOrDefault(IsCuePlayable)
            : FindNextPlayableInPlaylist(playlist, current);
        SelectedCue = candidate;
        return candidate;
    }

    private static CueCardViewModel? FindNextPlayableInPlaylist(PlaylistViewModel playlist, CueCardViewModel current)
    {
        var idx = playlist.Cues.IndexOf(current);
        if (idx < 0) return null;
        for (int i = idx + 1; i < playlist.Cues.Count; i++)
        {
            if (IsCuePlayable(playlist.Cues[i]))
                return playlist.Cues[i];
        }
        return null;
    }

    private static CueCardViewModel? FindPreviousPlayableInPlaylist(PlaylistViewModel playlist, CueCardViewModel current)
    {
        var idx = playlist.Cues.IndexOf(current);
        if (idx < 0) return null;
        for (int i = idx - 1; i >= 0; i--)
        {
            if (IsCuePlayable(playlist.Cues[i]))
                return playlist.Cues[i];
        }
        return null;
    }

    private static bool IsCuePlayable(CueCardViewModel cue)
        => !string.IsNullOrWhiteSpace(cue.Model.FilePath) && !cue.IsMediaMissing;

    [RelayCommand]
    private void StopAll()
    {
        InvalidateMixerTake();
        _audio.StopAll();
        foreach (var p in Playlists)
            foreach (var cue in p.Cues)
                if (cue.IsPlaying || cue.IsPaused)
                    _ = cue.StopCommand.ExecuteAsync(null);

        // Keep projector black — never flash Windows desktop mid-show
        _videoPlayer.Stop();

        StatusMessage = "All stopped · giữ hình Program cuối";
        RefreshOutputStatus();
    }

    /// <summary>
    /// Esc: stop only the active playlist tab + tắt hẳn STAND BY / output nếu đang bật.
    /// Karaoke tab → close secondary screen.
    /// Dùng phím B nếu chỉ muốn blackout giữ logo (không tắt output).
    /// </summary>
    [RelayCommand]
    private void StopSelectedTab()
    {
        InvalidateMixerTake();
        if (SelectedPlaylist is null)
        {
            StatusMessage = "No playlist selected";
            return;
        }

        int stopped = 0;
        bool hadVideo = false;
        // STAND BY = output armed, logo hiện, không còn media
        bool wasStandBy = _videoPlayer.IsOutputArmed && !_videoPlayer.IsPlaying;

        foreach (var cue in SelectedPlaylist.Cues)
        {
            if (!cue.IsPlaying && !cue.IsPaused) continue;
            if (cue.IsVideo) hadVideo = true;
            _ = cue.StopCommand.ExecuteAsync(null);
            stopped++;
        }

        if (SelectedPlaylist.IsKaraoke)
        {
            // MainWindow closes karaoke secondary output on this event
            KaraokeOutputStopRequested?.Invoke(this, EventArgs.Empty);
            StatusMessage = "Đã dừng bài Karaoke hiện tại · phiên vẫn luôn mở";
            RefreshOutputStatus();
            return;
        }

        // Esc = TẮT hẳn màn video output (không để kẹt STAND BY / logo)
        // Phím B vẫn blackout giữ logo giữa các bài.
        bool shouldCloseOutput =
            wasStandBy
            || hadVideo
            || SelectedPlaylist.IsVideo
            || (_videoPlayer.IsOutputArmed && !_videoPlayer.IsPlaying);

        if (shouldCloseOutput && _videoPlayer.IsOutputArmed)
        {
            IsVideoOutputEnabled = false; // Disarm → đóng cửa sổ, hết STAND BY
            StatusMessage = stopped > 0
                ? $"Tab off: {SelectedPlaylist.Name} ({stopped} cue) · Output OFF"
                : $"Output OFF · STAND BY cleared ({SelectedPlaylist.Name})";
        }
        else
        {
            StatusMessage = stopped > 0
                ? $"Tab off: {SelectedPlaylist.Name} ({stopped} cue)"
                : $"Tab off: {SelectedPlaylist.Name} (nothing playing)";
        }

        RefreshOutputStatus();
    }

    // ─── Cue Factory & AutoFollow / Crossfade Transitions ─────────

    private CueCardViewModel CreateCueVm(CueModel model)
    {
        var vm = new CueCardViewModel(
            model, _audio, _videoPlayer,
            _services.GetRequiredService<IFadeEngine>(), _hotkeys,
            _services.GetRequiredService<IMetadataService>(),
            _preload,
            Settings);
        vm.PlaybackStarted += OnCuePlaybackStarted;
        vm.VisualProgramChangeRequested += OnVisualProgramChangeRequested;
        vm.NaturalEndReached += OnCueNaturalEndReached;
        vm.CrossfadeWindowReached += OnCrossfadeWindowReached;
        vm.SettingsEdited += OnCueSettingsEdited;
        return vm;
    }

    private void DetachAndDisposeCue(CueCardViewModel cue)
    {
        cue.PlaybackStarted -= OnCuePlaybackStarted;
        cue.VisualProgramChangeRequested -= OnVisualProgramChangeRequested;
        cue.NaturalEndReached -= OnCueNaturalEndReached;
        cue.CrossfadeWindowReached -= OnCrossfadeWindowReached;
        cue.SettingsEdited -= OnCueSettingsEdited;
        cue.Dispose();
    }

    private void OnVisualProgramChangeRequested(object? sender, EventArgs e)
    {
        if (sender is CueCardViewModel { IsVideo: true })
            InvalidateMixerTake();
    }

    private void OnCuePlaybackStarted(object? sender, EventArgs e)
    {
        if (sender is not CueCardViewModel cue) return;
        _lastPlayedCue = cue;
        if (cue.IsVideo)
            MixerProgramInput = cue;

        var owner = Playlists.FirstOrDefault(p => p.Cues.Contains(cue));
        if (owner is not null && ReferenceEquals(owner, SelectedPlaylist))
            SelectedCue = FindNextPlayableInPlaylist(owner, cue);

        // Only real videos are exclusive with other videos. Audio and images stay independent.
        if (cue.IsVideo && !MetadataService.IsImageFormat(cue.Model.FilePath))
        {
            foreach (var other in Playlists.SelectMany(p => p.Cues))
            {
                if (ReferenceEquals(other, cue)
                    || !other.IsVideo
                    || MetadataService.IsImageFormat(other.Model.FilePath)) continue;
                if (other.IsPlaying || other.IsPaused)
                    _ = other.StopCommand.ExecuteAsync(null);
            }
        }

        // Preload next for instant GO/NEXT / AutoFollow
        if (Settings.Current.PreloadNextCue && !cue.IsVideo)
        {
            var next = FindNextPlayableCue(cue);
            if (next is not null && !next.IsVideo)
                _ = _preload.PreloadAsync(next.Model.FilePath);
        }

        if (cue.PlaybackMode != PlaybackMode.AutoContinue) return;

        var follow = FindNextPlayableCue(cue);
        if (follow is null) return;
        StatusMessage = $"AutoContinue → {follow.Title}";
        _ = follow.PlayCommand.ExecuteAsync(null);
        if (Settings.Current.PreloadNextCue)
        {
            var n2 = FindNextPlayableCue(follow);
            if (n2 is not null && !n2.IsVideo)
                _ = _preload.PreloadAsync(n2.Model.FilePath);
        }
    }

    private void OnCrossfadeWindowReached(object? sender, EventArgs e)
    {
        if (sender is not CueCardViewModel cue) return;
        if (cue.PlaybackMode != PlaybackMode.AutoFollow) return;
        var next = FindNextPlayableCue(cue);
        if (next is null) return;
        _ = TransitionToCueAsync(cue, next, "AutoFollow×fade");
    }

    private void OnCueNaturalEndReached(object? sender, EventArgs e)
    {
        if (sender is not CueCardViewModel cue) return;

        if (cue.PlaybackMode == PlaybackMode.AutoFollow)
        {
            // Crossfade path already started next; only hard-cut if still needed
            var next = FindNextPlayableCue(cue);
            if (next is not null && !next.IsPlaying && !next.IsPaused)
            {
                StatusMessage = $"AutoFollow → {next.Title}";
                _ = TransitionToCueAsync(null, next, "AutoFollow");
                return;
            }
            if (next is null)
                StatusMessage = "AutoFollow: end of playlist";
        }

        RefreshOutputStatus();
    }

    private async Task TransitionToCueAsync(CueCardViewModel? from, CueCardViewModel to, string label)
    {
        if (to.IsVideo && _videoPlayer.IsFrozen)
        {
            StatusMessage = $"Không thể {label} · OUTPUT FROZEN · hãy UNFREEZE trước";
            return;
        }
        if (_transitionBusy)
        {
            StatusMessage = "Đang chuyển cue…";
            return;
        }
        if (to.IsPlaying) return;

        bool programGateEntered = false;
        if (to.IsVideo)
        {
            if (!await _mixerTakeGate.WaitAsync(0))
            {
                StatusMessage = "Program transition already in progress";
                return;
            }
            programGateEntered = true;
            Interlocked.Increment(ref _mixerTakeVersion);
        }

        _transitionBusy = true;
        int detachedOutHandle = 0;
        bool rollbackIncomingCue = false;
        try
        {
            if (!await to.PreparePlaybackAsync())
            {
                StatusMessage = $"Không thể {label} · '{to.Title}' không load được";
                return;
            }

            double xf = 0;
            if (from is not null && !from.IsVideo && !to.IsVideo)
            {
                xf = to.ResolveCrossfadeSeconds();
                if (xf <= 0) xf = from.ResolveCrossfadeSeconds();
            }

            // Crossfade path (audio only)
            if (from is not null && xf > 0 && from.IsPlaying && from.AudioHandle != 0
                && !to.IsVideo && !to.IsPaused)
            {
                double outVol = from.Volume;
                rollbackIncomingCue = true;
                await to.StartCrossfadeInAsync();
                int inHandle = to.AudioHandle;
                if (inHandle != 0 && inHandle != -1)
                {
                    ClearTestPatternAfterLiveStart();
                    detachedOutHandle = from.DetachHandleKeepPlaying();
                    await _crossfade.CrossfadeAsync(detachedOutHandle, inHandle, xf, outVol, to.Model.Volume);
                    from.CompleteDetachedStop();
                    detachedOutHandle = 0;
                    to.MarkPlayingAfterCrossfade();
                    rollbackIncomingCue = false;
                    StatusMessage = $"{label} · crossfade {xf:0.#}s → {to.Title}";
                }
                else
                {
                    to.RollbackFailedTransition();
                    rollbackIncomingCue = false;
                    StatusMessage = $"Không thể {label} · '{to.Title}' không khởi động được";
                    return;
                }
            }
            else
            {
                if (from is not null && (from.IsPlaying || from.IsPaused))
                    await from.StopCommand.ExecuteAsync(null);
                await to.PlayCommand.ExecuteAsync(null);
                if (!to.IsPlaying)
                {
                    StatusMessage = $"Không thể {label} · '{to.Title}' không khởi động được";
                    return;
                }
                ClearTestPatternAfterLiveStart();
                StatusMessage = $"{label} → {to.Title}";
            }

            if (Settings.Current.PreloadNextCue && !to.IsVideo)
            {
                var n2 = FindNextPlayableCue(to);
                if (n2 is not null && !n2.IsVideo)
                    _ = _preload.PreloadAsync(n2.Model.FilePath);
            }
        }
        catch (Exception ex)
        {
            if (detachedOutHandle != 0 && detachedOutHandle != -1)
            {
                try { _audio.Stop(detachedOutHandle); } catch { /* best-effort cleanup */ }
                try { from?.CompleteDetachedStop(); } catch { /* state cleanup must continue */ }
            }
            if (rollbackIncomingCue)
            {
                try { to.RollbackFailedTransition(); } catch { /* preserve original transition error */ }
            }
            StatusMessage = $"Transition error: {ex.Message}";
        }
        finally
        {
            _transitionBusy = false;
            if (programGateEntered)
                _mixerTakeGate.Release();
            RefreshOutputStatus();
        }
    }

    private void ClearTestPatternAfterLiveStart()
    {
        if (!_videoPlayer.IsFrozen && _videoPlayer.ActiveTestPattern is not null)
            _videoPlayer.ClearTestPattern();
    }

    private CueCardViewModel? FindNextPlayableCue(CueCardViewModel current)
    {
        foreach (var p in Playlists)
        {
            var idx = p.Cues.IndexOf(current);
            if (idx < 0) continue;
            for (int i = idx + 1; i < p.Cues.Count; i++)
            {
                var c = p.Cues[i];
                if (IsCuePlayable(c))
                    return c;
            }
            return null;
        }
        return null;
    }
}
