using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using System.Collections.ObjectModel;

namespace ShowCuePlayer.ViewModels;

public sealed partial class MainViewModel
{
    // ─── Displays, LED Profiles & Stage Event State ───────────────
    public ObservableCollection<VideoScreenInfo> VideoScreens { get; } = new();
    public ObservableCollection<LedOutputProfile> LedProfiles { get; } = new();
    public ObservableCollection<LedTestPattern> LedTestPatterns { get; } = new(Enum.GetValues<LedTestPattern>());
    public IReadOnlyList<LedScalingMode> LedScalingModes { get; } = Enum.GetValues<LedScalingMode>();

    [ObservableProperty] private VideoScreenInfo? _selectedVideoScreen;
    [ObservableProperty] private bool _hasSecondaryDisplay;
    [ObservableProperty] private bool _isLivePreviewVisible = true;
    [ObservableProperty] private bool _isVideoOutputEnabled;
    [ObservableProperty] private string _outputStatusText = "Output OFF";
    [ObservableProperty] private bool _isOutputPlaying;
    [ObservableProperty] private LedOutputProfile? _selectedLedProfile;
    [ObservableProperty] private LedTestPattern _selectedLedTestPattern = LedTestPattern.Grid;
    [ObservableProperty] private int _ledCustomCanvasWidth = 1920;
    [ObservableProperty] private int _ledCustomCanvasHeight = 1080;
    [ObservableProperty] private LedScalingMode _ledCustomScalingMode = LedScalingMode.Fit;
    [ObservableProperty] private bool _isLedBlackout;
    [ObservableProperty] private bool _isLedFrozen;
    [ObservableProperty] private bool _isSafeScene;
    [ObservableProperty] private bool _isEventBackdropActive;
    [ObservableProperty] private bool _isCountdownActive;
    [ObservableProperty] private bool _isMarqueeActive;
    [ObservableProperty] private string _activeMarqueeText = string.Empty;
    [ObservableProperty] private bool _isMcTalkoverActive;
    [ObservableProperty] private string _ledPreflightStatus = "Not checked";

    public bool IsKaraokeConfigurationEnabled => IsShowConfigurationEnabled && !IsLedFrozen;
    public bool CanOpenFullscreen => SelectedVideoScreen?.Screen is not null;
    public bool CanTurnOffExternalOutput => (IsKaraokeOutputOn || _videoPlayer.IsOutputArmed) && !_videoPlayer.IsPreviewOnlyOutput;
    public string FullscreenButtonText => SelectedVideoScreen is not null
        ? $"{SelectedVideoScreen.ShortName} · FULL"
        : "MÀN PHỤ · FULL";

    public event EventHandler? VideoScreenChanged;

