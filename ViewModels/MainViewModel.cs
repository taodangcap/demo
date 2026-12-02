using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Helpers;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;

namespace ShowCuePlayer.ViewModels;

/// <summary>
/// Root ViewModel for the main window.
/// Coordinates core lifecycle, playlists, search, import, project persistence, audio buses,
/// and composes partial modules for Karaoke, StageControl, MixerAndPlayback, and Soundboard.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IServiceProvider _services;
    private readonly IAudioEngine _audio;
    private readonly IImportService _import;
    private readonly IProjectService _project;
    private readonly ISearchService _search;
    private readonly IHotkeyService _hotkeys;
    private readonly IVideoPlayerService _videoPlayer;
    private readonly IPreloadManager _preload;
    private readonly ICrossfadeEngine _crossfade;
    private readonly ILocalKaraokeServer _localServer;
    private readonly IKaraokeTunnelService? _tunnel;
    private readonly System.Windows.Threading.DispatcherTimer _autoSaveTimer;
    private readonly System.Windows.Threading.DispatcherTimer _nowNextTimer;
    private readonly SemaphoreSlim _importGate = new(1, 1);
    private readonly SemaphoreSlim _mixerTakeGate = new(1, 1);
    private readonly SemaphoreSlim _projectSaveGate = new(1, 1);
    private readonly object _projectDebounceGate = new();
    private CancellationTokenSource? _projectSaveDebounceCts;
    private readonly List<PlaylistViewModel> _trackedPlaylists = new();
    private long _mixerTakeVersion;
    private Guid? _mixerTakeTargetId;
    private Guid? _mixerStartingCueId;
    private CueCardViewModel? _mixerSeekingProgram;
    private CueCardViewModel? _mixerVolumeProgram;
    private CancellationTokenSource? _importCts;
    private bool _transitionBusy;
    private CueCardViewModel? _lastPlayedCue;
    private bool _loadingLedSettings;
    private bool _reloadingVideoScreens;
    private bool _suppressVideoScreenSave;
    private bool _keepAwakeHeld;
    private bool _isInitialized;
    private bool _suppressProjectAutoSave;
    private bool _disposed;

    public event EventHandler? ProjectRestoredToHost;

    public Task InitializationTask { get; }
    public ISettingsService Settings { get; }
    public IVideoPlayerService VideoPlayer => _videoPlayer;
    public IAudioEngine AudioEngine => _audio;
    public IHotkeyService HotkeyService => _hotkeys;

    // ─── Playlists ────────────────────────────────────────────────
    public ObservableCollection<PlaylistViewModel> Playlists { get; } = new();
    public ObservableCollection<CueCardViewModel> FilteredCues { get; } = new();
    public ObservableCollection<string> SearchSuggestions { get; } = new();

    // ─── Audio Devices ────────────────────────────────────────────
    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = new();

    // ─── Observable State ─────────────────────────────────────────
    [ObservableProperty] private PlaylistViewModel? _selectedPlaylist;
    [ObservableProperty] private CueCardViewModel? _selectedCue;
    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _showSearchSuggestions;
    [ObservableProperty] private double _masterVolume = 1.0;
    [ObservableProperty] private double _audioBusVolume = 1.0;
    [ObservableProperty] private double _videoBusVolume = 1.0;
    [ObservableProperty] private double _karaokeBusVolume = 1.0;
    [ObservableProperty] private AudioDeviceInfo? _selectedDevice;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private double _cueItemWidth = 112;
    [ObservableProperty] private double _cueItemHeight = 382;
    [ObservableProperty] private double _mixerInputCardWidth = 168;
    [ObservableProperty] private double _mixerInputCardHeight = 138;
    [ObservableProperty] private int _importProgress;
    [ObservableProperty] private int _importTotal;
    [ObservableProperty] private string _importCurrentFile = string.Empty;
    [ObservableProperty] private string _projectName = "Untitled Project";
    [ObservableProperty] private string _statusMessage = "Ready";

    // Live desk
    [ObservableProperty] private bool _isLiveMode;
    [ObservableProperty] private bool _isLiveLocked;
    [ObservableProperty] private bool _isShowConfigurationEnabled = true;
    [ObservableProperty] private string _nowTitle = "—";
    [ObservableProperty] private string _nowRemaining = "0:00";
    [ObservableProperty] private string _nextTitle = "—";
    [ObservableProperty] private bool _nowIsUrgent;
    [ObservableProperty] private bool _nowIsPlaying;
    [ObservableProperty] private string _nowNotes = string.Empty;
    [ObservableProperty] private int _missingMediaCount;

    public MainViewModel(
        IServiceProvider services,
        IAudioEngine audio,
        IImportService import,
        IProjectService project,
        ISearchService search,
        ISettingsService settings,
        IHotkeyService hotkeys,
        IVideoPlayerService videoPlayer,
        IPreloadManager preload,
        ICrossfadeEngine crossfade,
        ILocalKaraokeServer localServer,
        IKaraokeTunnelService? tunnelService = null)
    {
        _services = services;
        _audio = audio;
        _import = import;
        _project = project;
        _search = search;
        Settings = settings;
        _hotkeys = hotkeys;
        _videoPlayer = videoPlayer;
        _preload = preload;
        _crossfade = crossfade;
        _localServer = localServer;
        _tunnel = tunnelService;

        _hotkeys.HotkeyPressed += OnHotkeyPressed;

        _autoSaveTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _autoSaveTimer.Tick += async (_, _) => await AutoSaveAsync();

        _nowNextTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _nowNextTimer.Tick += (_, _) => RefreshNowNextBar();
        _nowNextTimer.Start();

        _videoPlayer.OutputStateChanged += OnVideoOutputStateChanged;
        _localServer.RemoteClientsChanged += OnLocalServerRemoteClientsChanged;
        _localServer.PlaybackCommandDispatched += OnLocalServerPlaybackCommandDispatched;
        _localServer.PersistedKaraokeStateChanged += OnLocalServerPersistedStateChanged;
        _localServer.WebSoundEffectsChanged += OnLocalServerWebSoundEffectsChanged;
        if (_tunnel is not null)
            _tunnel.StateChanged += OnKaraokeTunnelStateChanged;
        Playlists.CollectionChanged += OnPlaylistsCollectionChanged;
        Settings.SettingsChanged += OnSettingsServiceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        InitializeShowDeck();
        LoadVideoScreens();
        InitializationTask = InitializeAsync();
    }

    private void OnLocalServerPersistedStateChanged(object? sender, EventArgs e)
        => ScheduleProjectAutoSave();

    private void OnLocalServerWebSoundEffectsChanged(System.Text.Json.Nodes.JsonNode? _)
        => ScheduleProjectAutoSave();

    private void OnPlaylistsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (PlaylistViewModel oldPvm in e.OldItems)
                DetachPlaylistTracking(oldPvm);
        }
        if (e.NewItems is not null)
        {
            foreach (PlaylistViewModel newPvm in e.NewItems)
                AttachPlaylistTracking(newPvm);
        }
        ScheduleProjectAutoSave();
    }

    private void AttachPlaylistTracking(PlaylistViewModel pvm)
    {
        if (_trackedPlaylists.Contains(pvm)) return;
        _trackedPlaylists.Add(pvm);
        pvm.PropertyChanged += OnTrackedPlaylistPropertyChanged;
        pvm.Cues.CollectionChanged += OnPlaylistCuesCollectionChanged;
    }

    private void DetachPlaylistTracking(PlaylistViewModel pvm)
    {
        if (_trackedPlaylists.Remove(pvm))
        {
            pvm.PropertyChanged -= OnTrackedPlaylistPropertyChanged;
            pvm.Cues.CollectionChanged -= OnPlaylistCuesCollectionChanged;
        }
    }

    private void OnTrackedPlaylistPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistViewModel.Name))
            ScheduleProjectAutoSave();
    }

    private void OnPlaylistCuesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => ScheduleProjectAutoSave();

    private void OnCueSettingsEdited(object? sender, EventArgs e)
        => ScheduleProjectAutoSave();

    private void OnSettingsServiceChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        void Apply()
        {
            var s = Settings.Current;
            // Only apply saved MasterVolume when Windows Core Audio is unavailable;
            // otherwise WindowsSystemVolumeMonitor keeps OS & slider synced without surprise volume jumps/unmutes on Settings save/import.
            if (!WindowsAudioOutputService.TryGetEndpointVolume(s.KaraokeAudioEndpointId, out _, out _)
                && Math.Abs(MasterVolume - s.MasterVolume) > 0.004)
            {
                MasterVolume = s.MasterVolume;
            }
            if (s.AutoSaveEnabled && !_autoSaveTimer.IsEnabled)
                _autoSaveTimer.Start();
            else if (!s.AutoSaveEnabled && _autoSaveTimer.IsEnabled)
                _autoSaveTimer.Stop();

            ApplyKeepAwakeSetting(s.KeepAwakeDuringShow);
            _videoPlayer.ApplyStagePreferences(s.EventBackdropStretchMode, s.EventMarqueeSpeed, s.EventMarqueeSize);

            OnPropertyChanged(nameof(AllowLanRemoteAccess));
            bool roomChanged = false;
            if (!string.IsNullOrWhiteSpace(s.KaraokeSessionId) &&
                !string.Equals(KaraokeSessionId?.Trim(), s.KaraokeSessionId.Trim(), StringComparison.Ordinal))
            {
                KaraokeSessionId = s.KaraokeSessionId.Trim();
                roomChanged = true;
            }
            if (!string.Equals(KaraokeSessionPassword?.Trim() ?? string.Empty, s.KaraokeSessionPassword?.Trim() ?? string.Empty, StringComparison.Ordinal))
            {
                KaraokeSessionPassword = s.KaraokeSessionPassword?.Trim() ?? string.Empty;
                roomChanged = true;
            }
            if (roomChanged)
            {
                RebuildKaraokeUrls(commitToHub: true);
                RefreshKaraokeStatusUi();
                KaraokeUrlsChanged?.Invoke(this, EventArgs.Empty);
            }
            _ = ApplyEmbeddedServerSettingAsync(s);
            if (_localServer.IsRunning)
                _ = _localServer.BroadcastGuestPolicyAsync();
            SyncSoundEffectsFromSettings();
            if (_isInitialized && !_suppressProjectAutoSave)
                ScheduleProjectAutoSave();
        }
        if (dispatcher.CheckAccess()) Apply();
        else dispatcher.BeginInvoke(Apply);
    }

    private async Task InitializeAsync()
    {
        _suppressProjectAutoSave = true;
        try
        {
            await Settings.LoadAsync();

            var startupPath = ResolveStartupProjectPath();
            ProjectModel? startupProject = null;
            if (!string.IsNullOrWhiteSpace(startupPath))
                startupProject = await _project.OpenAsync(startupPath);

            if (startupProject is not null)
            {
                await LoadProjectIntoGridAsync(startupProject, isStartupRestore: true);
                ProjectName = string.IsNullOrWhiteSpace(startupProject.Name) ? ProjectName : startupProject.Name;
            }
            else
            {
                _project.EnsureTargetFilePath();
            }

            ApplySettingsToRuntimeState(applySafeStartupVolume: Settings.Current.UseSafeStartupVolume);

            // Karaoke-only shell: keep legacy playlists in storage, but always operate from Karaoke.
            EnsureDefaultPlaylists();
            ValidateAllMedia();
            SyncSoundEffectsFromSettings();

            if (startupProject is null && !string.IsNullOrWhiteSpace(_project.CurrentFilePath) && !File.Exists(_project.CurrentFilePath))
            {
                SyncProjectModel();
                await _project.SaveAsync();
            }
        }
        finally
        {
            _suppressProjectAutoSave = false;
            _isInitialized = true;
        }

        var screens = VideoScreens.Count;
        var apiNote = _localServer.IsRunning ? $"API cục bộ :{_localServer.Port}" : "Remote API";
        StatusMessage = screens >= 2
            ? $"Sẵn sàng · {apiNote} · Màn chiếu: {SelectedVideoScreen?.ShortName ?? "M2"}"
            : $"Sẵn sàng · {apiNote} · Chế độ 1 màn hình";
        if (MissingMediaCount > 0)
            StatusMessage += $" · ⚠ {MissingMediaCount} file thiếu";
        RefreshOutputStatus();
    }

    private string? ResolveStartupProjectPath()
    {
        var lastPath = Settings.Current.LastProjectPath;
        if (!string.IsNullOrWhiteSpace(lastPath) && File.Exists(lastPath))
            return lastPath;

        var defaultPath = _project.DefaultAutoSavePath;
        if (!string.IsNullOrWhiteSpace(defaultPath) && File.Exists(defaultPath))
            return defaultPath;

        return null;
    }

    private void ApplySettingsToRuntimeState(bool applySafeStartupVolume)
    {
        _audio.ConfigureBuffer(Settings.Current.AudioBufferMs);
        if (applySafeStartupVolume && Settings.Current.UseSafeStartupVolume)
        {
            var safeVol = Math.Clamp(Settings.Current.SafeStartupVolumePercent, 10, 100) / 100.0;
            MasterVolume = safeVol;
            WindowsAudioOutputService.TrySetEndpointVolume(
                Settings.Current.KaraokeAudioEndpointId, safeVol, unmuteIfPositive: false);
        }
        else if (WindowsAudioOutputService.TryGetEndpointVolume(
            Settings.Current.KaraokeAudioEndpointId, out var systemVol, out _))
        {
            MasterVolume = systemVol;
        }
        else
        {
            MasterVolume = Settings.Current.MasterVolume;
        }
        AudioBusVolume = Settings.Current.AudioBusVolume;
        VideoBusVolume = Settings.Current.VideoBusVolume;
        KaraokeBusVolume = Settings.Current.KaraokeBusVolume;
        ApplyBusVolumes();
        ApplyKeepAwakeSetting(Settings.Current.KeepAwakeDuringShow);
        _videoPlayer.ApplyStagePreferences(
            Settings.Current.EventBackdropStretchMode,
            Settings.Current.EventMarqueeSpeed,
            Settings.Current.EventMarqueeSize);

        // Re-pick screen after settings loaded (LoadVideoScreens ran early with defaults)
        LoadVideoScreens();
        LoadLedProfiles();

        if (Settings.Current.AutoSaveEnabled && !_autoSaveTimer.IsEnabled)
            _autoSaveTimer.Start();
        else if (!Settings.Current.AutoSaveEnabled && _autoSaveTimer.IsEnabled)
            _autoSaveTimer.Stop();

        // Karaoke session & password đã lưu
        KaraokeDefaultSessionId = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultSessionId) ? "MIXH88" : Settings.Current.KaraokeDefaultSessionId;
        KaraokeDefaultPassword = string.IsNullOrWhiteSpace(Settings.Current.KaraokeDefaultPassword) ? "1234" : Settings.Current.KaraokeDefaultPassword;
        IsUsingDefaultSession = Settings.Current.KaraokeUseDefaultSession;
        if (IsUsingDefaultSession)
        {
            KaraokeSessionId = KaraokeDefaultSessionId;
            KaraokeSessionPassword = KaraokeDefaultPassword;
        }
        else
        {
            KaraokeSessionId = string.IsNullOrWhiteSpace(Settings.Current.KaraokeSessionId) ? KaraokeDefaultSessionId : Settings.Current.KaraokeSessionId;
            KaraokeSessionPassword = string.IsNullOrWhiteSpace(Settings.Current.KaraokeSessionPassword) ? KaraokeDefaultPassword : Settings.Current.KaraokeSessionPassword;
        }

        if (!Settings.Current.KaraokeSafeTakeDefaultsApplied)
        {
            Settings.Current.KaraokeAutoNextEnabled = false;
            Settings.Current.KaraokeSafeTakeDefaultsApplied = true;
            _ = Settings.SaveAsync();
        }
        KaraokeAutoNextEnabled = Settings.Current.KaraokeAutoNextEnabled;
        _lastAppliedEmbeddedPort = Math.Clamp(Settings.Current.EmbeddedKaraokePort, 1024, 65535);
        _lastAppliedAllowLan = Settings.Current.AllowLanRemoteAccess;
        OnPropertyChanged(nameof(IsEmbeddedServerRunning));
        OnPropertyChanged(nameof(EmbeddedServerPort));
        OnPropertyChanged(nameof(AllowLanRemoteAccess));
        OnPropertyChanged(nameof(EmbeddedServerBadgeText));
        RebuildKaraokeUrls(commitToHub: true);

        // Test 1 màn: auto ON nếu chỉ 1 monitor hoặc đã lưu setting
        IsKaraokeSingleScreenTest = Settings.Current.KaraokeSingleScreenTest || VideoScreens.Count <= 1;
        RefreshKaraokeSingleScreenTestLabel();
        RefreshKaraokeStatusUi();
    }

    // ─── Commands & Guarding ──────────────────────────────────────

    private bool GuardIfLocked(string action)
    {
        if (!IsLiveLocked) return false;
        StatusMessage = $"Đang khóa live — không {action}";
        return true;
    }

    public bool CanMutateShowConfiguration(string action) => !GuardIfLocked(action);

    partial void OnIsLiveModeChanged(bool value)
    {
        SleepPreventer.SetActive(value);

        if (value)
        {
            IsEditMode = false;
            ValidateAllMedia();
            StatusMessage = MissingMediaCount > 0
                ? $"LIVE · ⚠ {MissingMediaCount} file thiếu — kiểm tra USB"
                : "LIVE MODE — GO · Space · L = khóa · không sleep";
        }
        else
        {
            StatusMessage = "Thoát Live mode";
        }
        RefreshNowNextBar();
    }

    partial void OnIsLiveLockedChanged(bool value)
    {
        IsShowConfigurationEnabled = !value;
        if (value)
        {
            IsEditMode = false;
            Volatile.Read(ref _importCts)?.Cancel();
        }
        StatusMessage = value
            ? "🔒 SHOW LOCK — chỉ vận hành, không sửa cấu hình"
            : "Mở khóa — có thể edit lại";
    }

    [RelayCommand]
    private void ToggleLiveMode() => IsLiveMode = !IsLiveMode;

    [RelayCommand]
    private void ToggleLiveLock() => IsLiveLocked = !IsLiveLocked;

    /// <summary>Quét toàn bộ cue — đánh dấu file thiếu (USB rút, path đổi).</summary>
    [RelayCommand]
    private void ValidateAllMedia()
    {
        foreach (var p in Playlists)
        {
            foreach (var c in p.Cues)
                c.RefreshMediaStatus();
        }

        int missing = Playlists.SelectMany(p => p.Cues)
            .Count(c => !string.IsNullOrWhiteSpace(c.Model.FilePath) && c.IsMediaMissing);

        MissingMediaCount = missing;
        StatusMessage = missing == 0
            ? "✓ Media OK — tất cả file có trên đĩa"
            : $"⚠ {missing} cue thiếu file — cắm USB / Locate";
    }

    /// <summary>Export setlist TXT/CSV cho MC / đạo diễn.</summary>
    [RelayCommand]
    private async Task ExportSetlistAsync()
    {
        if (GuardIfLocked("export setlist")) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export setlist",
            Filter = "Text (*.txt)|*.txt|CSV (*.csv)|*.csv",
            FileName = $"{SanitizeFileName(ProjectName)}_setlist",
            DefaultExt = ".txt"
        };
        if (dlg.ShowDialog() != true) return;

        bool csv = dlg.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        var now = DateTime.Now;

        if (csv)
        {
            sb.AppendLine("Playlist,No,Title,Artist,Duration,Hotkey,Notes,File,Status");
        }
        else
        {
            sb.AppendLine($"SETLIST — {ProjectName}");
            sb.AppendLine($"Xuất: {now:yyyy-MM-dd HH:mm}");
            sb.AppendLine(new string('=', 48));
        }

        foreach (var pl in Playlists.Where(p => !p.IsKaraoke))
        {
            if (!csv)
            {
                sb.AppendLine();
                sb.AppendLine($"## {pl.Name} ({pl.Type})");
                sb.AppendLine(new string('-', 40));
            }

            int n = 0;
            foreach (var c in pl.Cues)
            {
                n++;
                c.RefreshMediaStatus();
                string status = string.IsNullOrWhiteSpace(c.Model.FilePath) ? "empty"
                    : c.IsMediaMissing ? "MISSING" : "ok";
                string notes = (c.Notes ?? "").Replace("\r", " ").Replace("\n", " ");
                string file = c.Model.FilePath ?? "";
                string dur = c.Duration;

                if (csv)
                {
                    sb.AppendLine(string.Join(",",
                        Csv(pl.Name), n, Csv(c.Title), Csv(c.Artist), Csv(dur),
                        Csv(c.HotkeyText), Csv(notes), Csv(file), status));
                }
                else
                {
                    sb.AppendLine($"{n,2}. {c.Title}");
                    if (!string.IsNullOrWhiteSpace(c.Artist))
                        sb.AppendLine($"     Artist : {c.Artist}");
                    sb.AppendLine($"     Time   : {dur}    Hotkey: {c.HotkeyText}");
                    if (!string.IsNullOrWhiteSpace(notes))
                        sb.AppendLine($"     Note   : {notes}");
                    if (status == "MISSING")
                        sb.AppendLine($"     ⚠ FILE THIẾU: {file}");
                    else if (!string.IsNullOrWhiteSpace(file))
                        sb.AppendLine($"     File   : {Path.GetFileName(file)}");
                }
            }
        }

        if (!csv)
        {
            sb.AppendLine();
            sb.AppendLine(new string('=', 48));
            sb.AppendLine("7zyx Media — setlist export");
        }

        await File.WriteAllTextAsync(dlg.FileName, sb.ToString(), Encoding.UTF8);
        StatusMessage = $"Đã export setlist: {Path.GetFileName(dlg.FileName)}";
    }

    private static string Csv(string? s)
    {
        s ??= "";
        if (s.Contains('"') || s.Contains(',') || s.Contains('\n'))
            return $"\"{s.Replace("\"", "\"\"")}\"";
        return s;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "show" : name.Trim();
    }

    private void RefreshNowNextBar()
    {
        var playlist = SelectedPlaylist;
        if (playlist is null || playlist.IsKaraoke)
        {
            CueCardViewModel? any = null;
            foreach (var p in Playlists)
            {
                if (p.Cues.Count == 0) continue;
                foreach (var c in p.Cues)
                {
                    if (c.IsPlaying || c.IsPaused)
                    {
                        any = c;
                        break;
                    }
                }
                if (any is not null) break;
            }
            if (any is null)
            {
                if (NowTitle != "—") NowTitle = "—";
                if (NowRemaining != "0:00") NowRemaining = "0:00";
                if (NextTitle != "—") NextTitle = "—";
                if (NowNotes.Length != 0) NowNotes = string.Empty;
                if (NowIsUrgent) NowIsUrgent = false;
                if (NowIsPlaying) NowIsPlaying = false;
                return;
            }
            ApplyNowNextFromCue(any, FindNextPlayableCue(any));
            return;
        }

        var current = playlist.Cues.FirstOrDefault(c => c.IsPlaying)
                      ?? playlist.Cues.FirstOrDefault(c => c.IsPaused);
        if (current is null)
        {
            var standby = ResolveStandbyCue(playlist, null);
            NowTitle = "Chưa phát";
            NowRemaining = "—";
            NextTitle = standby?.Title ?? "Chọn một cue";
            NowNotes = standby?.Notes?.Trim() ?? string.Empty;
            NowIsUrgent = false;
            NowIsPlaying = false;
            return;
        }

        var standbyCue = SelectedCue is not null
                         && playlist.Cues.Contains(SelectedCue)
                         && !ReferenceEquals(SelectedCue, current)
            ? SelectedCue
            : FindNextPlayableInPlaylist(playlist, current);
        ApplyNowNextFromCue(current, standbyCue);
    }

    private void ApplyNowNextFromCue(CueCardViewModel current, CueCardViewModel? next)
    {
        NowTitle = current.IsPaused ? $"⏸ {current.Title}" : current.Title;
        var rem = current.Remaining?.TrimStart('-') ?? "0:00";
        NowRemaining = rem;
        NextTitle = next?.Title ?? "(hết playlist)";
        NowIsPlaying = current.IsPlaying;
        NowNotes = string.IsNullOrWhiteSpace(current.Notes) ? string.Empty : current.Notes!.Trim();
        NowIsUrgent = current.IsPlaying && TryParseRemainingSeconds(rem, out var sec) && sec <= 15;
    }

    private static bool TryParseRemainingSeconds(string rem, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(rem) || rem == "—") return false;
        var parts = rem.Split(':');
        try
        {
            if (parts.Length == 2)
            {
                seconds = int.Parse(parts[0]) * 60 + int.Parse(parts[1]);
                return true;
            }
            if (parts.Length == 3)
            {
                seconds = int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60 + int.Parse(parts[2]);
                return true;
            }
        }
        catch { /* ignore */ }
        return false;
    }

    [RelayCommand]
    private async Task AddMediaAsync()
    {
        if (GuardIfLocked("thêm media")) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Thêm media",
            Filter = "Media hỗ trợ|*.mp3;*.wav;*.flac;*.aac;*.m4a;*.aiff;*.aif;*.ogg;*.opus;*.wma;*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.m4v;*.jpg;*.jpeg;*.png;*.bmp;*.gif|Tất cả file|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;
        await ImportMediaAutomaticallyAsync(dlg.FileNames);
    }

    [RelayCommand]
    private async Task AddAudioAsync()
    {
        if (GuardIfLocked("thêm audio")) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add Audio Files",
            Filter = "Audio Files|*.mp3;*.wav;*.flac;*.aac;*.m4a;*.aiff;*.aif;*.ogg;*.opus;*.wma|All Files|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;
        var playlist = EnsurePlaylistType(PlaylistType.Audio);
        await ImportIntoPlaylistAsync(dlg.FileNames, playlist);
    }

    [RelayCommand]
    private async Task AddVideoAsync()
    {
        if (GuardIfLocked("thêm video")) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add Video / Image Files",
            Filter = "Media Files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.m4v;*.jpg;*.jpeg;*.png;*.bmp;*.gif|Video Files|*.mp4;*.mkv;*.avi;*.mov;*.wmv;*.m4v|Image Files|*.jpg;*.jpeg;*.png;*.bmp;*.gif|All Files|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;
        var playlist = EnsurePlaylistType(PlaylistType.Video);
        await ImportIntoPlaylistAsync(dlg.FileNames, playlist);
    }

    [RelayCommand]
    private async Task AddPhotoAsync()
    {
        if (GuardIfLocked("thêm ảnh")) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add Photo Files",
            Filter = "Image Files|*.jpg;*.jpeg;*.png;*.bmp;*.gif|All Files|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != true) return;
        var playlist = EnsurePlaylistType(PlaylistType.Video);
        await ImportIntoPlaylistAsync(dlg.FileNames, playlist);
    }

    private PlaylistViewModel EnsurePlaylistType(PlaylistType type, bool select = true)
    {
        var playlist = SelectedPlaylist?.Type == type
            ? SelectedPlaylist
            : Playlists.FirstOrDefault(p => p.Type == type);

        if (playlist is null)
        {
            var model = new PlaylistModel
            {
                Name = type == PlaylistType.Video
                    ? $"Video Playlist {Playlists.Count(p => p.Type == PlaylistType.Video) + 1}"
                    : $"Audio Playlist {Playlists.Count(p => p.Type == PlaylistType.Audio) + 1}",
                Type = type
            };
            playlist = new PlaylistViewModel(model);
            Playlists.Add(playlist);
        }

        if (select)
            SelectedPlaylist = playlist;

        return playlist;
    }

    [RelayCommand]
    private void OpenKaraoke()
    {
        EnsureKaraokeTab(select: true);
    }

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        if (GuardIfLocked("import folder")) return;
        var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select folder to import",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        await ImportMediaAutomaticallyAsync(new[] { dlg.SelectedPath });
    }

    [RelayCommand]
    private async Task SaveProjectAsync()
    {
        _project.EnsureTargetFilePath();
        if (string.IsNullOrEmpty(_project.CurrentFilePath))
        {
            await SaveProjectAsAsync();
            return;
        }
        SyncProjectModel();
        await _projectSaveGate.WaitAsync();
        try
        {
            await _project.SaveAsync();
        }
        finally
        {
            _projectSaveGate.Release();
        }
        RememberRecentProject(_project.CurrentFilePath);
        StatusMessage = $"Đã lưu: {Path.GetFileName(_project.CurrentFilePath)}";
    }

    [RelayCommand]
    private async Task SaveProjectAsAsync()
    {
        var initialDir = ResolveProjectDialogInitialDirectory(
            _project.CurrentFilePath,
            Settings.Current.LastProjectPath,
            _project.DefaultAutoSavePath);
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Lưu tệp dự án .7zyx",
            Filter = "Show Cue Project (*.7zyx)|*.7zyx",
            DefaultExt = ".7zyx",
            AddExtension = true,
            FileName = BuildDefaultProjectFileName(ProjectName)
        };
        if (!string.IsNullOrWhiteSpace(initialDir))
            dlg.InitialDirectory = initialDir;
        if (dlg.ShowDialog() != true) return;

        CancelPendingProjectAutoSave();
        SyncProjectModel();
        await _projectSaveGate.WaitAsync();
        try
        {
            await _project.SaveAsAsync(dlg.FileName);
        }
        finally
        {
            _projectSaveGate.Release();
        }
        ProjectName = Path.GetFileNameWithoutExtension(dlg.FileName);
        RememberRecentProject(dlg.FileName);
        StatusMessage = $"Đã lưu tệp dự án: {Path.GetFileName(dlg.FileName)}";
    }

    [RelayCommand]
    private async Task OpenProjectAsync()
    {
        if (GuardIfLocked("open project")) return;
        var initialDir = ResolveProjectDialogInitialDirectory(
            _project.CurrentFilePath,
            Settings.Current.LastProjectPath,
            _project.DefaultAutoSavePath);
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Mở tệp dự án .7zyx",
            Filter = "Show Cue Project (*.7zyx)|*.7zyx|All Files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(initialDir))
            dlg.InitialDirectory = initialDir;
        if (dlg.ShowDialog() != true) return;

        CancelPendingProjectAutoSave();
        var proj = await _project.OpenAsync(dlg.FileName);
        if (proj is null)
        {
            StatusMessage = $"Không mở được tệp dự án: {Path.GetFileName(dlg.FileName)}";
            return;
        }
        await LoadProjectIntoGridAsync(proj, isStartupRestore: false);
        ProjectName = proj.Name;
        RememberRecentProject(dlg.FileName);
        StatusMessage = $"Đã mở dự án: {proj.Name}";
    }

    internal static string BuildDefaultProjectFileName(string? projectName)
    {
        var baseName = string.IsNullOrWhiteSpace(projectName) ? "ShowCueProject" : projectName.Trim();
        foreach (var ch in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(ch, '_');
        if (baseName.EndsWith(".7zyx", StringComparison.OrdinalIgnoreCase))
            baseName = baseName[..^5];
        return string.IsNullOrWhiteSpace(baseName) ? "ShowCueProject.7zyx" : $"{baseName}.7zyx";
    }

    internal static string? ResolveProjectDialogInitialDirectory(
        string? currentFilePath,
        string? lastProjectPath,
        string? defaultAutoSavePath)
    {
        foreach (var candidate in new[] { currentFilePath, lastProjectPath })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            if (!string.IsNullOrWhiteSpace(defaultAutoSavePath) &&
                string.Equals(
                    Path.GetFullPath(candidate),
                    Path.GetFullPath(defaultAutoSavePath),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var dir = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                return dir;
        }

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return !string.IsNullOrWhiteSpace(docs) && Directory.Exists(docs) ? docs : null;
    }

    private void RememberRecentProject(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        Settings.Current.LastProjectPath = path;
        var list = Settings.Current.RecentProjects ?? new List<string>();
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        if (list.Count > 12) list = list.Take(12).ToList();
        Settings.Current.RecentProjects = list;
        _ = Settings.SaveAsync();
    }

    [RelayCommand]
    private void DeleteEmpty()
    {
        if (GuardIfLocked("xóa cue trống")) return;
        if (SelectedPlaylist is null) return;
        var empty = SelectedPlaylist.Cues.Where(c => string.IsNullOrEmpty(c.Model.FilePath)).ToList();
        foreach (var c in empty) { DetachAndDisposeCue(c); SelectedPlaylist.Cues.Remove(c); }
        if (SelectedCue is not null && empty.Contains(SelectedCue))
            SelectedCue = null;
        RefreshFilter();
        StatusMessage = $"Đã xóa {empty.Count} cue trống";
    }

    [RelayCommand]
    private void DeleteAll()
    {
        if (GuardIfLocked("xóa tất cả cue")) return;
        if (SelectedPlaylist is null) return;
        var result = MessageBox.Show("Delete all cue cards in this playlist?", "Confirm",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;
        ProtectProgramBeforeRemoving(SelectedPlaylist.Cues);
        foreach (var c in SelectedPlaylist.Cues) DetachAndDisposeCue(c);
        SelectedPlaylist.Cues.Clear();
        SelectedCue = null;
        FilteredCues.Clear();
        RefreshMixerInputs();
        RefreshNowNextBar();
        StatusMessage = "Đã xóa toàn bộ cue trong tab";
    }

    [RelayCommand]
    private void AddEmptyCue()
    {
        if (GuardIfLocked("thêm cue")) return;
        if (SelectedPlaylist is null) return;
        var model = new CueModel
        {
            SortOrder = SelectedPlaylist.Cues.Count,
            Title = $"Cue {SelectedPlaylist.Cues.Count + 1}",
            PlaylistId = SelectedPlaylist.Model.Id.ToString(),
            ColorHex = SelectedPlaylist.Type == PlaylistType.Video ? "#FF5252" : "#6C63FF"
        };
        SelectedPlaylist.Cues.Add(CreateCueVm(model));
        RefreshFilter();
    }

    [RelayCommand]
    private void AddPlaylist()
    {
        if (GuardIfLocked("thêm playlist")) return;
        var pm = new PlaylistModel { Name = $"Audio Playlist {Playlists.Count(p => p.Type == PlaylistType.Audio) + 1}", Type = PlaylistType.Audio };
        var pvm = new PlaylistViewModel(pm);
        Playlists.Add(pvm);
        SelectedPlaylist = pvm;
    }

    [RelayCommand]
    private void AddVideoPlaylist()
    {
        if (GuardIfLocked("thêm playlist")) return;
        var pm = new PlaylistModel { Name = $"Video Playlist {Playlists.Count(p => p.Type == PlaylistType.Video) + 1}", Type = PlaylistType.Video };
        var pvm = new PlaylistViewModel(pm);
        Playlists.Add(pvm);
        SelectedPlaylist = pvm;
    }

    [RelayCommand]
    private void RemovePlaylist(PlaylistViewModel? pvm)
    {
        if (GuardIfLocked("xóa playlist")) return;
        if (pvm is null) return;
        if (Playlists.Count == 1)
        {
            MessageBox.Show("Cannot delete the last playlist.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var result = MessageBox.Show($"Are you sure you want to delete the playlist '{pvm.Name}' and all its cues? This action cannot be undone.", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result == MessageBoxResult.Yes)
        {
            if (pvm.IsKaraoke)
                KaraokeOutputStopRequested?.Invoke(this, EventArgs.Empty);

            ProtectProgramBeforeRemoving(pvm.Cues);
            foreach (var c in pvm.Cues) DetachAndDisposeCue(c);
            Playlists.Remove(pvm);
            if (SelectedPlaylist == pvm)
                SelectedPlaylist = Playlists.FirstOrDefault();
            RefreshMixerInputs();
        }
    }

    [RelayCommand]
    private void RenamePlaylist(PlaylistViewModel? pvm)
    {
        if (GuardIfLocked("đổi tên playlist")) return;
        if (pvm is null) return;
        var dlg = new Controls.Dialogs.InputDialog("Rename Playlist", "Enter new name:", pvm.Name)
        {
            Owner = Application.Current?.MainWindow
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Result))
        {
            pvm.Name = dlg.Result;
            pvm.Model.Name = dlg.Result;
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        if (GuardIfLocked("mở settings")) return;
        var win = new Views.SettingsView(_services.GetRequiredService<SettingsViewModel>())
        {
            Owner = Application.Current?.MainWindow
        };
        _hotkeys.IsSuspended = true;
        try
        {
            win.ShowDialog();
        }
        finally
        {
            _hotkeys.IsSuspended = false;
        }
    }

    // ─── Public Helpers ───────────────────────────────────────────

    public void RemoveCue(CueCardViewModel vm)
    {
        if (GuardIfLocked("xóa cue")) return;
        if (SelectedPlaylist is null) return;
        ProtectProgramBeforeRemoving(new[] { vm });
        var removedIndex = SelectedPlaylist.Cues.IndexOf(vm);
        bool wasSelected = ReferenceEquals(SelectedCue, vm);
        if (ReferenceEquals(_lastPlayedCue, vm))
            _lastPlayedCue = null;
        DetachAndDisposeCue(vm);
        SelectedPlaylist.Cues.Remove(vm);
        if (wasSelected)
        {
            SelectedCue = SelectedPlaylist.Cues
                .Skip(Math.Max(0, removedIndex))
                .FirstOrDefault(IsCuePlayable)
                ?? SelectedPlaylist.Cues
                    .Take(Math.Max(0, removedIndex))
                    .LastOrDefault(IsCuePlayable);
        }
        RefreshFilter();
        RefreshNowNextBar();
        StatusMessage = $"Đã xóa: {vm.Title}";
    }

    private void ProtectProgramBeforeRemoving(IEnumerable<CueCardViewModel> cues)
    {
        var removing = cues.ToHashSet();
        if (removing.Count == 0) return;

        bool invalidated = false;
        if (MixerPreviewInput is not null && removing.Contains(MixerPreviewInput))
        {
            MixerPreviewInput = null;
            InvalidateMixerTake();
            invalidated = true;
        }
        if (MixerProgramInput is not null && removing.Contains(MixerProgramInput))
        {
            MixerProgramInput = null;
            if (!invalidated) InvalidateMixerTake();
            invalidated = true;
        }

        bool removesPendingTakeCue =
            (_mixerTakeTargetId is Guid targetId && removing.Any(cue => cue.Model.Id == targetId)) ||
            (_mixerStartingCueId is Guid startingId && removing.Any(cue => cue.Model.Id == startingId));
        if (removesPendingTakeCue)
        {
            if (!invalidated) InvalidateMixerTake();
            invalidated = true;
            if (_videoPlayer.IsOutputArmed)
            {
                _videoPlayer.ShowSafeScene(Settings.Current.EmergencySafeSceneImagePath);
                IsSafeScene = _videoPlayer.IsSafeScene;
                StatusMessage = "Pending Program source removed · SAFE SCENE";
            }
        }

        if (_videoPlayer.ActiveOwnerId is not Guid ownerId ||
            !removing.Any(cue => cue.Model.Id == ownerId))
            return;

        if (!invalidated) InvalidateMixerTake();
        _videoPlayer.ShowSafeScene(Settings.Current.EmergencySafeSceneImagePath);
        IsSafeScene = _videoPlayer.IsSafeScene;
        StatusMessage = "Program source removed · SAFE SCENE";
    }

    public void DuplicateCue(CueCardViewModel source)
    {
        if (GuardIfLocked("duplicate cue")) return;
        if (SelectedPlaylist is null) return;
        var model = new CueModel
        {
            Title = source.Model.Title + " (copy)",
            Artist = source.Model.Artist,
            FilePath = source.Model.FilePath,
            Volume = source.Model.Volume,
            IsLooping = source.Model.IsLooping,
            ColorHex = source.Model.ColorHex,
            FadeInSeconds = source.Model.FadeInSeconds,
            FadeOutSeconds = source.Model.FadeOutSeconds,
            CueInPoint = source.Model.CueInPoint,
            CueOutPoint = source.Model.CueOutPoint,
            CrossfadeSeconds = source.Model.CrossfadeSeconds,
            PlaylistId = SelectedPlaylist.Model.Id.ToString(),
            SortOrder = SelectedPlaylist.Cues.Count
        };
        model.PlaybackMode = source.Model.PlaybackMode;
        SelectedPlaylist.Cues.Add(CreateCueVm(model));
        RefreshFilter();
    }

    // ─── Search ───────────────────────────────────────────────────

    partial void OnSearchTextChanged(string value)
    {
        RefreshFilter();
        SearchSuggestions.Clear();
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length < 2)
        {
            ShowSearchSuggestions = false;
            return;
        }

        foreach (var text in FilteredCues
                     .SelectMany(c => new[] { c.Title, c.Artist, c.Model.Album })
                     .Where(s => !string.IsNullOrWhiteSpace(s))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Take(8))
        {
            SearchSuggestions.Add(text);
        }
        ShowSearchSuggestions = SearchSuggestions.Count > 0;
    }

    partial void OnSelectedPlaylistChanged(PlaylistViewModel? value)
    {
        if (value is not null)
        {
            _project.Current.ActivePlaylistId = value.Model.Id.ToString();
            RefreshFilter();
            if (value.IsKaraoke)
                SelectedCue = null;
            else
                ResolveStandbyCue(value, value.Cues.FirstOrDefault(c => c.IsPlaying || c.IsPaused));
            RefreshNowNextBar();
            ScheduleProjectAutoSave();
        }
    }

    private void RefreshFilter()
    {
        RefreshMixerInputs();
        FilteredCues.Clear();
        if (SelectedPlaylist is null) return;

        var models = SelectedPlaylist.Cues.Select(c => c.Model).ToList();
        var results = _search.Search(models, SearchText);
        var resultIds = results.Select(m => m.Id).ToHashSet();
        foreach (var cue in SelectedPlaylist.Cues)
            if (resultIds.Contains(cue.Model.Id))
                FilteredCues.Add(cue);
    }

    // ─── Volume & Audio Devices ───────────────────────────────────

    partial void OnMasterVolumeChanged(double value)
    {
        Settings.Current.MasterVolume = Math.Clamp(value, 0, 1);
        ApplyBusVolumes();
        ScheduleRuntimeSettingsSave();
    }

    partial void OnAudioBusVolumeChanged(double value)
    {
        Settings.Current.AudioBusVolume = Math.Clamp(value, 0, 1);
        ApplyBusVolumes();
        ScheduleRuntimeSettingsSave();
    }

    partial void OnVideoBusVolumeChanged(double value)
    {
        Settings.Current.VideoBusVolume = Math.Clamp(value, 0, 1);
        ApplyBusVolumes();
        ScheduleRuntimeSettingsSave();
    }

    partial void OnKaraokeBusVolumeChanged(double value)
    {
        Settings.Current.KaraokeBusVolume = Math.Clamp(value, 0, 1);
        ScheduleRuntimeSettingsSave();
    }

    private void ScheduleRuntimeSettingsSave()
    {
        if (!_isInitialized || _suppressProjectAutoSave || _disposed) return;
        _ = Settings.SaveDebouncedAsync();
    }

    private void ApplyBusVolumes()
    {
        // Thanh ÂM LƯỢNG điều khiển trực tiếp âm lượng máy tính (Windows Core Audio),
        // nên không nhân thêm MasterVolume lần 2 để tránh bị giảm âm lượng kép.
        _videoPlayer.SetMasterVolume(Math.Clamp(VideoBusVolume, 0, 1));
    }

    partial void OnSelectedDeviceChanged(AudioDeviceInfo? value)
    {
        if (value is null) return;
        if (IsLiveLocked)
        {
            var current = OutputDevices.FirstOrDefault(device => device.Index == _audio.CurrentDeviceIndex)
                          ?? OutputDevices.FirstOrDefault(device => device.IsDefault);
            if (!ReferenceEquals(SelectedDevice, current))
                SelectedDevice = current;
            GuardIfLocked("đổi thiết bị audio");
            return;
        }
        _audio.SwitchDevice(value.Index);
        Settings.Current.AudioDeviceIndex = value.Index;
        Settings.Current.AudioDeviceName = value.Name;
        ScheduleRuntimeSettingsSave();
    }

    // ─── Drag & Drop / Import ─────────────────────────────────────

    public async Task HandleDropAsync(string[] paths)
    {
        if (GuardIfLocked("thêm media bằng kéo thả")) return;
        await ImportMediaAutomaticallyAsync(paths);
    }

    private async Task ImportMediaAutomaticallyAsync(IEnumerable<string> paths)
    {
        var requestedPaths = paths.ToArray();
        await RunImportOperationAsync(async ct =>
        {
            var allPaths = requestedPaths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var folders = allPaths.Where(Directory.Exists).ToArray();
            var files = allPaths.Where(File.Exists).Where(MetadataService.IsSupported).ToArray();
            var audioPaths = folders
                .Concat(files.Where(path => !MetadataService.IsVideoFormat(path)))
                .ToArray();
            var videoPaths = folders
                .Concat(files.Where(MetadataService.IsVideoFormat))
                .ToArray();

            if (audioPaths.Length == 0 && videoPaths.Length == 0)
            {
                StatusMessage = "Không có file media được hỗ trợ";
                return;
            }

            var originalPlaylist = SelectedPlaylist;
            var existingAudio = Playlists.FirstOrDefault(p => p.Type == PlaylistType.Audio);
            var existingVideo = Playlists.FirstOrDefault(p => p.Type == PlaylistType.Video);
            var audioTarget = audioPaths.Length > 0 ? EnsurePlaylistType(PlaylistType.Audio, select: false) : null;
            var videoTarget = videoPaths.Length > 0 ? EnsurePlaylistType(PlaylistType.Video, select: false) : null;

            int audioCount = 0;
            int videoCount = 0;
            try
            {
                audioCount = audioTarget is null ? 0 : await ImportFilesCoreAsync(audioPaths, audioTarget, ct);
                ct.ThrowIfCancellationRequested();
                videoCount = videoTarget is null ? 0 : await ImportFilesCoreAsync(videoPaths, videoTarget, ct);
                ct.ThrowIfCancellationRequested();
            }
            finally
            {
                bool selectedPlaylistRemoved = false;
                if (existingAudio is null && audioTarget is not null && audioTarget.Cues.Count == 0)
                {
                    selectedPlaylistRemoved |= ReferenceEquals(SelectedPlaylist, audioTarget);
                    Playlists.Remove(audioTarget);
                }
                if (existingVideo is null && videoTarget is not null && videoTarget.Cues.Count == 0)
                {
                    selectedPlaylistRemoved |= ReferenceEquals(SelectedPlaylist, videoTarget);
                    Playlists.Remove(videoTarget);
                }
                if (selectedPlaylistRemoved)
                    SelectedPlaylist = originalPlaylist is not null && Playlists.Contains(originalPlaylist)
                        ? originalPlaylist
                        : Playlists.FirstOrDefault();
            }

            PlaylistViewModel? destination = null;
            if (originalPlaylist is not null
                && ((ReferenceEquals(originalPlaylist, audioTarget) && audioCount > 0)
                    || (ReferenceEquals(originalPlaylist, videoTarget) && videoCount > 0)))
            {
                destination = originalPlaylist;
            }
            else if (audioCount > 0 && videoCount == 0)
            {
                destination = audioTarget;
            }
            else if (videoCount > 0 && audioCount == 0)
            {
                destination = videoTarget;
            }
            else if (audioCount > 0 || videoCount > 0)
            {
                destination = audioTarget ?? videoTarget;
            }

            if (destination is not null && ReferenceEquals(SelectedPlaylist, originalPlaylist))
                SelectedPlaylist = destination;

            int total = audioCount + videoCount;
            StatusMessage = total > 0
                ? $"Đã thêm {total} media · Audio {audioCount} · Video/Ảnh {videoCount}"
                : "Không tìm thấy media phù hợp trong lựa chọn";
        });
    }

    private Task ImportIntoPlaylistAsync(IEnumerable<string> paths, PlaylistViewModel targetPlaylist)
    {
        var requestedPaths = paths.ToArray();
        return RunImportOperationAsync(async ct =>
        {
            int count = await ImportFilesCoreAsync(requestedPaths, targetPlaylist, ct);
            StatusMessage = count > 0
                ? $"Đã thêm {count} media vào {targetPlaylist.Name}"
                : "Không tìm thấy media phù hợp trong lựa chọn";
        });
    }

    private async Task RunImportOperationAsync(Func<CancellationToken, Task> operation)
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _importCts, cts);
        previous?.Cancel();
        bool entered = false;

        try
        {
            await _importGate.WaitAsync(cts.Token);
            entered = true;
            IsImporting = true;
            ImportProgress = 0;
            ImportCurrentFile = string.Empty;
            await operation(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(Volatile.Read(ref _importCts), cts))
                StatusMessage = $"Không thể thêm media: {ex.Message}";
        }
        finally
        {
            if (entered)
            {
                IsImporting = false;
                ImportCurrentFile = string.Empty;
                _importGate.Release();
            }
            Interlocked.CompareExchange(ref _importCts, null, cts);
            cts.Dispose();
        }
    }

    private async Task<int> ImportFilesCoreAsync(
        IEnumerable<string> paths,
        PlaylistViewModel targetPlaylist,
        CancellationToken ct)
    {
        int imported = 0;

        var progress = new Progress<ImportProgress>(p =>
        {
            if (ct.IsCancellationRequested) return;
            ImportProgress = p.Total > 0 ? (int)(p.Processed * 100.0 / p.Total) : 0;
            ImportTotal = p.Total;
            ImportCurrentFile = Path.GetFileName(p.CurrentFile);
            StatusMessage = p.IsComplete
                ? $"Đã đọc {p.Processed} file"
                : $"Đang thêm {p.Processed}/{p.Total}: {ImportCurrentFile}";
        });

        await foreach (var cue in _import.ImportAsync(paths, targetPlaylist.Type, progress, ct))
        {
            ct.ThrowIfCancellationRequested();
            Application.Current.Dispatcher.Invoke(() =>
            {
                if (ct.IsCancellationRequested || IsLiveLocked) return;
                cue.PlaylistId = targetPlaylist.Model.Id.ToString();

                var emptyCard = targetPlaylist.Cues.FirstOrDefault(c => string.IsNullOrEmpty(c.Model.FilePath));
                if (emptyCard is not null)
                {
                    cue.SortOrder = emptyCard.Model.SortOrder;
                    emptyCard.LoadModel(cue);
                }
                else
                {
                    cue.SortOrder = targetPlaylist.Cues.Count;
                    targetPlaylist.Cues.Add(CreateCueVm(cue));
                }
                imported++;
                if (ReferenceEquals(SelectedPlaylist, targetPlaylist))
                    RefreshFilter();
            });
        }

        Application.Current.Dispatcher.Invoke(RefreshMixerInputs);

        if (ReferenceEquals(SelectedPlaylist, targetPlaylist))
        {
            ResolveStandbyCue(targetPlaylist, targetPlaylist.Cues.FirstOrDefault(c => c.IsPlaying || c.IsPaused));
            RefreshNowNextBar();
        }
        return imported;
    }

    // ─── Hotkeys ──────────────────────────────────────────────────

    private void OnHotkeyPressed(object? sender, Guid cueId)
    {
        var vm = Playlists.SelectMany(p => p.Cues).FirstOrDefault(c => c.Model.Id == cueId);
        if (vm is not null)
        {
            vm.PlayCommand.ExecuteAsync(null);
            return;
        }

        var effect = Settings.Current.KaraokeSoundEffects.FirstOrDefault(item =>
            Guid.TryParse(item.Id, out var effectId) && effectId == cueId);
        if (effect is not null)
        {
            SoundEffectHotkeyPressed?.Invoke(effect.Id);
            return;
        }

        var showCue = ShowStageCues.FirstOrDefault(item => item.Id == cueId);
        if (showCue is not null)
            _ = ToggleShowCueAsync(showCue);
    }

    // ─── Project Sync ─────────────────────────────────────────────

    private void SyncProjectModel()
    {
        _project.Current.Cues = Playlists.SelectMany(p => p.Cues.Select(c => c.Model)).ToList();
        _project.Current.Playlists = Playlists.Select(p => p.Model).ToList();
        _project.Current.ActivePlaylistId = SelectedPlaylist?.Model.Id.ToString();
        _project.Current.Name = ProjectName;
        _project.Current.Settings = Settings.Current.Clone();
        _project.Current.HasSavedSettings = true;
        _project.Current.KaraokeSoundEffects = CloneKaraokeSoundEffects(
            Settings.Current.KaraokeSoundEffects);
        _project.Current.WebSoundEffects = _localServer.GetWebSoundEffectsSnapshot();
        _project.Current.KaraokeState = _localServer.GetPersistedKaraokeState();
        SyncShowDeckToProject();
    }

    private async Task LoadProjectIntoGridAsync(ProjectModel proj, bool isStartupRestore = false)
    {
        _suppressProjectAutoSave = true;
        try
        {
            ProtectProgramBeforeRemoving(Playlists.SelectMany(playlist => playlist.Cues));
            SelectedCue = null;
            _lastPlayedCue = null;
            foreach (var p in Playlists)
            {
                DetachPlaylistTracking(p);
                foreach (var c in p.Cues)
                    DetachAndDisposeCue(c);
            }

            Playlists.Clear();
            FilteredCues.Clear();
            _preload.Clear();

            if (proj.Playlists.Count == 0)
                proj.Playlists.Add(new PlaylistModel { Name = "Main Music" });

            bool isFirstPlaylist = true;
            foreach (var pModel in proj.Playlists)
            {
                var pvm = new PlaylistViewModel(pModel);
                var cuesForPlaylist = proj.Cues
                    .Where(c => c.PlaylistId == pModel.Id.ToString()
                                || (isFirstPlaylist && string.IsNullOrEmpty(c.PlaylistId)))
                    .OrderBy(c => c.SortOrder)
                    .ToList();
                isFirstPlaylist = false;

                foreach (var cue in cuesForPlaylist)
                {
                    cue.PlaylistId = pModel.Id.ToString();
                    pvm.Cues.Add(CreateCueVm(cue));
                }
                AttachPlaylistTracking(pvm);
                Playlists.Add(pvm);
            }

            SelectedPlaylist = Playlists.FirstOrDefault(p => p.Model.Id.ToString() == proj.ActivePlaylistId)
                               ?? Playlists.FirstOrDefault();

            if (proj.HasSavedSettings && proj.Settings is not null)
            {
                var restored = proj.Settings.Clone();
                if (proj.KaraokeSoundEffects is not null)
                    restored.KaraokeSoundEffects = CloneKaraokeSoundEffects(proj.KaraokeSoundEffects);
                var mergedRecent = (restored.RecentProjects ?? new List<string>())
                    .Concat(Settings.Current.RecentProjects ?? new List<string>())
                    .Where(File.Exists)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(12)
                    .ToList();
                if (!string.IsNullOrWhiteSpace(proj.FilePath))
                    restored.LastProjectPath = proj.FilePath;
                else if (!string.IsNullOrWhiteSpace(Settings.Current.LastProjectPath))
                    restored.LastProjectPath = Settings.Current.LastProjectPath;
                restored.RecentProjects = mergedRecent;
                await Settings.ReplaceSettingsAsync(restored);
                if (!isStartupRestore)
                    ApplySettingsToRuntimeState(applySafeStartupVolume: false);
            }
            else if (proj.KaraokeSoundEffects is not null)
            {
                Settings.Current.KaraokeSoundEffects = CloneKaraokeSoundEffects(proj.KaraokeSoundEffects);
                await Settings.SaveAsync();
            }

            if (proj.WebSoundEffects is not null)
                _localServer.SetWebSoundEffectsSnapshot(proj.WebSoundEffects);

            if (proj.KaraokeState is not null)
                _localServer.SetPersistedKaraokeState(proj.KaraokeState, markHostRestore: true);

            LoadShowDeckFromProject(proj);

            if (!isStartupRestore)
            {
                EnsureKaraokeOperatorKey();
                RebuildKaraokeUrls(commitToHub: true);
                SyncSoundEffectsFromSettings();
                ProjectRestoredToHost?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _suppressProjectAutoSave = false;
        }
    }

    public void ScheduleProjectAutoSave(int delayMs = 350)
    {
        if (!_isInitialized || _suppressProjectAutoSave || _disposed || !Settings.Current.AutoSaveEnabled)
            return;
        if (string.IsNullOrWhiteSpace(_project.CurrentFilePath) && string.IsNullOrWhiteSpace(_project.DefaultAutoSavePath))
            return;

        CancellationTokenSource cts;
        CancellationToken token;
        lock (_projectDebounceGate)
        {
            if (_disposed) return;
            _projectSaveDebounceCts?.Cancel();
            cts = new CancellationTokenSource();
            _projectSaveDebounceCts = cts;
            token = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Math.Max(50, delayMs), token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed) return;

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.CheckAccess())
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (_disposed || _suppressProjectAutoSave) return;
                        _project.EnsureTargetFilePath();
                        SyncProjectModel();
                    });
                }
                else
                {
                    if (_disposed || _suppressProjectAutoSave) return;
                    _project.EnsureTargetFilePath();
                    SyncProjectModel();
                }

                await _projectSaveGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!_disposed && !string.IsNullOrWhiteSpace(_project.CurrentFilePath))
                        await _project.SaveAsync().ConfigureAwait(false);
                }
                finally
                {
                    _projectSaveGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when superseded by a newer edit
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Auto-save .7zyx error: {ex.Message}");
            }
            finally
            {
                lock (_projectDebounceGate)
                {
                    if (ReferenceEquals(_projectSaveDebounceCts, cts))
                        _projectSaveDebounceCts = null;
                }
                cts.Dispose();
            }
        }, CancellationToken.None);
    }

    public void FlushAutoSaveBlocking()
    {
        if (_disposed) return;
        CancelPendingProjectAutoSave();

        _project.EnsureTargetFilePath();
        SyncProjectModel();

        try
        {
            Task.Run(async () =>
            {
                await Settings.FlushPendingSaveAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(_project.CurrentFilePath)) return;
                await _projectSaveGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _project.SaveAsync().ConfigureAwait(false);
                }
                finally
                {
                    _projectSaveGate.Release();
                }
            }).Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"FlushAutoSaveBlocking error: {ex.Message}");
        }
    }

    private void CancelPendingProjectAutoSave()
    {
        CancellationTokenSource? prev;
        lock (_projectDebounceGate)
        {
            prev = _projectSaveDebounceCts;
            _projectSaveDebounceCts = null;
        }
        if (prev is null) return;
        try { prev.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task AutoSaveAsync()
    {
        if (!Settings.Current.AutoSaveEnabled || _suppressProjectAutoSave || _disposed) return;
        _project.EnsureTargetFilePath();
        if (string.IsNullOrEmpty(_project.CurrentFilePath)) return;
        SyncProjectModel();
        await _projectSaveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed)
                await _project.SaveAsync().ConfigureAwait(false);
        }
        finally
        {
            _projectSaveGate.Release();
        }
    }

    private void ApplyKeepAwakeSetting(bool enabled)
    {
        if (enabled && !_keepAwakeHeld)
        {
            SleepPreventer.SetActive(true);
            _keepAwakeHeld = true;
        }
        else if (!enabled && _keepAwakeHeld)
        {
            SleepPreventer.SetActive(false);
            _keepAwakeHeld = false;
        }
    }

    // ─── Dispose ──────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingProjectAutoSave();
        Interlocked.Exchange(ref _importCts, null)?.Cancel();
        Interlocked.Exchange(ref _soundboardDurationCts, null)?.Cancel();
        _autoSaveTimer.Stop();
        _nowNextTimer.Stop();
        ApplyKeepAwakeSetting(false);
        if (IsLiveMode)
            SleepPreventer.SetActive(false);
        _hotkeys.HotkeyPressed -= OnHotkeyPressed;
        _videoPlayer.OutputStateChanged -= OnVideoOutputStateChanged;
        _localServer.RemoteClientsChanged -= OnLocalServerRemoteClientsChanged;
        _localServer.PlaybackCommandDispatched -= OnLocalServerPlaybackCommandDispatched;
        _localServer.PersistedKaraokeStateChanged -= OnLocalServerPersistedStateChanged;
        _localServer.WebSoundEffectsChanged -= OnLocalServerWebSoundEffectsChanged;
        if (_tunnel is not null)
            _tunnel.StateChanged -= OnKaraokeTunnelStateChanged;
        Playlists.CollectionChanged -= OnPlaylistsCollectionChanged;
        Settings.SettingsChanged -= OnSettingsServiceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        foreach (var p in Playlists)
        {
            DetachPlaylistTracking(p);
            foreach (var c in p.Cues)
                DetachAndDisposeCue(c);
        }
        _preload.Clear();
        DisposeShowDeck();
        _importGate.Dispose();
        _mixerTakeGate.Dispose();
        _projectSaveGate.Dispose();
    }
}