    private void LoadVideoScreens()
    {
        var all = System.Windows.Forms.Screen.AllScreens
            .OrderByDescending(screen => screen.Primary)
            .ThenBy(screen => screen.Bounds.Left)
            .ThenBy(screen => screen.Bounds.Top)
            .ToArray();

        _reloadingVideoScreens = true;
        try
        {
            VideoScreens.Clear();
            for (int i = 0; i < all.Length; i++)
                VideoScreens.Add(new VideoScreenInfo(all[i], i + 1, all.Length));

            HasSecondaryDisplay = VideoScreens.Count > 1 || VideoScreens.Any(screen => !screen.IsPrimary);

            // Prefer saved device, else non-primary (projector), else primary.
            VideoScreenInfo? pick = null;
            var saved = Settings.Current.VideoOutputDeviceName;
            if (!string.IsNullOrEmpty(saved))
                pick = VideoScreens.FirstOrDefault(s => s.DeviceName == saved);

            if (pick is null && Settings.Current.PreferSecondaryOutput)
                pick = VideoScreens.FirstOrDefault(s => !s.IsPrimary);

            SelectedVideoScreen = pick
                ?? VideoScreens.FirstOrDefault(screen => screen.IsPrimary)
                ?? VideoScreens.FirstOrDefault();
        }
        finally
        {
            _reloadingVideoScreens = false;
            OnPropertyChanged(nameof(FullscreenButtonText));
            OnPropertyChanged(nameof(CanOpenFullscreen));
            RefreshProgramTally();
        }

        // Initial/settings load: remember the target without opening or moving a live window.
        if (!_videoPlayer.IsOutputArmed)
            _videoPlayer.SetTargetScreen(SelectedVideoScreen?.Screen);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var previousDevice = _videoPlayer.TargetScreen?.DeviceName
                ?? SelectedVideoScreen?.DeviceName;
            var wasArmed = _videoPlayer.IsOutputArmed;
            var wasPreviewOnly = _videoPlayer.IsPreviewOnlyOutput;
            var wasWindowed = _videoPlayer.IsWindowedOutput;
            LoadVideoScreens();

            if (!wasArmed)
                return;

            if (wasPreviewOnly)
            {
                _videoPlayer.SetPreviewOnlyOutput();
                return;
            }

            var restored = VideoScreens.FirstOrDefault(screen =>
                string.Equals(screen.DeviceName, previousDevice, StringComparison.OrdinalIgnoreCase));
            if (restored is not null)
            {
                SelectedVideoScreen = restored;
                if (wasWindowed)
                    _videoPlayer.SetWindowedOutput(true, restored.Screen);
                else
                    _videoPlayer.SetTargetScreen(restored.Screen, forceFullscreen: true);
                return;
            }

            // Never fall back to fullscreen on the operator monitor when a projector is unplugged,
            // and keep the user's preferred external VideoOutputDeviceName intact for reconnect.
            var primary = VideoScreens.FirstOrDefault(screen => screen.IsPrimary)
                ?? VideoScreens.FirstOrDefault();
            if (primary is null)
                return;

            _videoPlayer.SetWindowedOutput(true, primary.Screen);
            _suppressVideoScreenSave = true;
            try
            {
                SelectedVideoScreen = primary;
            }
            finally
            {
                _suppressVideoScreenSave = false;
            }
            ProgramOutputModeText = $"{primary.ShortName} · WINDOW";
            StatusMessage = "⚠ Mất màn đang chiếu · PROGRAM đã thu về Màn 1 dạng cửa sổ";
        });
    }

    [RelayCommand]
    public void RefreshVideoScreens()
    {
        LoadVideoScreens();
        StatusMessage = $"Đã quét lại màn hình: {VideoScreens.Count} màn kết nối";
    }

    partial void OnSelectedVideoScreenChanged(VideoScreenInfo? value)
    {
        OnPropertyChanged(nameof(FullscreenButtonText));
        OnPropertyChanged(nameof(CanOpenFullscreen));
        RefreshProgramTally();
        if (!_reloadingVideoScreens && value is not null)
        {
            if (_videoPlayer.IsPreviewOnlyOutput)
            {
                // PROGRAM nội bộ stays hidden; only remember the screen for the next external output.
            }
            else if (_videoPlayer.IsWindowedOutput)
            {
                _videoPlayer.SetWindowedOutput(true, value.Screen);
            }
            else
            {
                _videoPlayer.SetTargetScreen(value.Screen, forceFullscreen: _videoPlayer.IsOutputArmed);
            }
        }
        if (value is not null && !_reloadingVideoScreens && !_suppressVideoScreenSave)
        {
            Settings.Current.VideoOutputDeviceName = value.DeviceName;
            _ = Settings.SaveAsync();
            RefreshOutputStatus();
            if (IsMixerWorkspace)
            {
                StatusMessage = _videoPlayer.IsOutputArmed
                    ? $"PROGRAM chuyển sang {value.DisplayName}"
                    : $"Đã chọn màn Program: {value.DisplayName} · OUTPUT đang tắt";
            }
        }
        VideoScreenChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsVideoOutputEnabledChanged(bool value)
    {
        if (!value)
        {
            InvalidateMixerTake();
            IsMixerFadeToBlack = false;
            _videoPlayer.ClearProgramTransitionMask();
        }
        _videoPlayer.SetOutputEnabled(value);
        RefreshOutputStatus();
        StatusMessage = value
            ? $"Program READY → {SelectedVideoScreen?.ShortName ?? "monitor"}"
            : "Output OFF — projector released";
    }

    private void OnVideoOutputStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() =>
        {
            if (!_videoPlayer.IsOutputArmed)
            {
                IsVideoOutputEnabled = false;
                if (IsKaraokeOutputOn)
                {
                    IsKaraokeOutputOn = false;
                    IsMixerKaraokeProgram = false;
                    KaraokeMasterReady = false;
                    KaraokeNowTitle = "—";
                    KaraokePlaybackVisualState = "Idle";
                    ProgramOutputModeText = "ĐÃ TẮT";
                    RefreshKaraokeStatusUi();
                }
            }
            else if (IsKaraokeOutputOn && _videoPlayer.IsPreviewOnlyOutput)
            {
                ProgramOutputModeText = "PROGRAM · PREVIEW";
                RefreshKaraokeStatusUi();
            }
            IsOutputPlaying = _videoPlayer.IsPlaying;
            IsLedBlackout = _videoPlayer.IsBlackout;
            IsMixerProgramMuted = _videoPlayer.IsMuted;
            if (IsMixerFadeToBlack && !_videoPlayer.IsBlackout)
                IsMixerFadeToBlack = false;
            IsLedFrozen = _videoPlayer.IsFrozen;
            IsSafeScene = _videoPlayer.IsSafeScene;
            IsEventBackdropActive = _videoPlayer.IsEventBackdropActive;
            IsCountdownActive = _videoPlayer.IsCountdownActive;
            IsMarqueeActive = _videoPlayer.IsMarqueeActive;
            ActiveMarqueeText = _videoPlayer.ActiveMarqueeText;
            OnPropertyChanged(nameof(MixerProgramTitle));
            OnPropertyChanged(nameof(CanTurnOffExternalOutput));
            RefreshProgramTally();
            RefreshOutputStatus();
        });
    }

    partial void OnIsLedFrozenChanged(bool value)
        => OnPropertyChanged(nameof(IsKaraokeConfigurationEnabled));

    partial void OnIsShowConfigurationEnabledChanged(bool value)
        => OnPropertyChanged(nameof(IsKaraokeConfigurationEnabled));

    private void RefreshOutputStatus()
    {
        if (!_videoPlayer.IsOutputArmed)
            OutputStatusText = "Tắt";
        else if (_videoPlayer.IsBlackout)
            OutputStatusText = "BLACKOUT";
        else if (_videoPlayer.IsCountdownActive)
            OutputStatusText = "ĐẾM NGƯỢC";
        else if (_videoPlayer.IsEventBackdropActive)
            OutputStatusText = "BACKDROP";
        else if (_videoPlayer.IsSafeScene)
            OutputStatusText = "SAFE SCENE";
        else if (_videoPlayer.ActiveTestPattern is LedTestPattern pattern)
            OutputStatusText = $"TEST · {pattern}";
        else if (_videoPlayer.IsFrozen)
            OutputStatusText = "FREEZE / HOLD";
        else if (_videoPlayer.IsStandby)
            OutputStatusText = $"STANDBY · {SelectedVideoScreen?.ShortName}";
        else if (_videoPlayer.IsPlaying)
            OutputStatusText = $"Đang phát · {SelectedVideoScreen?.ShortName}";
        else
            OutputStatusText = $"Sẵn sàng · {SelectedVideoScreen?.ShortName}";
    }

    private void LoadLedProfiles()
    {
        _loadingLedSettings = true;
        try
        {
            LedProfiles.Clear();
            foreach (var preset in LedOutputProfile.CreatePresets())
                LedProfiles.Add(preset);

            LedCustomCanvasWidth = Math.Clamp(Settings.Current.LedCustomCanvasWidth, 64, 16384);
            LedCustomCanvasHeight = Math.Clamp(Settings.Current.LedCustomCanvasHeight, 64, 16384);
            LedCustomScalingMode = Settings.Current.LedCustomScalingMode;
            var custom = LedOutputProfile.CreateCustom(
                Settings.Current.LedCustomProfileName,
                LedCustomCanvasWidth,
                LedCustomCanvasHeight,
                LedCustomScalingMode);
            LedProfiles.Add(custom);

            SelectedLedProfile = LedProfiles.FirstOrDefault(profile =>
                string.Equals(profile.Id, Settings.Current.LedOutputProfileId, StringComparison.OrdinalIgnoreCase))
                ?? LedProfiles.FirstOrDefault();
        }
        finally
        {
            _loadingLedSettings = false;
        }
    }

    partial void OnSelectedLedProfileChanged(LedOutputProfile? value)
    {
        if (value is null) return;
        if (!_loadingLedSettings && GuardIfLocked("change LED profile")) return;
        _videoPlayer.ApplyLedProfile(value);
        if (_loadingLedSettings) return;

        Settings.Current.LedOutputProfileId = value.Id;
        if (!value.IsPreset)
        {
            Settings.Current.LedCustomProfileName = value.Name;
            Settings.Current.LedCustomCanvasWidth = value.CanvasWidth;
            Settings.Current.LedCustomCanvasHeight = value.CanvasHeight;
            Settings.Current.LedCustomScalingMode = value.ScalingMode;
        }
        _ = Settings.SaveAsync();
        StatusMessage = $"LED profile: {value.Name} · {value.Readout}";
    }

    [RelayCommand]
    private void ApplyCustomLedProfile()
    {
        if (GuardIfLocked("change custom LED profile")) return;
        var custom = LedOutputProfile.CreateCustom(
            Settings.Current.LedCustomProfileName,
            LedCustomCanvasWidth,
            LedCustomCanvasHeight,
            LedCustomScalingMode);
        int index = LedProfiles.ToList().FindIndex(profile => profile.Id == "custom");
        if (index >= 0)
            LedProfiles[index] = custom;
        else
            LedProfiles.Add(custom);

        Settings.Current.LedCustomCanvasWidth = custom.CanvasWidth;
        Settings.Current.LedCustomCanvasHeight = custom.CanvasHeight;
        Settings.Current.LedCustomScalingMode = custom.ScalingMode;
        SelectedLedProfile = custom;
    }

    [RelayCommand]
    private async Task ShowSelectedLedTestPatternAsync()
    {
        if (GuardIfLocked("show test pattern")) return;
        InvalidateMixerTake();
        foreach (var cue in Playlists.SelectMany(playlist => playlist.Cues)
                     .Where(cue => cue.IsVideo && (cue.IsPlaying || cue.IsPaused))
                     .ToArray())
        {
            await cue.StopCommand.ExecuteAsync(null);
        }
        _videoPlayer.ShowTestPattern(SelectedLedTestPattern);
        StatusMessage = $"LED test pattern: {SelectedLedTestPattern}";
    }

    [RelayCommand]
    private void ClearLedTestPattern()
    {
        _videoPlayer.ClearTestPattern();
        StatusMessage = "LED test pattern cleared";
    }

    [RelayCommand]
    private async Task ToggleLedBlackoutAsync()
    {
        bool enable = !_videoPlayer.IsBlackout;
        if (!enable)
            await _mixerTakeGate.WaitAsync();
        try
        {
            if (!enable && !_videoPlayer.IsBlackout) return;
            if (IsMixerFadeToBlack)
            {
                IsMixerFadeToBlack = false;
                _videoPlayer.ClearProgramTransitionMask();
            }
            _videoPlayer.SetBlackout(enable);
            IsLedBlackout = _videoPlayer.IsBlackout;
            StatusMessage = IsLedBlackout ? "LED BLACKOUT active" : "LED BLACKOUT cleared";
        }
        finally
        {
            if (!enable)
                _mixerTakeGate.Release();
        }
    }

    [RelayCommand]
    private void ShowLedStandby()
    {
        InvalidateMixerTake();
        _videoPlayer.ShowStandby();
        IsOutputPlaying = false;
        StatusMessage = "LED STANDBY";
    }

    [RelayCommand]
    private void ToggleLedFreeze()
    {
        if (_videoPlayer.IsSafeScene)
        {
            StatusMessage = "SAFE SCENE đang giữ Program · FREEZE không cần thiết";
            return;
        }
        if (!_videoPlayer.IsFrozen) InvalidateMixerTake();
        _videoPlayer.SetFreeze(!_videoPlayer.IsFrozen);
        IsLedFrozen = _videoPlayer.IsFrozen;
        StatusMessage = IsLedFrozen ? "LED FREEZE / HOLD" : "LED FREEZE released";
    }

    [RelayCommand]
    private async Task ShowEmergencySafeSceneAsync()
    {
        InvalidateMixerTake();
        foreach (var cue in Playlists.SelectMany(playlist => playlist.Cues)
                     .Where(cue => cue.IsVideo && (cue.IsPlaying || cue.IsPaused))
                     .ToArray())
        {
            await cue.StopCommand.ExecuteAsync(null);
        }

        KaraokeOutputStopRequested?.Invoke(this, EventArgs.Empty);
        bool shown = _videoPlayer.ShowSafeScene(Settings.Current.EmergencySafeSceneImagePath);
        IsSafeScene = _videoPlayer.IsSafeScene;
        StatusMessage = shown
            ? "EMERGENCY SAFE SCENE · audio continues"
            : "SAFE SCENE fallback failed";
    }

    [RelayCommand]
    private async Task RunLedPreflightAsync()
    {
        var failures = new List<string>();
        var warnings = new List<string>();
        ValidateAllMedia();

        var screen = SelectedVideoScreen;
        if (screen is null || !VideoScreens.Any(item => item.DeviceName == screen.DeviceName))
            failures.Add("output screen unavailable");

        var profile = SelectedLedProfile;
        if (profile is null || profile.CanvasWidth < 64 || profile.CanvasHeight < 64)
            failures.Add("invalid LED profile");
        else if (screen is not null
                 && (profile.CanvasWidth != screen.Screen.Bounds.Width
                     || profile.CanvasHeight != screen.Screen.Bounds.Height))
            warnings.Add($"canvas {profile.CanvasWidth}x{profile.CanvasHeight} differs from screen {screen.Screen.Bounds.Width}x{screen.Screen.Bounds.Height}");

        if (MissingMediaCount > 0)
            failures.Add($"{MissingMediaCount} missing media file(s)");

        var visualMedia = Playlists
            .Where(playlist => !playlist.IsKaraoke)
            .SelectMany(playlist => playlist.Cues)
            .Where(cue => MetadataService.IsVideoFormat(cue.Model.FilePath))
            .Select(cue => cue.Model.FilePath)
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        int prepareFailed = 0;
        for (int i = 0; i < visualMedia.Length; i++)
        {
            StatusMessage = $"LED preflight · checking {i + 1}/{visualMedia.Length}";
            if (!await _videoPlayer.PrepareAsync(visualMedia[i]))
                prepareFailed++;
        }
        if (prepareFailed > 0)
            failures.Add($"{prepareFailed} video/image file(s) failed to prepare");

        if (failures.Count > 0)
            LedPreflightStatus = $"FAIL · {string.Join("; ", failures)}";
        else if (warnings.Count > 0)
            LedPreflightStatus = $"WARNING · {string.Join("; ", warnings)}";
        else
            LedPreflightStatus = $"PASS · {visualMedia.Length} visual media checked";

        StatusMessage = $"LED PREFLIGHT: {LedPreflightStatus}";
    }

    /// <summary>Arm / disarm fullscreen output on the secondary monitor.</summary>
    [RelayCommand]
    private void ToggleVideoOutput()
    {
        if (GuardIfLocked("change output configuration")) return;
        IsVideoOutputEnabled = !IsVideoOutputEnabled;
    }

    /// <summary>
    /// OBS-style: chon man hinh va bat Output trong mot thao tac (chuot phai -> chon man).
    /// Neu dang phat tren man khac, chuyen ngay sang man moi.
    /// </summary>
    [RelayCommand]
    private void SelectScreenAndStartOutput(VideoScreenInfo? screen)
    {
        if (GuardIfLocked("chon man hinh output")) return;
        if (screen is null) return;

        bool wasArmed = _videoPlayer.IsOutputArmed;
        SelectedVideoScreen = screen;

        if (!wasArmed)
        {
            IsVideoOutputEnabled = true;
            StatusMessage = $"Output ON -> {screen.DisplayName}";
        }
        else
        {
            StatusMessage = $"Program chuyen sang {screen.DisplayName}";
        }
    }

    /// <summary>Tat output (dung tu menu chuot phai).</summary>
    [RelayCommand]
    private void DisableOutput()
    {
        if (GuardIfLocked("tat output")) return;
        if (!_videoPlayer.IsOutputArmed) return;
        IsVideoOutputEnabled = false;
        StatusMessage = "Output OFF";
    }

    /// <summary>OBS-style: Mo khung chieu chuong trinh dang cua so.</summary>
    [RelayCommand]
    private void StartWindowedOutput()
    {
        if (GuardIfLocked("mo cua so moi")) return;
        var primary = VideoScreens.FirstOrDefault(screen => screen.IsPrimary)
            ?? VideoScreens.FirstOrDefault();
        _videoPlayer.SetWindowedOutput(true, primary?.Screen);
        if (primary is not null)
            SelectedVideoScreen = primary;
        if (!_videoPlayer.IsOutputArmed)
        {
            IsVideoOutputEnabled = true;
            StatusMessage = "Mo khung chieu chuong trinh -> Cua so moi";
        }
        else
        {
            StatusMessage = "Chuyen chuong trinh sang Cua so moi";
        }
    }

    /// <summary>OBS-style: Chup anh man hinh chuong trinh.</summary>
    [RelayCommand]
    private void CaptureOutputScreenshot()
    {
        _videoPlayer.CaptureOutputScreenshot();
    }
}
