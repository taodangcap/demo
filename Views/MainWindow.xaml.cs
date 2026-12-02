using ShowCuePlayer.Helpers;
using ShowCuePlayer.ViewModels;
using ShowCuePlayer.Services;
using ShowCuePlayer.Views;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Collections.ObjectModel;

namespace ShowCuePlayer;

/// <summary>
/// Main application window. All logic is in MainViewModel.
/// Code-behind only handles window chrome and drag-drop passthrough.
/// </summary>
public partial class MainWindow : Window
{
    public MainViewModel? ViewModel => DataContext as MainViewModel;
    public ObservableCollection<Models.AudioOutputEndpoint> KaraokeAudioOutputDevices { get; } = new();
    private Views.VideoWindow? _karaokeSecondaryWindow;
    /// <summary>Mirror panel Preview (view) từ HWND OUTPUT — mượt hơn WebView CapturePreview.</summary>
    private readonly WindowHwndCaptureService _windowMirror = new();
    private CancellationTokenSource? _karaokeOnlyCaptureCts;
    private IntPtr _karaokeOnlyDwmSourceHwnd;
    private IntPtr _karaokeOnlyCaptureSourceHwnd;
    private bool _lastUseCapturePreviewFallback;
    private readonly SemaphoreSlim _karaokeOutputGate = new(1, 1);
    private readonly Dictionary<string, int> _soundEffectHandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Models.KaraokeSoundEffect> _soundEffectPlaybackModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingSoundEffects = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Guid> _registeredSoundEffectHotkeys = new();
    private static readonly SolidColorBrush SoundEffectLoopActiveBrush = CreateFrozenBrush(0x05, 0x96, 0x69);
    private static readonly SolidColorBrush MuteActiveDangerBrush = CreateFrozenBrush(0xEF, 0x44, 0x44);
    private static readonly SolidColorBrush UpdateAvailableEmeraldBrush = CreateFrozenBrush(0x10, 0xB9, 0x81);
    private readonly System.Windows.Threading.DispatcherTimer _soundEffectTimer;
    private readonly System.Windows.Threading.DispatcherTimer _idleMemoryTimer;
    private DateTime _lastKaraokeActiveUtc = DateTime.UtcNow;
    private bool _karaokeMemoryTrimmed;
    private readonly IGitHubUpdateService _updateService;
    private CancellationTokenSource? _updateCts;
    private AppUpdateInfo? _availableUpdate;
    private bool _updateBusy;
    private Models.KaraokeSoundEffect? _selectedSoundEffect;
    private bool _soundEffectAudioInitialized;
    private bool _soundEffectSeeking;
    private bool _updatingSoundEffectVolumeUi;
    private bool _karaokeProgressSeeking;
    private bool _karaokeMuted;
    private bool _loadingKaraokeAudioOutputs;
    private long _karaokeOutputVersion;
    private string? _lastNavigatedRemoteUrl;
    private bool _operatorProcessFailureHooked;
    private bool _isClosing;
    private int _lastAppliedBassDeviceIndex = -1;
    private CancellationTokenSource? _mcTalkoverCts;
    private double _mcDuckMultiplier = 1.0;
    private CancellationTokenSource? _playbackWatchdogCts;
    private long _playbackWatchdogVersion;
    private DateTime _lastKaraokeBridgePlayingUtc = DateTime.MinValue;
    private bool _autoOpenSecondaryArmed;
    private string _lastPlayingTrackTitle = string.Empty;
    public Microsoft.Web.WebView2.Core.CoreWebView2? OperatorControlWebViewCore
        => KaraokeOnlyControlWebView?.CoreWebView2;

    private readonly Services.WindowsSystemVolumeMonitor _systemVolumeMonitor = new();
    private bool _syncingSystemVolumeFromOs;
    private bool _systemVolumeReady;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    /// WindowStyle=None + WindowState.Maximized sẽ đè cả taskbar (kể cả taskbar dọc).
    /// Dùng maximize thủ công vào WorkingArea.
    /// </summary>
    private bool _isWorkAreaMaximized;
    private Rect _restoreBounds;

    public MainWindow(MainViewModel viewModel, IGitHubUpdateService updateService)
    {
        InitializeComponent();
        DataContext = viewModel;
        _updateService = updateService;

        // Responsive defaults theo vùng làm việc (trừ taskbar)
        MinWidth = 720;
        MinHeight = 480;
        var work = SystemParameters.WorkArea;
        Width = Math.Clamp(work.Width * 0.88, MinWidth, work.Width);
        Height = Math.Clamp(work.Height * 0.88, MinHeight, work.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // Không dùng Maximized hệ thống — sẽ chui dưới taskbar
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;

        PreviewKeyDown += OnPreviewKeyDown;
        SizeChanged += MainWindow_SizeChanged;
        StateChanged += MainWindow_StateChanged;
        _soundEffectTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _soundEffectTimer.Tick += (_, _) => UpdateSoundEffectTransport();
        _idleMemoryTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(2)
        };
        _idleMemoryTimer.Tick += IdleMemoryTimer_Tick;
        _idleMemoryTimer.Start();
        KaraokeOnlyControlWebView.NavigationCompleted += (_, _) => SyncTvFullscreenStateToOperatorWebView();

        if (ViewModel != null)
        {
            ViewModel.VideoPlayer.WindowCreated += OnVideoWindowCreated;
            ViewModel.KaraokeOutputStopRequested += OnKaraokeOutputStopRequested;
            ViewModel.KaraokeUrlsChanged += OnKaraokeUrlsChanged;
            ViewModel.KaraokeAutoNextChanged += OnKaraokeAutoNextChanged;
            ViewModel.VideoScreenChanged += OnVideoScreenChanged;
            ViewModel.KaraokeToggleOutputRequested += OnKaraokeToggleOutputRequested;
            ViewModel.MixerKaraokeTakeRequested += OnMixerKaraokeTakeRequested;
            ViewModel.SoundEffectHotkeyPressed += OnSoundEffectHotkeyPressed;
            ViewModel.ProjectRestoredToHost += OnProjectRestoredToHost;
            ViewModel.KaraokePlaybackCommandDispatched += OnKaraokePlaybackCommandDispatched;
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            ViewModel.Settings.SettingsChanged += Settings_SettingsChanged;
            ViewModel.AudioEngine.ChannelEnded += SoundEffectAudio_ChannelEnded;
            _lastUseCapturePreviewFallback = ViewModel.Settings.Current.UseCapturePreviewFallback;
        }

        KaraokeOnlyProgramDwmHost.ThumbnailFailed += (_, _) =>
        {
            _karaokeOnlyDwmSourceHwnd = IntPtr.Zero;
            if (ViewModel?.IsKaraokeOutputOn == true && !_isClosing)
                Dispatcher.BeginInvoke(() => RefreshKaraokeOnlyProgramPreviewCore(forceRestart: true));
        };

        this.Loaded += MainWindow_Loaded;
        this.Closed += MainWindow_Closed;
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsLivePreviewVisible))
        {
            // Tắt preview → dừng capture (trả GPU cho màn OUTPUT karaoke)
            Dispatcher.BeginInvoke(RefreshKaraokeOnlyProgramPreview);
        }

        if (e.PropertyName is nameof(MainViewModel.IsOutputPlaying)
            or nameof(MainViewModel.IsVideoOutputEnabled)
            or nameof(MainViewModel.IsKaraokeOutputOn)
            or nameof(MainViewModel.ProgramOutputModeText))
        {
            if (e.PropertyName == nameof(MainViewModel.IsKaraokeOutputOn)
                && ViewModel?.IsKaraokeOutputOn == false
                && _karaokeSecondaryWindow is not null)
            {
                _karaokeSecondaryWindow = null;
                ResetKaraokeProgress();
            }
            if (e.PropertyName == nameof(MainViewModel.ProgramOutputModeText)
                && string.Equals(ViewModel?.ProgramOutputModeText, "PROGRAM · PREVIEW", StringComparison.Ordinal))
            {
                // User hid external output via Esc / X / ẨN MÀN TV: keep it hidden until the NEXT song is played.
                _autoOpenSecondaryArmed = false;
            }
            Dispatcher.BeginInvoke(RefreshKaraokeOnlyProgramPreview);
        }

        if (e.PropertyName == nameof(MainViewModel.MasterVolume))
        {
            if (_systemVolumeReady && !_syncingSystemVolumeFromOs && ViewModel is not null)
            {
                if (_systemVolumeMonitor.SetVolume(ViewModel.MasterVolume, unmuteIfPositive: true))
                {
                    if (_karaokeMuted != _systemVolumeMonitor.IsMuted)
                    {
                        _karaokeMuted = _systemVolumeMonitor.IsMuted;
                        UpdateMuteButtonVisual(_karaokeMuted);
                    }
                }
            }
            ApplyEffectiveMasterVolumes();
        }

        if (e.PropertyName is nameof(MainViewModel.ProgramMediaPositionSeconds)
            or nameof(MainViewModel.ProgramMediaDurationSeconds)
            or nameof(MainViewModel.ActiveProgramSource))
        {
            Dispatcher.BeginInvoke(SyncNonKaraokeProgramSliderFromViewModel);
        }
    }

    private void SyncNonKaraokeProgramSliderFromViewModel()
    {
        if (ViewModel is null || _karaokeProgressSeeking) return;
        if (!ViewModel.IsNonKaraokeOnProgram)
        {
            ResetKaraokeProgress();
            return;
        }

        var max = Math.Max(1.0, ViewModel.ProgramMediaDurationSeconds);
        KaraokeProgressSlider.Maximum = max;
        KaraokeProgressSlider.Value = Math.Clamp(ViewModel.ProgramMediaPositionSeconds, 0, max);
        KaraokeElapsedText.Text = ViewModel.ProgramMediaElapsedDisplay;
        KaraokeDurationText.Text = ViewModel.ProgramMediaDurationDisplay;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        // WindowStyle=None: system Maximized (e.g. Win+Up or Aero Snap) covers the taskbar.
        // Convert cleanly into work-area maximized bounds.
        if (WindowState == WindowState.Maximized)
        {
            if (!_isWorkAreaMaximized)
                _restoreBounds = new Rect(Left, Top, Width, Height);
            WindowState = WindowState.Normal;
            FitToWorkingArea();
            _isWorkAreaMaximized = true;
            UpdateKaraokeProgramAspectRatio();
        }
    }

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateKaraokeProgramAspectRatio();
        if (KaraokeOnlyProgramDwmHost.Visibility == Visibility.Visible)
            KaraokeOnlyProgramDwmHost.UpdateThumbnailProperties();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateKaraokeProgramAspectRatio();
        RefreshKaraokeOnlyProgramPreview();
    }

    private void KaraokeOnlyProgramFrame_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateKaraokeProgramAspectRatio();

    internal static double ComputeProgramFrameHeight(double frameWidth, double windowHeight)
    {
        if (!double.IsFinite(frameWidth) || frameWidth <= 0)
            return 180.0;

        // Allow full 16:9 width fill (~223 DIPs) on standard screens while leaving Soundboard room on short laptops.
        var maxAllowedHeight = double.IsFinite(windowHeight) && windowHeight > 0
            ? Math.Clamp(windowHeight - 574.0, 148.0, 240.0)
            : 240.0;

        return Math.Min(frameWidth * 9.0 / 16.0, maxAllowedHeight);
    }

    private void UpdateKaraokeProgramAspectRatio()
    {
        if (KaraokeOnlyProgramFrame.ActualWidth <= 0)
            return;

        var targetHeight = ComputeProgramFrameHeight(KaraokeOnlyProgramFrame.ActualWidth, ActualHeight);
        if (double.IsNaN(KaraokeOnlyProgramFrame.Height)
            || Math.Abs(KaraokeOnlyProgramFrame.Height - targetHeight) > 0.5)
            KaraokeOnlyProgramFrame.Height = targetHeight;

        if (KaraokeOnlyProgramDwmHost.Visibility == Visibility.Visible)
            KaraokeOnlyProgramDwmHost.UpdateThumbnailProperties();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ClampToWorkingArea();
            UpdateKaraokeProgramAspectRatio();

            var initTask = ViewModel?.InitializationTask ?? Task.CompletedTask;
            Task? webViewTask = null;
            try
            {
                webViewTask = Helpers.WebView2Performance.EnsureOptimizedAsync(KaraokeOnlyControlWebView);
                await Task.WhenAll(initTask, webViewTask);
            }
            catch (Exception ex)
            {
                await initTask;
                if (ViewModel is not null)
                    ViewModel.StatusMessage = $"Không thể khởi tạo WebView2: {ex.Message}";
            }

            LoadKaraokeAudioOutputs(applySavedSelection: true);
            _systemVolumeMonitor.VolumeChanged -= OnSystemVolumeChanged;
            _systemVolumeMonitor.VolumeChanged += OnSystemVolumeChanged;
            AttachSystemVolumeMonitor(
                KaraokeAudioOutputCombo.SelectedValue as string,
                applySafeStartup: ViewModel?.Settings.Current.UseSafeStartupVolume == true);
            SyncSoundEffectHotkeys();
            RefreshSoundEffectsBoard();
            _ = CheckForUpdatesAsync(interactive: false);

            _ = Dispatcher.BeginInvoke(new Action(UpdateKaraokeProgramAspectRatio),
                System.Windows.Threading.DispatcherPriority.Loaded);

            if (KaraokeOnlyControlWebView.CoreWebView2 is { } operatorCore)
            {
                Helpers.WebView2Performance.ApplyOutputSettings(operatorCore);
                operatorCore.IsMuted = true;
                if (!_operatorProcessFailureHooked)
                {
                    operatorCore.ProcessFailed += OnOperatorWebViewProcessFailed;
                    _operatorProcessFailureHooked = true;
                }
                await HookWebViewEscBridgeAsync(KaraokeOnlyControlWebView);

                // Hệ thống Karaoke luôn mở sẵn ngay khi khởi động app (không cần bấm ON/OFF)
                if (ViewModel is not null && !ViewModel.IsKaraokeOutputOn)
                {
                    ViewModel.PrepareKaraokeSessionSilent();
                    NavigateRemoteNow(ViewModel.KaraokeRemoteUrl, forceReload: true);
                    ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                    if (await OpenKaraokeOutputAsync(skipRemoteNavigate: true))
                    {
                        ViewModel.ProgramOutputModeText = "PROGRAM · LIVE";
                        if (ViewModel.Settings.Current.AutoFullscreenSecondaryOnStartup && ViewModel.VideoScreens.Count > 1)
                        {
                            var hostScreen = System.Windows.Forms.Screen.FromHandle(
                                new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());
                            var secondary = ViewModel.SelectedVideoScreen is { Screen: not null } sel
                                && !string.Equals(sel.DeviceName, hostScreen.DeviceName, StringComparison.OrdinalIgnoreCase)
                                    ? sel
                                    : ResolveSmartSecondaryScreen();
                            if (secondary?.Screen is not null &&
                                !string.Equals(secondary.DeviceName, hostScreen.DeviceName, StringComparison.OrdinalIgnoreCase))
                            {
                                await OpenProgramFullscreenAsync(secondary.Screen, secondary, secondary.DisplayName);
                            }
                        }
                    }
                }
                else
                {
                    await ApplyKaraokeUrlsToWebViewsAsync(navigateRemote: true, navigatePlayer: false, forceRemoteReload: true);
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (Exception ex)
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"Khởi chạy thất bại: {ex.Message}";
        }
    }

    private void OnKaraokeUrlsChanged(object? sender, EventArgs e)
        => _ = ApplyKaraokeUrlsToWebViewsAsync(
            navigateRemote: true,
            navigatePlayer: true,
            delayRemoteMs: ViewModel?.IsEmbeddedServerRunning == true ? 0 : 300,
            forceRemoteReload: true);

    private void OnKaraokeAutoNextChanged(object? sender, EventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.VideoPlayer.OutputWindow?.SetKaraokeAutoNext(ViewModel.KaraokeAutoNextEnabled);
        var enabled = ViewModel.KaraokeAutoNextEnabled ? "true" : "false";
        var message = $"{{\"type\":\"karaoke\",\"action\":\"autoNext\",\"enabled\":{enabled}}}";
        PostToKaraokePlayer(message);
        try { KaraokeOnlyControlWebView.CoreWebView2?.PostWebMessageAsJson(message); } catch { /* ignore */ }
    }

    private void OnVideoScreenChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnVideoScreenChanged(sender, e));
            return;
        }

        Dispatcher.BeginInvoke(RefreshKaraokeOnlyProgramPreview);
    }



    private void OnKaraokeToggleOutputRequested(object? sender, EventArgs e)
        => BtnKaraokeToggleSecondary_Click(this, new RoutedEventArgs());

    private CancellationTokenSource? _karaokeRemoteNavCts;

    private async Task ApplyKaraokeUrlsToWebViewsAsync(
        bool navigateRemote,
        bool navigatePlayer,
        int delayRemoteMs = 0,
        bool forceRemoteReload = false)
    {
        if (ViewModel is null) return;
        if (navigatePlayer && ViewModel.VideoPlayer.IsFrozen)
        {
            _karaokeRemoteNavCts?.Cancel();
            ViewModel.StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi điều hướng Karaoke";
            return;
        }

        try
        {
            // 1) OUTPUT master only (preview = capture, không WebView 2)
            if (navigatePlayer &&
                Uri.TryCreate(ViewModel.KaraokePlayerUrl, UriKind.Absolute, out var player))
            {
                if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
                {
                    // Output window was closed or not yet armed — revive it into PROGRAM preview automatically
                    ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                    await OpenKaraokeOutputAsync(skipRemoteNavigate: true);
                }
                else
                {
                    var patternToClear = ViewModel.VideoPlayer.ActiveTestPattern;
                    var patternVersionToClear = ViewModel.VideoPlayer.TestPatternVersion;
                    var safeSceneVersionToClear = ViewModel.VideoPlayer.SafeSceneVersion;
                    ViewModel.CancelMixerTakeForExternalProgramChange();
                    _karaokeSecondaryWindow.SetKaraokeVolume(GetEffectiveKaraokeVolume());
                    _karaokeSecondaryWindow.SetKaraokeMuted(ShouldMutePlayerInternally());
                    _karaokeSecondaryWindow.SetKaraokeAutoNext(ViewModel.KaraokeAutoNextEnabled);
                    var navigated = await _karaokeSecondaryWindow.NavigateAsync(player.ToString());
                    if (navigated)
                    {
                        if (ViewModel.VideoPlayer.IsSafeScene &&
                            ViewModel.VideoPlayer.SafeSceneVersion == safeSceneVersionToClear)
                        {
                            ViewModel.VideoPlayer.ClearSafeScene();
                        }
                        if (patternToClear is not null &&
                            ViewModel.VideoPlayer.ActiveTestPattern == patternToClear &&
                            ViewModel.VideoPlayer.TestPatternVersion == patternVersionToClear)
                        {
                            ViewModel.VideoPlayer.ClearTestPattern();
                        }
                        RefreshKaraokeOnlyProgramPreview();
                    }
                    else
                    {
                        ViewModel.StatusMessage = "Karaoke navigation failed · test pattern vẫn được giữ";
                    }
                }
            }

            // 2) Remote (ngay lập tức với server cục bộ; chỉ delay nhẹ khi dùng external host)
            if (navigateRemote &&
                Uri.TryCreate(ViewModel.KaraokeRemoteUrl, UriKind.Absolute, out var remote))
            {
                var remoteStr = remote.ToString();
                if (delayRemoteMs > 0)
                {
                    var prev = _karaokeRemoteNavCts;
                    var cts = new CancellationTokenSource();
                    _karaokeRemoteNavCts = cts;
                    prev?.Cancel();
                    prev?.Dispose();
                    _ = NavigateRemoteAfterDelayAsync(remoteStr, delayRemoteMs, forceRemoteReload, cts.Token);
                }
                else
                {
                    NavigateRemoteNow(remoteStr, forceRemoteReload);
                }
            }
        }
        catch { /* preview only */ }
    }

    private async Task NavigateRemoteAfterDelayAsync(string remoteUrl, int delayMs, bool forceReload, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delayMs, ct);
            if (ct.IsCancellationRequested) return;
            Dispatcher.Invoke(() => NavigateRemoteNow(remoteUrl, forceReload));
        }
        catch (TaskCanceledException) { /* superseded */ }
        catch { /* ignore */ }
    }

    private void NavigateRemoteNow(string remoteUrl, bool forceReload = false)
    {
        try
        {
            if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var remote))
            {
                var target = remote.ToString();
                if (!forceReload && string.Equals(_lastNavigatedRemoteUrl, target, StringComparison.Ordinal))
                    return;

                _lastNavigatedRemoteUrl = target;
                if (KaraokeOnlyControlWebView.CoreWebView2 != null)
                {
                    KaraokeOnlyControlWebView.CoreWebView2.IsMuted = true;
                    KaraokeOnlyControlWebView.CoreWebView2.Navigate(target);
                }
                else
                {
                    // Never assign .Source before EnsureOptimizedAsync completes — doing so creates a default
                    // environment without AreBrowserExtensionsEnabled / BrowserArgs and causes mismatch crashes.
                    _ = EnsureOperatorWebViewAndNavigateAsync(target);
                }
            }
        }
        catch { /* ignore */ }
    }

    private async Task EnsureOperatorWebViewAndNavigateAsync(string targetUrl)
    {
        try
        {
            if (_isClosing) return;
            await Helpers.WebView2Performance.EnsureOptimizedAsync(KaraokeOnlyControlWebView);
            if (_isClosing) return;
            if (KaraokeOnlyControlWebView.CoreWebView2 is { } core &&
                string.Equals(_lastNavigatedRemoteUrl, targetUrl, StringComparison.Ordinal))
            {
                core.IsMuted = true;
                core.Navigate(targetUrl);
            }
        }
        catch { /* ignore */ }
    }

    /// <summary>Gửi lệnh sang OUTPUT master (và preview nếu cần pause).</summary>
    private void PostToKaraokePlayer(string jsonOrText, bool masterOnly = false)
    {
        try
        {
            // Master output first
            _karaokeSecondaryWindow?.PostMessage(jsonOrText);

            if (masterOnly) return;

        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// WebView2 nuốt phím WPF — inject JS bắt Esc rồi postMessage về app.
    /// </summary>
    private async Task HookWebViewEscBridgeAsync(Microsoft.Web.WebView2.Wpf.WebView2 webView)
    {
        if (webView.CoreWebView2 is null) return;
        var core = webView.CoreWebView2;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            """
            (function () {
              if (window.self !== window.top) return;
              if (window.__scpEscHook) return;
              window.__scpEscHook = true;
              window.addEventListener('keydown', function (e) {
                const t = e.target;
                const tag = t && t.tagName ? t.tagName.toUpperCase() : '';
                const isInput = tag === 'INPUT' || tag === 'TEXTAREA' || (t && t.isContentEditable);
                if (e.key === 'Escape') {
                  if (isInput) return;
                  if (document.querySelector('.swal2-container, [data-esc-trap="1"]')) return;
                  e.preventDefault();
                  e.stopPropagation();
                  try { chrome.webview.postMessage('ESC'); } catch (ex) {}
                  return;
                }
                const isFn = /^F([1-9]|1[0-2])$/.test(e.key || '');
                const hasMod = !!(e.ctrlKey || e.altKey);
                if (isFn || (!isInput && hasMod && e.key && e.key.length === 1)) {
                  try {
                    chrome.webview.postMessage(JSON.stringify({
                      type: 'hotkey',
                      key: e.key,
                      code: e.code || '',
                      ctrl: !!e.ctrlKey,
                      shift: !!e.shiftKey,
                      alt: !!e.altKey
                    }));
                    if (isFn && (e.key === 'F9' || e.key === 'F10' || e.key === 'F11')) {
                      e.preventDefault();
                      e.stopPropagation();
                    }
                  } catch (ex) {}
                }
              }, true);
            })();
            """);
        core.WebMessageReceived -= OnKaraokeWebViewMessage;
        core.WebMessageReceived += OnKaraokeWebViewMessage;
    }

    private void OnKaraokeWebViewMessage(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        string msg;
        try { msg = e.TryGetWebMessageAsString(); }
        catch { msg = e.WebMessageAsJson ?? string.Empty; }

        if (string.IsNullOrWhiteSpace(msg)) return;

        // Esc thuần từ hook JS, hoặc JSON action esc/escape
        var isEsc = msg.Equals("ESC", StringComparison.OrdinalIgnoreCase);
        string? action = null;
        string? title = null;

        if (!isEsc)
        {
            (action, title) = ParseKaraokeBridgeJson(msg);
            if (!string.IsNullOrEmpty(action) &&
                (action.Equals("esc", StringComparison.OrdinalIgnoreCase) ||
                 action.Equals("escape", StringComparison.OrdinalIgnoreCase)))
            {
                isEsc = true;
            }
        }

        if (isEsc)
        {
            Dispatcher.BeginInvoke(() =>
                HandleEscapeKey(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)));
            return;
        }

        if (TryParseWebViewHotkey(msg, out var webKey, out var webMods))
        {
            Dispatcher.BeginInvoke(() => TryHandleConfiguredHotkey(webKey, webMods));
            return;
        }

        if (ViewModel is null || string.IsNullOrEmpty(action)) return;
        Dispatcher.BeginInvoke(() => ViewModel.ApplyKaraokeBridgeState(action, title));
    }

    private static bool TryParseWebViewHotkey(string json, out Key key, out ModifierKeys mods)
    {
        key = Key.None;
        mods = ModifierKeys.None;
        if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith('{'))
            return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            if (!root.TryGetProperty("type", out var typeProp) ||
                !string.Equals(typeProp.GetString(), "hotkey", StringComparison.OrdinalIgnoreCase))
                return false;

            var keyStr = root.TryGetProperty("key", out var kp) ? kp.GetString() : null;
            if (string.IsNullOrWhiteSpace(keyStr)) return false;

            if (root.TryGetProperty("ctrl", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.True)
                mods |= ModifierKeys.Control;
            if (root.TryGetProperty("shift", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.True)
                mods |= ModifierKeys.Shift;
            if (root.TryGetProperty("alt", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.True)
                mods |= ModifierKeys.Alt;

            if (Enum.TryParse<Key>(keyStr, ignoreCase: true, out var parsed) && parsed != Key.None)
            {
                key = parsed;
                return true;
            }
            if (keyStr.Length == 1 && char.IsLetter(keyStr[0]) &&
                Enum.TryParse<Key>(char.ToUpperInvariant(keyStr[0]).ToString(), out var letterKey))
            {
                key = letterKey;
                return true;
            }
            if (keyStr.Length == 1 && char.IsDigit(keyStr[0]) &&
                Enum.TryParse<Key>($"D{keyStr[0]}", out var digitKey))
            {
                key = digitKey;
                return true;
            }
        }
        catch { /* ignore malformed bridge payload */ }
        return false;
    }

    private static (string? Action, string? Title) ParseKaraokeBridgeJson(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var inner = root.GetString();
                if (!string.IsNullOrWhiteSpace(inner) && inner.TrimStart().StartsWith('{'))
                {
                    using var innerDoc = System.Text.Json.JsonDocument.Parse(inner);
                    if (innerDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                        return (GetStringProp(innerDoc.RootElement, "action"), GetStringProp(innerDoc.RootElement, "title"));
                }
                return (null, null);
            }
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                return (GetStringProp(root, "action"), GetStringProp(root, "title"));
        }
        catch (System.Text.Json.JsonException) { }
        return (null, null);

        static string? GetStringProp(System.Text.Json.JsonElement el, string name)
            => el.TryGetProperty(name, out var prop) && prop.ValueKind == System.Text.Json.JsonValueKind.String
                ? prop.GetString()
                : null;
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _isClosing = true;
        try { ViewModel?.FlushAutoSaveBlocking(); } catch { /* best-effort flush on exit */ }
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = null;
        _karaokeRemoteNavCts?.Cancel();
        _karaokeRemoteNavCts?.Dispose();
        _karaokeRemoteNavCts = null;
        _mcTalkoverCts?.Cancel();
        _mcTalkoverCts?.Dispose();
        _mcTalkoverCts = null;
        _playbackWatchdogCts?.Cancel();
        _playbackWatchdogCts?.Dispose();
        _playbackWatchdogCts = null;
        _systemVolumeMonitor.VolumeChanged -= OnSystemVolumeChanged;
        _systemVolumeMonitor.Dispose();
        StopKaraokeOnlyProgramPreview();
        StopAllSoundEffects(refresh: false);
        _soundEffectTimer.Stop();
        _idleMemoryTimer.Stop();
        _windowMirror.Dispose();
        if (_karaokeSecondaryWindow is not null)
        {
            _karaokeSecondaryWindow.AllowClose = true;
            _karaokeSecondaryWindow.Close();
        }
        _karaokeSecondaryWindow = null;
        try { ViewModel?.VideoPlayer.SetOutputEnabled(false); } catch { /* ignore */ }
        try
        {
            if (KaraokeOnlyControlWebView.CoreWebView2 is { } operatorCore)
            {
                operatorCore.ProcessFailed -= OnOperatorWebViewProcessFailed;
                operatorCore.WebMessageReceived -= OnKaraokeWebViewMessage;
            }
        }
        catch { /* ignore */ }
        KaraokeOnlyControlWebView.Dispose();
        if (_karaokeOutputGate.Wait(0))
        {
            _karaokeOutputGate.Release();
            _karaokeOutputGate.Dispose();
        }
        if (ViewModel is not null)
        {
            foreach (var id in _registeredSoundEffectHotkeys)
                ViewModel.HotkeyService.Unregister(id);
            _registeredSoundEffectHotkeys.Clear();
            ViewModel.VideoPlayer.WindowCreated -= OnVideoWindowCreated;
            ViewModel.KaraokeOutputStopRequested -= OnKaraokeOutputStopRequested;
            ViewModel.KaraokeUrlsChanged -= OnKaraokeUrlsChanged;
            ViewModel.KaraokeAutoNextChanged -= OnKaraokeAutoNextChanged;
            ViewModel.VideoScreenChanged -= OnVideoScreenChanged;
            ViewModel.KaraokeToggleOutputRequested -= OnKaraokeToggleOutputRequested;
            ViewModel.MixerKaraokeTakeRequested -= OnMixerKaraokeTakeRequested;
            ViewModel.SoundEffectHotkeyPressed -= OnSoundEffectHotkeyPressed;
            ViewModel.ProjectRestoredToHost -= OnProjectRestoredToHost;
            ViewModel.KaraokePlaybackCommandDispatched -= OnKaraokePlaybackCommandDispatched;
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            ViewModel.Settings.SettingsChanged -= Settings_SettingsChanged;
            ViewModel.AudioEngine.ChannelEnded -= SoundEffectAudio_ChannelEnded;
        }
    }

    private void OnProjectRestoredToHost(object? sender, EventArgs e)
    {
        if (_isClosing || ViewModel is null) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnProjectRestoredToHost(sender, e));
            return;
        }

        _lastUseCapturePreviewFallback = ViewModel.Settings.Current.UseCapturePreviewFallback;
        LoadKaraokeAudioOutputs(applySavedSelection: true);
        SyncSoundEffectHotkeys();
        RefreshSoundEffectsBoard();

        const string restoreMsg = "{\"type\":\"stage\",\"action\":\"restorePersistedState\"}";
        PostToKaraokePlayer(restoreMsg, masterOnly: true);
        try
        {
            if (KaraokeOnlyControlWebView?.CoreWebView2 is { } remoteCore)
                remoteCore.PostWebMessageAsJson(restoreMsg);
        }
        catch { /* remote WebView may still be initializing */ }
    }

    private void OnVideoWindowCreated(object? sender, System.EventArgs e)
    {
        if (ViewModel?.VideoPlayer.OutputWindow is { } window)
        {
            window.KaraokeProcessFailed -= OnKaraokeProcessFailed;
            window.KaraokeProcessFailed += OnKaraokeProcessFailed;
            window.KaraokeStateChanged -= OnKaraokeStateChanged;
            window.KaraokeStateChanged += OnKaraokeStateChanged;
            window.KaraokeProgressChanged -= OnKaraokeProgressChanged;
            window.KaraokeProgressChanged += OnKaraokeProgressChanged;
            window.SetKaraokeVolume(GetEffectiveKaraokeVolume());
            window.SetKaraokeMuted(ShouldMutePlayerInternally());
        }
        Dispatcher.Invoke(RefreshKaraokeOnlyProgramPreview);
    }

    private void OnKaraokeStateChanged(string? action, string? title)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnKaraokeStateChanged(action, title));
            return;
        }
        ViewModel?.ApplyKaraokeBridgeState(action, title);
        if (action is not null &&
            (action.Equals("playing", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("play", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("resumed", StringComparison.OrdinalIgnoreCase)))
        {
            _lastKaraokeBridgePlayingUtc = DateTime.UtcNow;
            _lastKaraokeActiveUtc = DateTime.UtcNow;
            if (_karaokeMemoryTrimmed && _karaokeSecondaryWindow?.KaraokeWebView?.CoreWebView2 is { } activeCore)
            {
                _karaokeMemoryTrimmed = false;
                Helpers.WebView2Performance.TrimMemoryWorkingSet(activeCore, lowMemory: false);
            }
            CancelPlaybackSelfHealWatchdog();
            var cleanTitle = title?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(cleanTitle) &&
                !string.Equals(cleanTitle, _lastPlayingTrackTitle, StringComparison.OrdinalIgnoreCase))
            {
                _lastPlayingTrackTitle = cleanTitle;
                _autoOpenSecondaryArmed = true;
            }
            if (_autoOpenSecondaryArmed)
                _ = TryAutoOpenSecondaryScreenAsync();
        }
        else if (action is not null &&
            (action.Equals("ended", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("ready", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("stopped", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("empty", StringComparison.OrdinalIgnoreCase)))
        {
            if (action.Equals("ended", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("stopped", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
                action.Equals("empty", StringComparison.OrdinalIgnoreCase))
            {
                _lastPlayingTrackTitle = string.Empty;
            }
            ResetKaraokeProgress();
        }
    }

    private async void OnKaraokePlaybackCommandDispatched(string command, string? videoTitle)
    {
        if (_isClosing || ViewModel is null || string.IsNullOrWhiteSpace(command)) return;
        var isStartCommand = command.Equals("playVideo", StringComparison.OrdinalIgnoreCase)
            || command.Equals("next", StringComparison.OrdinalIgnoreCase)
            || command.Equals("replay", StringComparison.OrdinalIgnoreCase);
        if (!isStartCommand) return;

        try
        {
            _autoOpenSecondaryArmed = true;
            var commandUtc = DateTime.UtcNow;
            var version = Interlocked.Increment(ref _playbackWatchdogVersion);

            if (!string.IsNullOrWhiteSpace(videoTitle))
            {
                var cleanTitle = videoTitle.Trim();
                ViewModel.KaraokeNowTitle = $"⏳ {cleanTitle}";
                ViewModel.StatusMessage = $"⏳ Đang nạp vào PROGRAM: {cleanTitle}";
            }

            // 1. Instant self-heal: if VideoWindow was closed or unloaded, revive it now.
            //    KaraokeSessionHub buffers the command and flushes it the moment the new player joins WS.
            if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
            {
                ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                await OpenKaraokeOutputAsync(skipRemoteNavigate: true);
            }
            else if (ViewModel.IsNonKaraokeOnProgram)
            {
                await ViewModel.ReturnToKaraokeAsync(useFade: false);
            }

            // 2. Auto-open Màn 2 Fullscreen on multi-monitor setups (1-monitor stays cleanly inside PROGRAM).
            await TryAutoOpenSecondaryScreenAsync();

            // 3. Arm self-heal watchdog in case the WebView player dropped WebSocket silently.
            StartPlaybackSelfHealWatchdog(version, commandUtc);
        }
        catch (Exception ex)
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"Lỗi tự mở PROGRAM: {ex.Message}";
        }
    }

    private async Task TryAutoOpenSecondaryScreenAsync()
    {
        if (_isClosing || ViewModel is null || !_autoOpenSecondaryArmed) return;
        if (!ViewModel.Settings.Current.AutoOpenSecondaryOnPlay) return;
        // User preference: only auto-pop Fullscreen when a 2nd monitor (M2/LED) exists;
        // single-monitor setups stay cleanly inside the PROGRAM preview frame without covering the desk.
        if (ViewModel.VideoScreens.Count <= 1) return;
        if (!ViewModel.VideoPlayer.IsPreviewOnlyOutput)
        {
            _autoOpenSecondaryArmed = false;
            return;
        }
        if (ViewModel.VideoPlayer.IsBlackout
            || ViewModel.VideoPlayer.IsEventBackdropActive
            || ViewModel.VideoPlayer.IsFrozen)
            return;

        try
        {
            var hostScreen = System.Windows.Forms.Screen.FromHandle(
                new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());
            var secondary = ViewModel.SelectedVideoScreen is { Screen: not null } selected
                && !string.Equals(selected.DeviceName, hostScreen.DeviceName, StringComparison.OrdinalIgnoreCase)
                    ? selected
                    : ResolveSmartSecondaryScreen();

            if (secondary?.Screen is null
                || string.Equals(secondary.DeviceName, hostScreen.DeviceName, StringComparison.OrdinalIgnoreCase))
                return;

            _autoOpenSecondaryArmed = false;
            await OpenProgramFullscreenAsync(secondary.Screen, secondary, secondary.DisplayName);
        }
        catch { /* ignore transient display switch errors */ }
    }

    private void CancelPlaybackSelfHealWatchdog()
    {
        var prev = _playbackWatchdogCts;
        _playbackWatchdogCts = null;
        try { prev?.Cancel(); prev?.Dispose(); } catch { /* ignore */ }
    }

    private void StartPlaybackSelfHealWatchdog(long version, DateTime commandUtc)
    {
        CancelPlaybackSelfHealWatchdog();
        var cts = new CancellationTokenSource();
        _playbackWatchdogCts = cts;
        _ = RunPlaybackSelfHealWatchdogAsync(version, commandUtc, cts.Token);
    }

    private async Task RunPlaybackSelfHealWatchdogAsync(long version, DateTime commandUtc, CancellationToken ct)
    {
        try
        {
            await Task.Delay(3500, ct);
            if (ct.IsCancellationRequested || _isClosing || ViewModel is null) return;
            if (version != Volatile.Read(ref _playbackWatchdogVersion)) return;
            if (_lastKaraokeBridgePlayingUtc >= commandUtc) return;

            var windowDead = !ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true };
            var playerDisconnected = !ViewModel.IsKaraokePlayerConnected;
            if (!windowDead && !playerDisconnected) return;

            ViewModel.StatusMessage = "⚠ PROGRAM mất kết nối player · đang tự khôi phục…";
            if (windowDead)
            {
                ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                await OpenKaraokeOutputAsync(skipRemoteNavigate: true);
            }
            else
            {
                await ApplyKaraokeUrlsToWebViewsAsync(navigateRemote: false, navigatePlayer: true, delayRemoteMs: 0);
            }
            RefreshKaraokeOnlyProgramPreview();
        }
        catch (OperationCanceledException) { /* superseded by playing state or next command */ }
        catch { /* best-effort watchdog */ }
    }

    private void OnKaraokeProgressChanged(double positionSeconds, double durationSeconds)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnKaraokeProgressChanged(positionSeconds, durationSeconds));
            return;
        }
        if (_karaokeProgressSeeking || durationSeconds <= 0 || ViewModel?.IsNonKaraokeOnProgram == true) return;
        KaraokeProgressSlider.Maximum = durationSeconds;
        KaraokeProgressSlider.Value = Math.Clamp(positionSeconds, 0, durationSeconds);
        KaraokeElapsedText.Text = FormatKaraokeTime(positionSeconds);
        KaraokeDurationText.Text = FormatKaraokeTime(durationSeconds);
    }

    private static string FormatKaraokeTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }

    private void RefreshKaraokeOnlyProgramPreview() => RefreshKaraokeOnlyProgramPreviewCore(forceRestart: false);

    private void RefreshKaraokeOnlyProgramPreviewCore(bool forceRestart)
    {
        var output = ViewModel?.VideoPlayer.OutputWindow;
        if (ViewModel?.IsKaraokeOutputOn != true || output?.IsLoaded != true)
        {
            StopKaraokeOnlyProgramPreview();
            KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        var useCaptureFallback = ViewModel.Settings.Current.UseCapturePreviewFallback;
        var currentHwnd = new WindowInteropHelper(output).Handle;
        if (!forceRestart && currentHwnd != IntPtr.Zero)
        {
            if (useCaptureFallback)
            {
                if (currentHwnd == _karaokeOnlyCaptureSourceHwnd
                    && _windowMirror.IsRunning
                    && KaraokeOnlyProgramCaptureImage.Visibility == Visibility.Visible)
                {
                    KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Collapsed;
                    return;
                }
            }
            else if (currentHwnd == _karaokeOnlyDwmSourceHwnd
                     && KaraokeOnlyProgramDwmHost.Visibility == Visibility.Visible
                     && KaraokeOnlyProgramDwmHost.HasThumbnail)
            {
                KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Collapsed;
                KaraokeOnlyProgramDwmHost.UpdateThumbnailProperties();
                return;
            }
        }

        StopKaraokeOnlyProgramPreview();
        var captureSession = new CancellationTokenSource();
        _karaokeOnlyCaptureCts = captureSession;
        KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Collapsed;

        if (useCaptureFallback)
        {
            StartKaraokeOnlyProgramCaptureFallback(output, captureSession);
            return;
        }

        KaraokeOnlyProgramDwmHost.Visibility = Visibility.Visible;
        KaraokeOnlyProgramDwmHost.UpdateLayout();
        _ = TryStartKaraokeOnlyProgramDwmThenFallbackAsync(output, captureSession);
    }

    private async Task TryStartKaraokeOnlyProgramDwmThenFallbackAsync(
        Views.VideoWindow output,
        CancellationTokenSource captureSession)
    {
        var cancellationToken = captureSession.Token;
        try
        {
            if (ViewModel?.Settings.Current.UseCapturePreviewFallback == true)
            {
                await Dispatcher.InvokeAsync(
                    () => StartKaraokeOnlyProgramCaptureFallback(output, captureSession),
                    System.Windows.Threading.DispatcherPriority.Normal,
                    cancellationToken);
                return;
            }

            for (var attempt = 0; attempt < 10; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt > 0)
                    await Task.Delay(16 + attempt * 25, cancellationToken);
                await Dispatcher.InvokeAsync(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    cancellationToken);

                if (!IsKaraokeOnlyProgramCaptureCurrent(output, captureSession))
                    return;

                if (ViewModel?.Settings.Current.UseCapturePreviewFallback == true)
                    break;

                var hwnd = new WindowInteropHelper(output).EnsureHandle();
                if (hwnd == IntPtr.Zero) continue;

                KaraokeOnlyProgramDwmHost.Visibility = Visibility.Visible;
                KaraokeOnlyProgramDwmHost.UpdateLayout();
                KaraokeOnlyProgramDwmHost.SetSource(hwnd);
                KaraokeOnlyProgramDwmHost.UpdateThumbnailProperties();

                if (KaraokeOnlyProgramDwmHost.HasThumbnail)
                {
                    _karaokeOnlyDwmSourceHwnd = hwnd;
                    _karaokeOnlyCaptureSourceHwnd = IntPtr.Zero;
                    KaraokeOnlyProgramCaptureImage.Source = null;
                    KaraokeOnlyProgramCaptureImage.Visibility = Visibility.Collapsed;
                    KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Collapsed;
                    _windowMirror.Stop();
                    if (ReferenceEquals(_karaokeOnlyCaptureCts, captureSession))
                        _karaokeOnlyCaptureCts = null;
                    return;
                }

                if (KaraokeOnlyProgramDwmHost.LastHResult is not null)
                    break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Dispatcher.InvokeAsync(
                () => StartKaraokeOnlyProgramCaptureFallback(output, captureSession),
                System.Windows.Threading.DispatcherPriority.Normal,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when Karaoke output closes or workspace switches.
        }
        catch
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (IsKaraokeOnlyProgramCaptureCurrent(output, captureSession))
                        StartKaraokeOnlyProgramCaptureFallback(output, captureSession);
                }));
            }
        }
    }

    private bool IsKaraokeOnlyProgramCaptureCurrent(
        Views.VideoWindow output,
        CancellationTokenSource captureSession)
        => ReferenceEquals(_karaokeOnlyCaptureCts, captureSession)
           && !captureSession.IsCancellationRequested
           && ViewModel?.IsKaraokeOutputOn == true
           && ReferenceEquals(ViewModel.VideoPlayer.OutputWindow, output)
           && output.IsLoaded;

    private void StartKaraokeOnlyProgramCaptureFallback(
        Views.VideoWindow output,
        CancellationTokenSource captureSession)
    {
        if (!IsKaraokeOnlyProgramCaptureCurrent(output, captureSession))
            return;

        try { KaraokeOnlyProgramDwmHost.ClearSource(); } catch { /* ignore */ }
        KaraokeOnlyProgramDwmHost.Visibility = Visibility.Collapsed;
        KaraokeOnlyProgramCaptureImage.Source = null;
        KaraokeOnlyProgramCaptureImage.Visibility = Visibility.Visible;
        KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Collapsed;

        var hwnd = new WindowInteropHelper(output).Handle;
        if (hwnd == IntPtr.Zero)
            hwnd = new WindowInteropHelper(output).EnsureHandle();
        if (hwnd == IntPtr.Zero)
        {
            _karaokeOnlyCaptureSourceHwnd = IntPtr.Zero;
            KaraokeOnlyProgramCaptureImage.Visibility = Visibility.Collapsed;
            KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        _karaokeOnlyCaptureSourceHwnd = hwnd;
        _windowMirror.MaxWidth = 640;
        _windowMirror.IntervalMs = 40;
        _windowMirror.Start(hwnd, frame =>
        {
            if (frame is not null && IsKaraokeOnlyProgramCaptureCurrent(output, captureSession))
                KaraokeOnlyProgramCaptureImage.Source = frame;
        });
    }

    private void StopKaraokeOnlyProgramPreview()
    {
        _karaokeOnlyDwmSourceHwnd = IntPtr.Zero;
        _karaokeOnlyCaptureSourceHwnd = IntPtr.Zero;
        var captureSession = _karaokeOnlyCaptureCts;
        _karaokeOnlyCaptureCts = null;
        captureSession?.Cancel();
        captureSession?.Dispose();
        _windowMirror.Stop();
        KaraokeOnlyProgramCaptureImage.Source = null;
        KaraokeOnlyProgramCaptureImage.Visibility = Visibility.Collapsed;
        try { KaraokeOnlyProgramDwmHost.ClearSource(); } catch { /* ignore */ }
        KaraokeOnlyProgramDwmHost.Visibility = Visibility.Collapsed;
        KaraokeOnlyProgramPlaceholder.Visibility = Visibility.Visible;
    }

    private void OnKaraokeProcessFailed(object? sender, string failureKind)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            if (_isClosing) return;
            CloseKaraokeSecondaryIfOpen();
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"⚠ Karaoke WebView lỗi ({failureKind}) · đang tự khởi động lại…";
            await Task.Delay(350);
            if (_isClosing || ViewModel is null) return;
            ViewModel.VideoPlayer.SetPreviewOnlyOutput();
            if (await OpenKaraokeOutputAsync(skipRemoteNavigate: true))
                ViewModel.ProgramOutputModeText = "PROGRAM · LIVE";
        });
    }

    private void OnOperatorWebViewProcessFailed(
        object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (ViewModel is null) return;
            ViewModel.StatusMessage = $"⚠ Khung chọn bài gặp sự cố ({e.ProcessFailedKind}) · đang tự tải lại…";
            try
            {
                if (!string.IsNullOrWhiteSpace(ViewModel.KaraokeRemoteUrl))
                    NavigateRemoteNow(ViewModel.KaraokeRemoteUrl, forceReload: true);
            }
            catch { /* ignore */ }
        });
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        bool typing = IsTypingInTextBox();

        // Esc luôn giữ vai trò dừng an toàn; đồng thời đóng trạng thái nhập/tìm kiếm.
        if (key == Key.Escape && typing)
        {
            if (ViewModel is not null)
                ViewModel.ShowSearchSuggestions = false;
            Keyboard.ClearFocus();
            Focus();
            typing = false;
        }

        if (typing) return;
        if (ViewModel is null) return;

        // Hotkeys từ Settings (kiểu OBS)
        if (TryHandleConfiguredHotkey(key, mods))
        {
            e.Handled = true;
            return;
        }

        // Soundboard hotkeys are handled by the global hook; swallow the matching local event
        // so one physical key press cannot be handled twice while this window has focus.
        if (ViewModel.Settings.Current.KaraokeSoundEffects.Any(effect =>
                Helpers.HotkeyUtil.Matches(effect.HotkeyText, key, mods)))
        {
            e.Handled = true;
            return;
        }

    }

    /// <summary>Map phím đã lưu trong Settings → lệnh MainViewModel.</summary>
    private bool TryHandleConfiguredHotkey(Key key, ModifierKeys mods)
    {
        if (ViewModel is null) return false;
        var map = ViewModel.Settings.Current.Hotkeys;
        if (map is null || map.Count == 0)
        {
            ViewModel.Settings.Current.EnsureHotkeys();
            map = ViewModel.Settings.Current.Hotkeys;
        }

        bool Hit(string actionId) =>
            map.TryGetValue(actionId, out var binding)
            && !string.IsNullOrWhiteSpace(binding)
            && Helpers.HotkeyUtil.Matches(binding, key, mods);

        if (Hit(Models.HotkeyActions.StopAll))
        {
            ViewModel.StopAllCommand.Execute(null);
            StopAllSoundEffects();
            StopCurrentKaraokePlayback();
            return true;
        }
        if (Hit(Models.HotkeyActions.StopTab))
        {
            // Checkbox "Esc tắt tab": nếu hotkey là Esc và checkbox tắt → bỏ qua
            var stopTabBinding = map.GetValueOrDefault(Models.HotkeyActions.StopTab) ?? "";
            bool isEsc = Helpers.HotkeyUtil.Matches(stopTabBinding, Key.Escape, ModifierKeys.None);
            if (isEsc && !ViewModel.Settings.Current.StopAllOnEscape)
                return true;

            ViewModel.StopSelectedTabCommand.Execute(null);
            if (ViewModel.SelectedPlaylist?.IsKaraoke == true)
                StopCurrentKaraokePlayback();
            return true;
        }
        if (Hit(Models.HotkeyActions.SaveProject))
        {
            ViewModel.SaveProjectCommand.Execute(null);
            return true;
        }
        if (Hit(Models.HotkeyActions.OpenProject))
        {
            ViewModel.OpenProjectCommand.Execute(null);
            return true;
        }
        if (Hit(Models.HotkeyActions.ApplyKaraoke))
        {
            ViewModel.ApplyKaraokeSessionCommand.Execute(null);
            return true;
        }

        if (Hit(Models.HotkeyActions.EventMcTalkover))
        {
            _ = ToggleMcTalkoverAsync();
            return true;
        }
        if (Hit(Models.HotkeyActions.EventBackdrop))
        {
            BtnEventBackdrop_Click(this, new RoutedEventArgs());
            return true;
        }
        if (Hit(Models.HotkeyActions.EventBlackout))
        {
            BtnEventBlackout_Click(this, new RoutedEventArgs());
            return true;
        }
        if (Hit(Models.HotkeyActions.ToggleKaraokeOnOff))
        {
            BtnKaraokeToggleSecondary_Click(this, new RoutedEventArgs());
            return true;
        }

        return false;
    }

    /// <summary>
    /// Esc = dừng bài đang phát (vẫn giữ phiên Karaoke luôn mở).
    /// Shift+Esc = dừng bài hát & toàn bộ hiệu ứng âm thanh.
    /// </summary>
    private void HandleEscapeKey(bool shiftStopAll)
    {
        if (ViewModel is null) return;

        if (shiftStopAll)
        {
            ViewModel.StopAllCommand.Execute(null);
            StopAllSoundEffects();
            StopCurrentKaraokePlayback();
            return;
        }

        if (ViewModel.Settings?.Current?.StopAllOnEscape == false)
            return;

        ViewModel.StopSelectedTabCommand.Execute(null);
        if (ViewModel.SelectedPlaylist?.IsKaraoke == true)
            StopCurrentKaraokePlayback();
    }

    private void OnKaraokeOutputStopRequested(object? sender, EventArgs e)
        => StopCurrentKaraokePlayback();

    private void StopCurrentKaraokePlayback()
    {
        if (ViewModel is null) return;
        try
        {
            PostToKaraokePlayer("{\"type\":\"karaoke\",\"action\":\"stop\"}", masterOnly: true);
        }
        catch { /* ignore */ }
        ResetKaraokeProgress();
        ViewModel.SetKaraokeStoppedState();
        ViewModel.StatusMessage = "Đã dừng bài đang phát · hệ thống Karaoke vẫn luôn mở";
    }

    private void CloseKaraokeSecondaryIfOpen()
    {
        Interlocked.Increment(ref _karaokeOutputVersion);
        StopKaraokeOnlyProgramPreview();

        // 2) Pause (an toàn nếu webview còn)
        try
        {
            PostToKaraokePlayer("{\"type\":\"karaoke\",\"action\":\"stop\"}", masterOnly: true);
        }
        catch { /* ignore */ }

        var win = _karaokeSecondaryWindow;
        _karaokeSecondaryWindow = null; // cắt ref ngay — Closed handler không double-close

        if (win != null)
        {
            try { win.HideKaraoke(); } catch { /* ignore */ }
        }

        // Luôn OFF — kể cả khi window đã chết sẵn (X/taskbar) mà UI còn ON
        ViewModel?.SetKaraokeOutputOn(false);
        if (ViewModel is not null)
            ViewModel.ProgramOutputModeText = "ĐÃ TẮT";
        ResetKaraokeProgress();
    }

    private static bool IsTypingInTextBox()
    {
        return Keyboard.FocusedElement is TextBox or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.RichTextBox;
    }

    // Title bar drag move + double-click maximize
    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2)
        {
            BtnMaximize_Click(sender, e);
            return;
        }
        // Kéo khi đang “maximize work area” → thu nhỏ lại rồi drag
        if (_isWorkAreaMaximized)
        {
            _isWorkAreaMaximized = false;
            var mouse = e.GetPosition(this);
            var ratioX = Width > 0 ? mouse.X / Width : 0.5;
            var wa = GetWorkingAreaDip();
            if (_restoreBounds.Width > 100 && _restoreBounds.Height > 100)
            {
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
            }
            else
            {
                Width = Math.Min(Width, wa.Width * 0.88);
                Height = Math.Min(Height, wa.Height * 0.88);
            }
            var screenPosPx = PointToScreen(mouse);
            var screenPosDip = screenPosPx;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is not null)
                screenPosDip = source.CompositionTarget.TransformFromDevice.Transform(screenPosPx);
            Left = screenPosDip.X - (Width * ratioX);
            Top = Math.Max(wa.Top, screenPosDip.Y - 20);
            ClampToWorkingArea();
        }
        try { DragMove(); }
        catch { /* ignore */ }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        if (_availableUpdate is not null)
            await DownloadAndInstallUpdateAsync(_availableUpdate);
        else
            await CheckForUpdatesAsync(interactive: true);
    }

    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();
        BtnCheckUpdates.Content = "…";
        BtnCheckUpdates.ToolTip = "Đang kiểm tra GitHub Releases";

        try
        {
            var result = await _updateService.CheckForUpdateAsync(_updateCts.Token);
            if (result.Update is { } update)
            {
                _availableUpdate = update;
                BtnCheckUpdates.Content = "⬇";
                BtnCheckUpdates.Foreground = UpdateAvailableEmeraldBrush;
                BtnCheckUpdates.ToolTip = $"Có bản {update.Version} · bấm để cập nhật";
                if (ViewModel is not null)
                    ViewModel.StatusMessage = $"Có bản cập nhật 7zyx Media {update.Version} trên GitHub";
                if (interactive)
                    await DownloadAndInstallUpdateAsync(update);
                return;
            }

            BtnCheckUpdates.Content = "⬇";
            BtnCheckUpdates.ClearValue(Button.ForegroundProperty);
            BtnCheckUpdates.ToolTip = "Kiểm tra cập nhật GitHub";
            if (interactive)
            {
                var message = result.Error ?? $"Bạn đang dùng bản mới nhất ({_updateService.CurrentVersion}).";
                MessageBox.Show(this, message, "Cập nhật 7zyx Media",
                    MessageBoxButton.OK,
                    result.Error is null ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _updateBusy = false;
            if (_availableUpdate is null && Equals(BtnCheckUpdates.Content, "…"))
                BtnCheckUpdates.Content = "⬇";
        }
    }

    private async Task DownloadAndInstallUpdateAsync(AppUpdateInfo update)
    {
        if (_updateBusy)
        {
            // Interactive check calls this while owning the update operation.
        }
        else
        {
            _updateBusy = true;
            _updateCts?.Cancel();
            _updateCts?.Dispose();
            _updateCts = new CancellationTokenSource();
        }

        try
        {
            var hasActivePlayback = ViewModel?.IsKaraokeOutputOn == true
                || ViewModel?.VideoPlayer.IsOutputArmed == true
                || _soundEffectHandles.Count > 0;

            var notes = string.IsNullOrWhiteSpace(update.Notes)
                ? "Không có ghi chú phát hành."
                : update.Notes.Trim();
            if (notes.Length > 800) notes = notes[..800] + "…";
            var sizeText = update.Size > 0 ? $"{update.Size / 1024d / 1024d:F1} MB" : "không rõ";
            var liveNotice = hasActivePlayback
                ? "\n⚠ Phiên Karaoke và hiệu ứng đang chạy sẽ tự động dừng sau khi tải xong.\n"
                : string.Empty;
            var answer = MessageBox.Show(this,
                $"Có bản 7zyx Media {update.Version}\n" +
                $"Bản hiện tại: {_updateService.CurrentVersion}\n" +
                $"Dung lượng: {sizeText}\n{liveNotice}\n{notes}\n\n" +
                "Tải và cài đặt ngay? App sẽ đóng sau khi tải xong.",
                "Cập nhật từ GitHub", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes) return;

            _updateCts ??= new CancellationTokenSource();
            var progress = new Progress<double>(value =>
            {
                var percent = (int)Math.Round(value * 100);
                BtnCheckUpdates.Content = $"{percent}%";
                if (ViewModel is not null)
                    ViewModel.StatusMessage = $"Đang tải cập nhật {update.Version} · {percent}%";
            });
            var installer = await _updateService.DownloadInstallerAsync(
                update, progress, _updateCts.Token);

            CloseKaraokeSecondaryIfOpen();
            if (ViewModel is not null)
            {
                await ViewModel.Settings.SaveAsync();
                ViewModel.StopAllCommand.Execute(null);
            }
            StopAllSoundEffects(refresh: false);
            _updateService.LaunchInstaller(installer);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            BtnCheckUpdates.Content = "⬇";
            MessageBox.Show(this, $"Không cập nhật được:\n{ex.Message}",
                "Cập nhật 7zyx Media", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _updateBusy = false;
            if (_availableUpdate is not null && Equals(BtnCheckUpdates.Content, "…"))
                BtnCheckUpdates.Content = "⬇";
        }
    }

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        // WindowStyle=None: Maximized hệ thống che taskbar → maximize vào WorkingArea
        if (_isWorkAreaMaximized || WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            if (_restoreBounds.Width > 100 && _restoreBounds.Height > 100)
            {
                Left = _restoreBounds.Left;
                Top = _restoreBounds.Top;
                Width = _restoreBounds.Width;
                Height = _restoreBounds.Height;
            }
            _isWorkAreaMaximized = false;
            ClampToWorkingArea();
        }
        else
        {
            _restoreBounds = new Rect(Left, Top, Width, Height);
            WindowState = WindowState.Normal;
            FitToWorkingArea();
            _isWorkAreaMaximized = true;
        }
        UpdateKaraokeProgramAspectRatio();
    }

    /// <summary>Phóng vừa vùng làm việc (trừ taskbar mọi cạnh).</summary>
    private void FitToWorkingArea()
    {
        var wa = GetWorkingAreaDip();
        Left = wa.Left;
        Top = wa.Top;
        Width = Math.Max(MinWidth, wa.Width);
        Height = Math.Max(MinHeight, wa.Height);
    }

    /// <summary>Giữ cửa sổ nằm trong working area (không chui dưới taskbar).</summary>
    private void ClampToWorkingArea()
    {
        if (WindowState == WindowState.Minimized) return;
        // Nếu đang Maximized hệ thống → chuyển sang work-area fit
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            FitToWorkingArea();
            _isWorkAreaMaximized = true;
            return;
        }

        var wa = GetWorkingAreaDip();
        var w = Math.Min(Width, wa.Width);
        var h = Math.Min(Height, wa.Height);
        if (w < MinWidth) w = Math.Min(MinWidth, wa.Width);
        if (h < MinHeight) h = Math.Min(MinHeight, wa.Height);
        Width = w;
        Height = h;

        if (Left < wa.Left) Left = wa.Left;
        if (Top < wa.Top) Top = wa.Top;
        if (Left + Width > wa.Right) Left = Math.Max(wa.Left, wa.Right - Width);
        if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
    }

    /// <summary>Working area màn hình chứa cửa sổ, đơn vị DIP (WPF).</summary>
    private Rect GetWorkingAreaDip()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
                var wa = screen.WorkingArea; // device pixels
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null)
                {
                    var fromDevice = source.CompositionTarget.TransformFromDevice;
                    var topLeft = fromDevice.Transform(new Point(wa.Left, wa.Top));
                    var bottomRight = fromDevice.Transform(new Point(wa.Right, wa.Bottom));
                    return new Rect(topLeft, bottomRight);
                }
                // Fallback: assume 96 DPI
                return new Rect(wa.Left, wa.Top, wa.Width, wa.Height);
            }
        }
        catch { /* fall through */ }

        return SystemParameters.WorkArea;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
        => Close();

    // ─── Karaoke Logic (operator desk) ───────────────────────────────────

    private async void BtnKaraokeRefreshAll_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            ViewModel.PrepareKaraokeSessionSilent();
            await ApplyKaraokeUrlsToWebViewsAsync(
                navigateRemote: true,
                navigatePlayer: true,
                delayRemoteMs: 0,
                forceRemoteReload: true);
            ViewModel.StatusMessage = "↻ Đã tải lại khung chọn bài và màn hình TV (PROGRAM)";
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Lỗi tải lại trang: {ex.Message}";
        }
    }

    private void BtnKaraokeShareQr_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.PrepareKaraokeSessionSilent();
        var shareUrl = string.IsNullOrWhiteSpace(ViewModel.KaraokeShareUrl)
            ? ViewModel.KaraokeRemoteUrl
            : ViewModel.KaraokeShareUrl;

        var dialog = new Views.KaraokeShareWindow(
            shareUrl,
            ViewModel.KaraokeSessionId,
            ViewModel.KaraokeSessionPassword,
            ViewModel.IsEmbeddedServerRunning,
            ViewModel.EmbeddedServerPort,
            allowLanAccess: !ViewModel.IsEmbeddedServerRunning || ViewModel.IsLanServerListening,
            availableLanBaseUrls: ViewModel.AvailableLanBaseUrls,
            onToggleLanAsync: async enableLan =>
            {
                await ViewModel.SetAllowLanRemoteAccessAsync(enableLan);
                ViewModel.PrepareKaraokeSessionSilent();
                return new Views.LanShareSnapshot(
                    ViewModel.IsEmbeddedServerRunning,
                    ViewModel.IsLanServerListening,
                    ViewModel.EmbeddedServerPort,
                    ViewModel.KaraokeShareUrl,
                    ViewModel.AvailableLanBaseUrls);
            },
            shareOptions: new Views.KaraokeShareOptions
            {
                OperatorKey = ViewModel.EnsureKaraokeOperatorKey(),
                IsTunnelRunning = ViewModel.IsTunnelRunning,
                IsTunnelStarting = ViewModel.IsTunnelStarting,
                TunnelPublicUrl = ViewModel.KaraokeTunnelPublicUrl,
                TunnelStatusText = ViewModel.TunnelStatusText,
                AutoStartTunnel = ViewModel.Settings.Current.AutoStartKaraokeTunnel,
                OnToggleTunnelAsync = async enableTunnel =>
                {
                    if (enableTunnel)
                        await ViewModel.StartKaraokeTunnelAsync();
                    else
                        await ViewModel.StopKaraokeTunnelAsync();
                    return new Views.TunnelShareSnapshot(
                        ViewModel.IsTunnelRunning,
                        ViewModel.IsTunnelStarting,
                        ViewModel.KaraokeTunnelPublicUrl,
                        ViewModel.TunnelStatusText);
                },
                OnToggleAutoStartTunnelAsync = ViewModel.SetAutoStartKaraokeTunnelAsync,
                OnRegenerateOperatorKey = ViewModel.RegenerateKaraokeOperatorKey
            })
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private async void BtnKaraokeReloadRemote_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            if (string.IsNullOrWhiteSpace(ViewModel.KaraokeRemoteUrl))
                ViewModel.PrepareKaraokeSessionSilent();
            if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
            {
                ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                await OpenKaraokeOutputAsync(skipRemoteNavigate: true);
            }
            NavigateRemoteNow(ViewModel.KaraokeRemoteUrl, forceReload: true);
            ViewModel.StatusMessage = "Đã tải lại khung chọn bài (Web Operator)";
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Lỗi tải lại khung chọn bài: {ex.Message}";
        }
    }



    private async Task<bool> NavigateKaraokePlayerFromVmAsync(
        Views.VideoWindow outputWindow,
        long outputVersion)
    {
        if (ViewModel is null) return false;
        if (ViewModel.VideoPlayer.IsFrozen)
        {
            ViewModel.StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi điều hướng Karaoke";
            return false;
        }

        // Chỉ navigate OUTPUT master — preview = capture (không WebView 2)
        if (Uri.TryCreate(ViewModel.KaraokePlayerUrl, UriKind.Absolute, out var master))
        {
            ViewModel.CancelMixerTakeForExternalProgramChange();
            outputWindow.SetKaraokeVolume(GetEffectiveKaraokeVolume());
            outputWindow.SetKaraokeMuted(ShouldMutePlayerInternally());
            outputWindow.SetKaraokeAutoNext(ViewModel.KaraokeAutoNextEnabled);
            var patternToClear = ViewModel.VideoPlayer.ActiveTestPattern;
            var patternVersionToClear = ViewModel.VideoPlayer.TestPatternVersion;
            var safeSceneVersionToClear = ViewModel.VideoPlayer.SafeSceneVersion;
            if (await outputWindow.NavigateAsync(master.ToString()) &&
                outputVersion == Volatile.Read(ref _karaokeOutputVersion) &&
                ReferenceEquals(_karaokeSecondaryWindow, outputWindow))
            {
                if (ViewModel.VideoPlayer.IsSafeScene &&
                    ViewModel.VideoPlayer.SafeSceneVersion == safeSceneVersionToClear)
                {
                    ViewModel.VideoPlayer.ClearSafeScene();
                }
                if (patternToClear is not null &&
                    ViewModel.VideoPlayer.ActiveTestPattern == patternToClear &&
                    ViewModel.VideoPlayer.TestPatternVersion == patternVersionToClear)
                {
                    ViewModel.VideoPlayer.ClearTestPattern();
                }
                return true;
            }
            else
                ViewModel.StatusMessage = "Karaoke navigation failed hoặc bị chặn · test pattern vẫn được giữ";
        }
        return false;
    }

    private async void OnMixerKaraokeTakeRequested(string transition)
    {
        if (ViewModel is null || ViewModel.VideoPlayer.IsFrozen) return;
        try
        {
            var useFade = string.Equals(transition, "FADE", StringComparison.OrdinalIgnoreCase);
            if (useFade)
            {
                var seconds = Math.Clamp(ViewModel.MixerTransitionDurationMs, 0, 5000) / 1000d;
                await ViewModel.VideoPlayer.FadeProgramMaskAsync(true, seconds / 2d);
            }

            if (!ViewModel.IsKaraokeOutputOn && !await OpenKaraokeOutputAsync())
            {
                ViewModel.VideoPlayer.ClearProgramTransitionMask();
                ViewModel.StatusMessage = "MIXER Karaoke TAKE thất bại · Output chưa sẵn sàng";
                return;
            }

            ViewModel.SetMixerKaraokeProgramActive(true);
            RefreshKaraokeOnlyProgramPreview();
            if (useFade)
                await ViewModel.VideoPlayer.FadeProgramMaskAsync(false,
                    Math.Clamp(ViewModel.MixerTransitionDurationMs, 0, 5000) / 2000d);
            ViewModel.StatusMessage = $"MIXER {transition} → Karaoke LIVE";
        }
        catch (Exception ex)
        {
            ViewModel.VideoPlayer.ClearProgramTransitionMask();
            ViewModel.StatusMessage = $"MIXER Karaoke TAKE lỗi: {ex.Message}";
        }
    }

    private async void BtnKaraokeToggleSecondary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel is null) return;
            ViewModel.CancelMixerTakeForExternalProgramChange();

            // Karaoke luôn ở trạng thái mở: Ctrl+K chuyển nhanh giữa chiếu ra TV/màn phụ và thu về Preview.
            if (!ViewModel.IsKaraokeOutputOn)
            {
                ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                if (await OpenKaraokeOutputAsync())
                    ViewModel.ProgramOutputModeText = "PROGRAM · LIVE";
                return;
            }

            if (!ViewModel.VideoPlayer.IsPreviewOnlyOutput)
            {
                BtnProgramOutputOff_Click(sender, e);
                return;
            }

            var target = ViewModel.SelectedVideoScreen ?? ResolveSmartSecondaryScreen();
            if (target?.Screen is not null)
                await OpenProgramFullscreenAsync(target.Screen, target, target.DisplayName);
            else
                await OpenProgramWindowedAsync();
        }
        catch (Exception ex)
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"Lỗi chuyển màn chiếu Karaoke: {ex.Message}";
        }
    }

    private async Task<bool> OpenKaraokeOutputAsync(bool skipRemoteNavigate = false)
    {
        if (_isClosing || ViewModel is null) return false;
        await _karaokeOutputGate.WaitAsync();
        if (_isClosing)
        {
            try { _karaokeOutputGate.Release(); } catch (ObjectDisposedException) { }
            return false;
        }

        var outputVersion = Interlocked.Increment(ref _karaokeOutputVersion);
        try
        {
            if (ViewModel.IsKaraokeOutputOn && _karaokeSecondaryWindow is { IsLoaded: true })
                return true;
            if (ViewModel.VideoPlayer.IsFrozen)
            {
                ViewModel.StatusMessage = "OUTPUT FROZEN · hãy UNFREEZE trước khi bật Karaoke";
                return false;
            }
            if (ViewModel.IsLiveLocked && string.IsNullOrWhiteSpace(ViewModel.KaraokeSessionId))
            {
                ViewModel.StatusMessage = "SHOW LOCK · cần tạo Karaoke session trước khi khóa";
                return false;
            }

            // Session + URL (pre-registered on embedded server when active)
            ViewModel.PrepareKaraokeSessionSilent();

            // Karaoke is exclusive only with local video; audio and images keep their state.
            ViewModel.StopLocalVideosForKaraoke();
            ViewModel.VideoPlayer.EnsureOutputArmed();

            // Dọn cửa sổ “zombie” (Closed nhưng ref còn)
            _karaokeSecondaryWindow = ViewModel.VideoPlayer.OutputWindow;
            if (_karaokeSecondaryWindow is null) return false;
            var outputWindow = _karaokeSecondaryWindow;

            if (!outputWindow.IsVisible)
                outputWindow.Show();
            if (!ViewModel.VideoPlayer.IsWindowedOutput)
                Activate();

            // Master phải tải thành công trước khi trạng thái được chuyển sang ON/LIVE.
            if (!await NavigateKaraokePlayerFromVmAsync(outputWindow, outputVersion))
            {
                try { outputWindow.HideKaraoke(); } catch { /* best effort */ }
                if (outputVersion == Volatile.Read(ref _karaokeOutputVersion))
                    ViewModel.SetKaraokeOutputOn(false);
                return false;
            }

            // Remote: bỏ qua reload thừa nếu đang trỏ đúng session trên API cục bộ
            if (!skipRemoteNavigate &&
                Uri.TryCreate(ViewModel.KaraokeRemoteUrl, UriKind.Absolute, out var remote))
            {
                var remoteStr = remote.ToString();
                if (!string.Equals(_lastNavigatedRemoteUrl, remoteStr, StringComparison.Ordinal))
                {
                    if (ViewModel.IsEmbeddedServerRunning)
                    {
                        NavigateRemoteNow(remoteStr, forceReload: false);
                    }
                    else
                    {
                        _karaokeRemoteNavCts?.Cancel();
                        var cts = new CancellationTokenSource();
                        _karaokeRemoteNavCts = cts;
                        _ = NavigateRemoteAfterDelayAsync(remoteStr, 300, forceReload: false, cts.Token);
                    }
                }
            }

            if (outputVersion != Volatile.Read(ref _karaokeOutputVersion)) return false;
            ViewModel.SetKaraokeOutputOn(true);
            RefreshKaraokeOnlyProgramPreview();
            ViewModel.ProgramOutputModeText = ViewModel.VideoPlayer.IsPreviewOnlyOutput
                ? "PROGRAM · LIVE"
                : $"{ViewModel.SelectedVideoScreen?.ShortName ?? "OUTPUT"} · LIVE";
            ViewModel.StatusMessage = $"Karaoke sẵn sàng · session {ViewModel.KaraokeSessionId}";
            return true;
        }
        finally
        {
            try { _karaokeOutputGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private void BtnProgramMenu_Click(object sender, RoutedEventArgs e)
    {
        if (ProgramCardBorder.ContextMenu is { } menu)
        {
            menu.PlacementTarget = sender as UIElement ?? ProgramCardBorder;
            menu.IsOpen = true;
        }
    }

    private void ProgramContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not ContextMenu menu) return;

        menu.Items.Clear();
        var internalItem = new MenuItem
        {
            Header = "Chỉ hiển thị trong PROGRAM",
            IsCheckable = true,
            IsChecked = ViewModel.IsKaraokeOutputOn && ViewModel.VideoPlayer.IsPreviewOnlyOutput
        };
        internalItem.Click += async (_, _) => await OpenProgramInternalAsync();
        menu.Items.Add(internalItem);
        menu.Items.Add(new Separator());

        var projectorMenu = new MenuItem { Header = "Chuyển khung chiếu sang" };
        foreach (var screenInfo in ViewModel.VideoScreens.OrderBy(screen => screen.Index))
        {
            if (screenInfo.Screen is null) continue;

            var target = screenInfo;
            var screenMenu = new MenuItem
            {
                Header = $"M{target.Index} · {(target.IsPrimary ? "Điều khiển" : "Output")} · {target.Width}×{target.Height}"
            };

            var isCurrentScreen = ViewModel.IsKaraokeOutputOn
                && string.Equals(ViewModel.VideoPlayer.TargetScreen?.DeviceName, target.DeviceName,
                    StringComparison.OrdinalIgnoreCase);
            var windowedItem = new MenuItem
            {
                Header = "Mở dạng cửa sổ",
                IsCheckable = true,
                IsChecked = isCurrentScreen && ViewModel.VideoPlayer.IsWindowedOutput
            };
            windowedItem.Click += async (_, _) => await OpenProgramWindowedAsync(target);
            screenMenu.Items.Add(windowedItem);

            var fullscreenItem = new MenuItem
            {
                Header = "Mở toàn màn hình",
                IsCheckable = true,
                IsChecked = isCurrentScreen
                    && !ViewModel.VideoPlayer.IsWindowedOutput
                    && !ViewModel.VideoPlayer.IsPreviewOnlyOutput
            };
            fullscreenItem.Click += async (_, _) =>
                await OpenProgramFullscreenAsync(target.Screen, target, target.DisplayName);
            screenMenu.Items.Add(fullscreenItem);
            projectorMenu.Items.Add(screenMenu);
        }
        menu.Items.Add(projectorMenu);
        menu.Items.Add(new Separator());

        var backdropPickItem = new MenuItem { Header = "Chọn ảnh nền sự kiện (Backdrop)…" };
        backdropPickItem.Click += async (_, _) => await ChooseEventBackdropImageAsync(activateAfterPick: true);
        menu.Items.Add(backdropPickItem);

        var captureItem = new MenuItem
        {
            Header = "Chụp màn hình (Chương trình)",
            Command = ViewModel.CaptureOutputScreenshotCommand
        };
        menu.Items.Add(captureItem);

        var captureFallbackItem = new MenuItem
        {
            Header = "Ảnh chụp trực tiếp (Sửa preview mờ/xám)",
            IsCheckable = true,
            IsChecked = ViewModel.Settings.Current.UseCapturePreviewFallback
        };
        captureFallbackItem.Click += async (_, _) =>
        {
            if (ViewModel is null) return;
            ViewModel.Settings.Current.UseCapturePreviewFallback = !ViewModel.Settings.Current.UseCapturePreviewFallback;
            _lastUseCapturePreviewFallback = ViewModel.Settings.Current.UseCapturePreviewFallback;
            await ViewModel.Settings.SaveAsync();
            RefreshKaraokeOnlyProgramPreviewCore(forceRestart: true);
        };
        menu.Items.Add(captureFallbackItem);
        menu.Items.Add(new Separator());
        var offItem = new MenuItem
        {
            Header = "Tắt Output ngoài (giữ Program)",
            Foreground = System.Windows.Media.Brushes.IndianRed,
            IsEnabled = ViewModel.IsKaraokeOutputOn && !ViewModel.VideoPlayer.IsPreviewOnlyOutput
        };
        offItem.Click += BtnProgramOutputOff_Click;
        menu.Items.Add(offItem);
    }

    private async Task OpenProgramInternalAsync()
    {
        if (ViewModel is null) return;
        ViewModel.VideoPlayer.SetPreviewOnlyOutput();
        if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
        {
            if (!await OpenKaraokeOutputAsync()) return;
        }
        else
        {
            ViewModel.VideoPlayer.EnsureOutputArmed();
        }
        if (ViewModel.IsVideoOutputEnabled)
            ViewModel.IsVideoOutputEnabled = false;
        ViewModel.VideoPlayer.SetPreviewOnlyOutput();
        RefreshKaraokeOnlyProgramPreview();
        ViewModel.ProgramOutputModeText = "OUTPUT OFF · LIVE";
        ViewModel.StatusMessage = "Output ngoài đã tắt · PROGRAM và phiên Karaoke vẫn đang chạy";
    }

    private async Task OpenProgramFullscreenAsync(
        System.Windows.Forms.Screen? screen,
        Models.VideoScreenInfo? screenInfo,
        string displayLabel)
    {
        if (ViewModel is null) return;
        if (screen is null)
        {
            ViewModel.StatusMessage = "Không tìm thấy màn hình đã chọn";
            return;
        }
        try
        {
            // Apply placement before opening so the window cannot flash on the wrong monitor.
            ViewModel.VideoPlayer.SetTargetScreen(screen, forceFullscreen: true);
            if (screenInfo is not null)
                ViewModel.SelectedVideoScreen = screenInfo;

            if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
            {
                if (!await OpenKaraokeOutputAsync()) return;
            }
            else
            {
                ViewModel.VideoPlayer.EnsureOutputArmed();
            }

            // Bảo đảm cửa sổ đã tạo cũng nhận đúng màn hình sau khi WebView sẵn sàng.
            ViewModel.VideoPlayer.SetTargetScreen(screen, forceFullscreen: true);
            RefreshKaraokeOnlyProgramPreviewAndSettledDpi();
            ViewModel.ProgramOutputModeText = $"{screenInfo?.ShortName ?? displayLabel} · FULLSCREEN";
            ViewModel.RefreshKaraokeStatusUi();
            SyncTvFullscreenStateToOperatorWebView();
            ViewModel.StatusMessage = $"Khung chiếu PROGRAM → {displayLabel} · FULLSCREEN (nhấn Esc hoặc ẨN MÀN TV để thu về preview)";
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Không mở được khung chiếu: {ex.Message}";
        }
    }

    private async Task OpenProgramWindowedAsync(Models.VideoScreenInfo? requestedScreen = null)
    {
        if (ViewModel is null) return;
        var target = requestedScreen
            ?? ViewModel.VideoScreens.FirstOrDefault(screen => screen.IsPrimary)
            ?? ViewModel.VideoScreens.OrderBy(screen => screen.Index).FirstOrDefault();
        if (target?.Screen is null)
        {
            ViewModel.StatusMessage = "Không tìm thấy màn hình để mở cửa sổ PROGRAM";
            return;
        }

        // Apply placement first to avoid a one-frame fullscreen jump during a live switch.
        // Do NOT overwrite ViewModel.SelectedVideoScreen so the user's saved fullscreen projector (e.g. M2) stays intact.
        ViewModel.VideoPlayer.SetWindowedOutput(true, target.Screen);
        if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
        {
            if (!await OpenKaraokeOutputAsync()) return;
        }
        else
        {
            ViewModel.VideoPlayer.EnsureOutputArmed();
        }
        ViewModel.VideoPlayer.SetWindowedOutput(true, target.Screen);
        RefreshKaraokeOnlyProgramPreviewAndSettledDpi();
        ViewModel.ProgramOutputModeText = $"{target.ShortName} · WINDOW";
        ViewModel.RefreshKaraokeStatusUi();
        SyncTvFullscreenStateToOperatorWebView();
        ViewModel.StatusMessage = $"Khung chiếu PROGRAM → {target.DisplayName} · CỬA SỔ";
    }

    private void RefreshKaraokeOnlyProgramPreviewAndSettledDpi()
    {
        RefreshKaraokeOnlyProgramPreview();
        Dispatcher.BeginInvoke(
            RefreshKaraokeOnlyProgramPreview,
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void BtnProgramOutputOff_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;

        // Only release the external screen. The offscreen master WebView remains alive,
        // so Program preview, playback position, session and queue are preserved.
        if (!ViewModel.IsKaraokeOutputOn)
        {
            ViewModel.ProgramOutputModeText = "ĐÃ TẮT";
            ViewModel.RefreshKaraokeStatusUi();
            ViewModel.StatusMessage = "Output đang tắt · chưa có phiên Karaoke đang chạy";
            return;
        }

        _autoOpenSecondaryArmed = false;
        if (ViewModel.IsVideoOutputEnabled)
            ViewModel.IsVideoOutputEnabled = false;
        ViewModel.VideoPlayer.SetPreviewOnlyOutput();
        RefreshKaraokeOnlyProgramPreview();
        ViewModel.ProgramOutputModeText = "PROGRAM · PREVIEW";
        ViewModel.RefreshKaraokeStatusUi();
        SyncTvFullscreenStateToOperatorWebView();
        ViewModel.StatusMessage = "Đã ẩn màn hình chiếu ngoài · PROGRAM và phiên Karaoke vẫn đang chạy";
    }

    /// <summary>Đẩy trạng thái Fullscreen thật của cửa sổ TV sang bảng điều khiển web bên trái.</summary>
    private void SyncTvFullscreenStateToOperatorWebView()
    {
        try
        {
            if (_isClosing || ViewModel is null) return;
            var core = KaraokeOnlyControlWebView.CoreWebView2;
            if (core is null) return;
            var isFull = ViewModel.IsKaraokeOutputOn && !ViewModel.VideoPlayer.IsPreviewOnlyOutput;
            core.PostWebMessageAsJson(
                $"{{\"type\":\"karaoke\",\"action\":\"windowFullscreenState\",\"isFullscreen\":{(isFull ? "true" : "false")}}}");
        }
        catch { /* ignore during startup/dispose */ }
    }

    private void IdleMemoryTimer_Tick(object? sender, EventArgs e)
    {
        if (_isClosing || ViewModel is null) return;
        if (ViewModel.IsOutputPlaying)
        {
            _lastKaraokeActiveUtc = DateTime.UtcNow;
            return;
        }
        if (!_karaokeMemoryTrimmed && (DateTime.UtcNow - _lastKaraokeActiveUtc) >= TimeSpan.FromMinutes(10))
        {
            if (_karaokeSecondaryWindow?.KaraokeWebView?.CoreWebView2 is { } core)
            {
                Helpers.WebView2Performance.TrimMemoryWorkingSet(core, lowMemory: true);
                _karaokeMemoryTrimmed = true;
            }
        }
    }

    /// <summary>Khôi phục nhanh Karaoke Player WebView2 mà vẫn giữ nguyên phiên & hàng chờ khách.</summary>
    public async Task<bool> RecoverKaraokePlayerKeepQueueAsync()
    {
        if (_isClosing || ViewModel is null) return false;
        try
        {
            if (!ViewModel.IsKaraokeOutputOn || _karaokeSecondaryWindow is not { IsLoaded: true })
            {
                ViewModel.VideoPlayer.SetPreviewOnlyOutput();
                await OpenKaraokeOutputAsync(skipRemoteNavigate: true);
            }
            else
            {
                await ApplyKaraokeUrlsToWebViewsAsync(navigateRemote: false, navigatePlayer: true, delayRemoteMs: 0);
            }
            RefreshKaraokeOnlyProgramPreviewCore(forceRestart: true);
            SyncTvFullscreenStateToOperatorWebView();
            ViewModel.StatusMessage = "✓ Đã khôi phục Karaoke Player (hàng chờ vẫn giữ nguyên)";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldMutePlayerInternally()
        => !_systemVolumeMonitor.IsAttached && _karaokeMuted;

    private void UpdateMuteButtonVisual(bool muted)
    {
        KaraokeMuteIcon.Icon = muted
            ? FontAwesome.Sharp.IconChar.VolumeMute
            : FontAwesome.Sharp.IconChar.VolumeUp;
        KaraokeMuteIcon.Foreground = muted
            ? (System.Windows.Media.Brush)FindResource("DangerBrush")
            : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        KaraokeMuteButton.ToolTip = muted
            ? "Bật lại âm thanh máy tính (Windows)"
            : "Tắt tiếng máy tính (Windows)";
        if (muted)
            KaraokeMuteButton.Background = MuteActiveDangerBrush;
        else
            KaraokeMuteButton.ClearValue(Button.BackgroundProperty);
    }

    private void AttachSystemVolumeMonitor(string? endpointId, bool applySafeStartup)
    {
        _systemVolumeReady = true;
        if (!_systemVolumeMonitor.TryAttach(endpointId, raiseInitialEvent: false))
            return;

        if (applySafeStartup && ViewModel is not null)
        {
            _systemVolumeMonitor.SetVolume(ViewModel.MasterVolume, unmuteIfPositive: false);
        }

        SyncSystemVolumeUi(_systemVolumeMonitor.CurrentVolume, _systemVolumeMonitor.IsMuted);
    }

    private void OnSystemVolumeChanged(double volume, bool isMuted)
    {
        if (_isClosing) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_isClosing) return;
            SyncSystemVolumeUi(volume, isMuted);
        });
    }

    private void SyncSystemVolumeUi(double volume, bool isMuted)
    {
        _syncingSystemVolumeFromOs = true;
        try
        {
            var clamped = Math.Clamp(double.IsFinite(volume) ? volume : 1.0, 0.0, 1.0);
            if (ViewModel is not null && Math.Abs(ViewModel.MasterVolume - clamped) > 0.004)
                ViewModel.MasterVolume = clamped;

            _karaokeMuted = isMuted;
            UpdateMuteButtonVisual(isMuted);
            // Reconcile WebView2 & Soundboard whenever OS endpoint attaches/updates
            ViewModel?.VideoPlayer.OutputWindow?.SetKaraokeMuted(ShouldMutePlayerInternally());
            ApplyEffectiveMasterVolumes();
        }
        finally
        {
            _syncingSystemVolumeFromOs = false;
        }
    }

    private void BtnKaraokeMute_Click(object sender, RoutedEventArgs e)
    {
        var targetMuted = !_karaokeMuted;
        if (_systemVolumeMonitor.SetMute(targetMuted))
        {
            _karaokeMuted = targetMuted;
            UpdateMuteButtonVisual(_karaokeMuted);
            ViewModel?.VideoPlayer.OutputWindow?.SetKaraokeMuted(false);
            if (ViewModel is { } vm)
            {
                ApplyAllSoundEffectVolumes();
                vm.StatusMessage = _karaokeMuted
                    ? "🔇 Đã tắt tiếng máy tính (Windows Muted)"
                    : "🔊 Đã bật lại âm thanh máy tính";
            }
            return;
        }

        _karaokeMuted = targetMuted;
        UpdateMuteButtonVisual(_karaokeMuted);
        ViewModel?.VideoPlayer.OutputWindow?.SetKaraokeMuted(_karaokeMuted);
        if (ViewModel is { } fallbackVm)
        {
            ApplyAllSoundEffectVolumes();
            fallbackVm.StatusMessage = _karaokeMuted ? "PROGRAM đã tắt tiếng (MUTED)" : "PROGRAM đã bật lại âm thanh";
        }
    }

    private void LoadKaraokeAudioOutputs(bool applySavedSelection)
    {
        if (ViewModel is null) return;
        try
        {
            _loadingKaraokeAudioOutputs = true;
            var endpoints = WindowsAudioOutputService.GetActiveOutputs();
            KaraokeAudioOutputDevices.Clear();
            foreach (var endpoint in endpoints)
                KaraokeAudioOutputDevices.Add(endpoint);

            var savedId = ViewModel.Settings.Current.KaraokeAudioEndpointId;
            var selected = endpoints.FirstOrDefault(endpoint =>
                               string.Equals(endpoint.Id, savedId, StringComparison.OrdinalIgnoreCase))
                           ?? endpoints.FirstOrDefault(endpoint => endpoint.IsDefault)
                           ?? endpoints.FirstOrDefault();
            KaraokeAudioOutputCombo.SelectedValue = selected?.Id;

            if (applySavedSelection && selected is not null && !string.IsNullOrWhiteSpace(savedId))
                ApplyKaraokeAudioOutput(selected, save: false);
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Không đọc được thiết bị âm thanh: {ex.Message}";
        }
        finally
        {
            _loadingKaraokeAudioOutputs = false;
        }
    }

    private async void KaraokeAudioOutputCombo_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loadingKaraokeAudioOutputs ||
            KaraokeAudioOutputCombo.SelectedItem is not Models.AudioOutputEndpoint endpoint)
            return;

        try
        {
            if (ApplyKaraokeAudioOutput(endpoint, save: true) && ViewModel is not null)
                await ViewModel.Settings.SaveAsync();
        }
        catch (Exception ex)
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"Lỗi lưu AUDIO OUT: {ex.Message}";
        }
    }

    private void RefreshKaraokeAudioOutputs_Click(object sender, RoutedEventArgs e)
    {
        LoadKaraokeAudioOutputs(applySavedSelection: false);
        AttachSystemVolumeMonitor(KaraokeAudioOutputCombo.SelectedValue as string, applySafeStartup: false);
    }

    private bool ApplyKaraokeAudioOutput(Models.AudioOutputEndpoint endpoint, bool save)
    {
        if (ViewModel is null) return false;
        try
        {
            WindowsAudioOutputService.SetDefaultOutput(endpoint.Id);

            // BASS phát soundboard bằng engine riêng; chuyển nó sang thiết bị cùng tên nếu tìm thấy.
            var bassDevices = ViewModel.AudioEngine.GetOutputDevices();
            var bassDevice = bassDevices
                .Where(device => device.IsEnabled && device.Index != 0)
                .Select(device => (Device: device, Score: AudioDeviceMatchScore(endpoint.Name, device.Name)))
                .Where(pair => pair.Score > 0)
                .OrderByDescending(pair => pair.Score)
                .Select(pair => pair.Device)
                .FirstOrDefault();
            if (bassDevice is not null && ViewModel.AudioEngine.CurrentDeviceIndex != bassDevice.Index)
            {
                StopAllSoundEffects();
                if (ViewModel.AudioEngine.SwitchDevice(bassDevice.Index))
                {
                    _soundEffectAudioInitialized = ViewModel.AudioEngine.CurrentDeviceIndex != 0;
                    ViewModel.Settings.Current.AudioDeviceIndex = bassDevice.Index;
                    ViewModel.Settings.Current.AudioDeviceName = bassDevice.Name;
                }
                else
                {
                    _soundEffectAudioInitialized = false;
                }
            }

            if (save)
            {
                ViewModel.Settings.Current.KaraokeAudioEndpointId = endpoint.Id;
                ViewModel.Settings.Current.KaraokeAudioEndpointName = endpoint.Name;
                _ = ViewModel.Settings.SaveDebouncedAsync();
            }
            AttachSystemVolumeMonitor(endpoint.Id, applySafeStartup: false);
            ViewModel.StatusMessage = bassDevice is null
                ? $"AUDIO OUT → {endpoint.Name} · Karaoke đã chuyển, chưa ghép được Soundboard"
                : $"AUDIO OUT → {endpoint.Name} · Karaoke + Soundboard";
            return true;
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Không chuyển được AUDIO OUT: {ex.Message}";
            return false;
        }
    }

    private static string NormalizeAudioDeviceName(string? value)
        => new((value ?? string.Empty).Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant).ToArray());

    private static int AudioDeviceMatchScore(string endpointRaw, string bassRaw)
    {
        var endpoint = NormalizeAudioDeviceName(endpointRaw);
        var bass = NormalizeAudioDeviceName(bassRaw);
        if (endpoint.Length == 0 || bass.Length == 0) return 0;
        if (endpoint == bass) return 100;
        if (endpoint.Contains(bass, StringComparison.Ordinal) ||
            bass.Contains(endpoint, StringComparison.Ordinal)) return 80;

        var endpointTokens = ExtractDeviceTokens(endpointRaw);
        var bassTokens = ExtractDeviceTokens(bassRaw);
        if (endpointTokens.Count > 0 && bassTokens.Count > 0)
        {
            int shared = endpointTokens.Count(tok =>
                bassTokens.Any(bt => bt.Contains(tok, StringComparison.Ordinal) || tok.Contains(bt, StringComparison.Ordinal)));
            if (shared > 0)
                return 40 + shared * 10;
        }
        return 0;
    }

    private static List<string> ExtractDeviceTokens(string raw)
        => raw.Split(new[] { ' ', '(', ')', '[', ']', '-', '_', '/' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeAudioDeviceName)
            .Where(t => t.Length >= 3 && t is not ("speakers" or "headphones" or "audio" or "output" or "device" or "high" or "definition"))
            .ToList();

    private void KaraokeProgressSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        => _karaokeProgressSeeking = true;

    private async void KaraokeProgressSlider_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_karaokeProgressSeeking) return;
        _karaokeProgressSeeking = false;
        var position = KaraokeProgressSlider.Value;
        KaraokeElapsedText.Text = FormatKaraokeTime(position);
        try
        {
            if (ViewModel?.ActiveProgramSource == Models.ShowProgramSourceKind.LocalVideo)
            {
                ViewModel.SeekActiveLocalVideo(position);
                return;
            }
            if (ViewModel?.VideoPlayer.OutputWindow is { } outputWindow)
                await outputWindow.SeekKaraokeAsync(position);
        }
        catch (Exception ex)
        {
            if (ViewModel is not null)
                ViewModel.StatusMessage = $"Lỗi tua Karaoke: {ex.Message}";
        }
    }

    private void ResetKaraokeProgress()
    {
        _karaokeProgressSeeking = false;
        KaraokeProgressSlider.Maximum = 1;
        KaraokeProgressSlider.Value = 0;
        KaraokeElapsedText.Text = "0:00";
        KaraokeDurationText.Text = "0:00";
    }

    /// <summary>
    /// Tự động nhận diện màn hình phụ thực tế:
    /// Ưu tiên màn hình KHÁC với màn hình mà cửa sổ điều khiển chính (MainWindow) đang mở trên đó.
    /// Giúp tránh triệt để lỗi Windows nhận nhầm Màn 2 là màn chính hoặc TV là Primary.
    /// </summary>
    private Models.VideoScreenInfo? ResolveSmartSecondaryScreen()
    {
        if (ViewModel is null || ViewModel.VideoScreens.Count == 0) return null;

        try
        {
            var appScreen = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            var secondary = ViewModel.VideoScreens.FirstOrDefault(s =>
                s.Screen is not null && !string.Equals(s.DeviceName, appScreen.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (secondary is not null)
                return secondary;
        }
        catch { /* ignore */ }

        return ViewModel.VideoScreens.FirstOrDefault(s => !s.IsPrimary)
            ?? ViewModel.VideoScreens.Skip(1).FirstOrDefault()
            ?? ViewModel.VideoScreens.FirstOrDefault();
    }

    private async void BtnProgramScreen1Window_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            // Nút CỬA SỔ luôn mở khung chiếu kèm tab taskbar lên Màn 1 (Primary).
            var target = ViewModel.VideoScreens.FirstOrDefault(s => s.IsPrimary)
                ?? ViewModel.VideoScreens.OrderBy(s => s.Index).FirstOrDefault();
            await OpenProgramWindowedAsync(target);
        }
        catch
        {
            await OpenProgramWindowedAsync();
        }
    }

    private async void BtnProgramScreen2Fullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;

        // 1. Ưu tiên màn hình mà người dùng đã chỉ định trong ComboBox "MÀN FULL"
        var targetScreen = ViewModel.SelectedVideoScreen;

        // 2. Nếu chưa chọn hoặc không hợp lệ, tự động nhận diện màn hình phụ thông minh (khác với màn app đang mở)
        if (targetScreen?.Screen is null)
        {
            targetScreen = ResolveSmartSecondaryScreen();
            if (targetScreen is not null)
                ViewModel.SelectedVideoScreen = targetScreen;
        }

        if (targetScreen?.Screen is null)
        {
            ViewModel.StatusMessage = "Chưa tìm thấy màn hình ngoài · hãy cắm màn hình rồi bấm nút ↻ để quét lại";
            return;
        }

        await OpenProgramFullscreenAsync(targetScreen.Screen, targetScreen, targetScreen.DisplayName);
    }

    private void Settings_SettingsChanged(object? sender, EventArgs e)
    {
        void RefreshAndReconcile()
        {
            if (ViewModel is not null)
            {
                var currentDev = ViewModel.AudioEngine.CurrentDeviceIndex;
                if (_lastAppliedBassDeviceIndex != currentDev && _soundEffectHandles.Count > 0)
                {
                    StopAllSoundEffects(refresh: false);
                    _soundEffectAudioInitialized = currentDev != 0;
                }
                _lastAppliedBassDeviceIndex = currentDev;
                if (ViewModel.IsMcTalkoverActive)
                {
                    _mcDuckMultiplier = Math.Clamp(ViewModel.Settings.Current.McTalkoverVolumePercent, 5, 50) / 100.0;
                    ApplyEffectiveMasterVolumes();
                }
                PostToKaraokePlayer("{\"type\":\"stage\",\"action\":\"reloadIdleConfig\"}", masterOnly: true);
                var capturePref = ViewModel.Settings.Current.UseCapturePreviewFallback;
                if (capturePref != _lastUseCapturePreviewFallback)
                {
                    _lastUseCapturePreviewFallback = capturePref;
                    RefreshKaraokeOnlyProgramPreviewCore(forceRestart: true);
                }
            }
            var effects = ViewModel?.Settings.Current.KaraokeSoundEffects;
            foreach (var activeId in _soundEffectHandles.Keys.ToArray())
            {
                var current = effects?.FirstOrDefault(effect =>
                    string.Equals(effect.Id, activeId, StringComparison.OrdinalIgnoreCase));
                if (!_soundEffectPlaybackModels.TryGetValue(activeId, out var playingModel)
                    || !ReferenceEquals(current, playingModel))
                    StopSoundEffect(activeId, refresh: false);
            }
            if (_selectedSoundEffect is not null
                && effects?.Any(effect => ReferenceEquals(effect, _selectedSoundEffect)) != true)
                _selectedSoundEffect = null;
            SyncSoundEffectHotkeys();
            RefreshSoundEffectsBoard();
        }

        if (Dispatcher.CheckAccess())
            RefreshAndReconcile();
        else
            Dispatcher.BeginInvoke(RefreshAndReconcile);
    }

    private void SyncSoundEffectHotkeys()
    {
        if (ViewModel is null) return;

        foreach (var id in _registeredSoundEffectHotkeys)
            ViewModel.HotkeyService.Unregister(id);
        _registeredSoundEffectHotkeys.Clear();

        var conflictCount = 0;
        foreach (var effect in ViewModel.Settings.Current.KaraokeSoundEffects)
        {
            if (string.IsNullOrWhiteSpace(effect.HotkeyText)
                || !Guid.TryParse(effect.Id, out var id)
                || !Helpers.HotkeyUtil.TryParse(effect.HotkeyText, out var key, out var modifiers)
                || HasConfiguredActionConflict(effect.HotkeyText)
                || !ViewModel.HotkeyService.Register(id, effect.HotkeyText, key, modifiers))
            {
                if (!string.IsNullOrWhiteSpace(effect.HotkeyText))
                    conflictCount++;
                continue;
            }

            _registeredSoundEffectHotkeys.Add(id);
        }

        if (conflictCount > 0)
            ViewModel.StatusMessage = $"⚠ {conflictCount} hotkey hiệu ứng đang bị trùng nên chưa được kích hoạt";
    }

    private bool HasConfiguredActionConflict(string hotkeyText)
        => ViewModel?.Settings.Current.Hotkeys.Values.Any(binding =>
            !string.IsNullOrWhiteSpace(binding)
            && string.Equals(binding, hotkeyText, StringComparison.OrdinalIgnoreCase)) == true;

    private async void OnSoundEffectHotkeyPressed(string effectId)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => OnSoundEffectHotkeyPressed(effectId)));
            return;
        }

        var effect = ViewModel?.Settings.Current.KaraokeSoundEffects.FirstOrDefault(item =>
            string.Equals(item.Id, effectId, StringComparison.OrdinalIgnoreCase));
        if (effect is not null)
            await ToggleSoundEffectAsync(effect);
    }

    private void RefreshSoundEffectsBoard()
    {
        if (!IsInitialized || ViewModel is null) return;
        ViewModel.SyncSoundEffectsFromSettings();
        SoundEffectsEmptyText.Visibility = ViewModel.HasSoundEffects
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateSoundEffectTransport();
    }

    private void SyncSoundEffectTimerState()
    {
        bool needTimer = _soundEffectHandles.Count > 0;
        if (needTimer && !_soundEffectTimer.IsEnabled)
            _soundEffectTimer.Start();
        else if (!needTimer && _soundEffectTimer.IsEnabled)
            _soundEffectTimer.Stop();
    }

    private async void BtnAddSoundEffects_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Thêm âm thanh vào Soundboard",
                Filter = "File âm thanh|*.mp3;*.wav;*.m4a;*.aac;*.wma;*.flac;*.ogg;*.opus|Tất cả file|*.*",
                Multiselect = true
            };
            if (dialog.ShowDialog(this) != true) return;

            var effects = ViewModel.Settings.Current.KaraokeSoundEffects;
            foreach (var filePath in dialog.FileNames)
            {
                if (effects.Count >= 200) break;
                var defaultName = System.IO.Path.GetFileNameWithoutExtension(filePath);
                var name = defaultName;
                if (dialog.FileNames.Length == 1)
                {
                    var nameDialog = new Controls.Dialogs.InputDialog(
                        "Tên hiệu ứng", "Nhập tên hiển thị trên nút:", defaultName) { Owner = this };
                    if (nameDialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(nameDialog.Result))
                        name = nameDialog.Result.Trim();
                }

                effects.Add(new Models.KaraokeSoundEffect
                {
                    Name = name,
                    FilePath = filePath
                });
            }

            await SaveSoundEffectsAsync();
            ViewModel.StatusMessage = $"Đã thêm {dialog.FileNames.Length} hiệu ứng âm thanh";
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Lỗi thêm hiệu ứng: {ex.Message}";
        }
    }

    private async void SoundEffectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Models.KaraokeSoundEffect effect } || ViewModel is null)
            return;

        await ToggleSoundEffectAsync(effect);
    }

    private async Task ToggleSoundEffectAsync(Models.KaraokeSoundEffect effect)
    {
        if (ViewModel is null) return;

        _selectedSoundEffect = effect;
        UpdateSoundEffectTransport();

        if (_soundEffectHandles.TryGetValue(effect.Id, out var existingHandle))
        {
            if (ViewModel.AudioEngine.IsPlaying(existingHandle))
            {
                ViewModel.AudioEngine.Pause(existingHandle);
                effect.IsPlaying = false;
                effect.IsPaused = true;
                ViewModel.UpdateSoundEffectLiveProgress(
                    effect,
                    Math.Max(0, ViewModel.AudioEngine.GetPosition(existingHandle)),
                    Math.Max(effect.DurationSeconds, ViewModel.AudioEngine.GetDuration(existingHandle)));
                ViewModel.StatusMessage = $"Tạm dừng hiệu ứng: {effect.Name}";
            }
            else
            {
                ViewModel.AudioEngine.Resume(existingHandle);
                effect.IsPlaying = true;
                effect.IsPaused = false;
                ViewModel.StatusMessage = $"Tiếp tục hiệu ứng: {effect.Name}";
            }
            RefreshSoundEffectsBoard();
            return;
        }

        await StartSoundEffectAsync(effect);
    }

    private async Task StartSoundEffectAsync(Models.KaraokeSoundEffect effect)
    {
        if (ViewModel is null || _loadingSoundEffects.Contains(effect.Id)) return;

        if (!System.IO.File.Exists(effect.FilePath))
        {
            ViewModel.StatusMessage = $"Không tìm thấy file hiệu ứng: {effect.Name}";
            MessageBox.Show(this, "File âm thanh không còn tồn tại. Hãy chuột phải và chọn Đổi file âm thanh.",
                "Thiếu file hiệu ứng", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!EnsureSoundEffectAudio()) return;
        _loadingSoundEffects.Add(effect.Id);
        _selectedSoundEffect = effect;
        ViewModel.StatusMessage = $"Đang nạp hiệu ứng: {effect.Name}";
        try
        {
            var handle = await ViewModel.AudioEngine.LoadAsync(effect.FilePath);
            // BASS stream handles are unsigned DWORDs represented by ManagedBass as int.
            // A valid handle can therefore be negative (for example 0x80000001).
            if (handle is 0 or -1)
            {
                ViewModel.StatusMessage = $"Không phát được hiệu ứng {effect.Name} · kiểm tra định dạng file hoặc thiết bị âm thanh";
                return;
            }

            if (!ViewModel.Settings.Current.KaraokeSoundEffects.Any(item => ReferenceEquals(item, effect)))
            {
                ViewModel.AudioEngine.Stop(handle);
                return;
            }

            _soundEffectHandles[effect.Id] = handle;
            _soundEffectPlaybackModels[effect.Id] = effect;
            ViewModel.UpdateSoundEffectLiveProgress(
                effect,
                0,
                Math.Max(0, ViewModel.AudioEngine.GetDuration(handle)));
            effect.IsPlaying = true;
            effect.IsPaused = false;
            ViewModel.AudioEngine.SetVolume(handle, GetEffectiveSoundEffectVolume(effect));
            ViewModel.AudioEngine.SetLoop(handle, effect.Loop);
            ViewModel.AudioEngine.Play(handle);
            RefreshSoundEffectsBoard();
            ViewModel.StatusMessage = $"Hiệu ứng → {effect.Name}";
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Không phát được hiệu ứng {effect.Name}: {ex.Message}";
        }
        finally
        {
            _loadingSoundEffects.Remove(effect.Id);
            UpdateSoundEffectTransport();
        }
    }

    private bool EnsureSoundEffectAudio()
    {
        if (ViewModel is null) return false;
        if (_soundEffectAudioInitialized && ViewModel.AudioEngine.CurrentDeviceIndex > 0)
            return true;
        ViewModel.AudioEngine.ConfigureBuffer(ViewModel.Settings.Current.AudioBufferMs);
        _soundEffectAudioInitialized = ViewModel.AudioEngine.Initialize(
            ViewModel.Settings.Current.AudioDeviceIndex)
            && ViewModel.AudioEngine.CurrentDeviceIndex != 0;
        if (!_soundEffectAudioInitialized)
        {
            ViewModel.StatusMessage = "Không khởi tạo được thiết bị âm thanh cho Soundboard";
            MessageBox.Show(this,
                "Không mở được thiết bị âm thanh. Hãy kiểm tra loa/mixer đang kết nối rồi thử lại.",
                "Soundboard", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return _soundEffectAudioInitialized;
    }

    private void SoundEffectAudio_ChannelEnded(object? sender, int handle)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var pair = _soundEffectHandles.FirstOrDefault(item => item.Value == handle);
            if (string.IsNullOrEmpty(pair.Key)) return;
            if (_soundEffectPlaybackModels.TryGetValue(pair.Key, out var effect) && effect.Loop)
                return;
            StopSoundEffect(pair.Key);
        });
    }

    private void StopSoundEffect(string effectId, bool refresh = true)
    {
        if (_soundEffectHandles.Remove(effectId, out var handle) && ViewModel is not null)
        {
            try { ViewModel.AudioEngine.Stop(handle); } catch { /* best effort */ }
        }

        if (_soundEffectPlaybackModels.Remove(effectId, out var playbackModel))
            ViewModel?.ResetSoundEffectProgress(playbackModel);

        var effect = ViewModel?.Settings.Current.KaraokeSoundEffects
            .FirstOrDefault(item => string.Equals(item.Id, effectId, StringComparison.OrdinalIgnoreCase));
        if (effect is not null)
            ViewModel?.ResetSoundEffectProgress(effect);
        if (refresh)
        {
            RefreshSoundEffectsBoard();
            UpdateSoundEffectTransport();
        }
    }

    private void StopAllSoundEffects(bool refresh = true)
    {
        foreach (var effectId in _soundEffectHandles.Keys.ToArray())
            StopSoundEffect(effectId, refresh: false);
        if (refresh)
        {
            RefreshSoundEffectsBoard();
            UpdateSoundEffectTransport();
        }
    }

    private void BtnStopAllSoundEffects_Click(object sender, RoutedEventArgs e)
    {
        StopAllSoundEffects();
        if (ViewModel is not null)
            ViewModel.StatusMessage = "Đã dừng toàn bộ hiệu ứng âm thanh";
    }

    private void UpdateSoundEffectTransport()
    {
        if (ViewModel is not null)
        {
            foreach (var (effectId, activeHandle) in _soundEffectHandles)
            {
                if (_soundEffectPlaybackModels.TryGetValue(effectId, out var activeEffect))
                {
                    var activeDur = Math.Max(activeEffect.DurationSeconds, ViewModel.AudioEngine.GetDuration(activeHandle));
                    var activePos = Math.Max(0, ViewModel.AudioEngine.GetPosition(activeHandle));
                    ViewModel.UpdateSoundEffectLiveProgress(activeEffect, activePos, activeDur);
                }
            }
        }

        var effect = _selectedSoundEffect;
        if (effect is null)
        {
            SoundEffectTransportPanel.Visibility = Visibility.Collapsed;
            SyncSoundEffectTimerState();
            return;
        }

        SoundEffectTransportPanel.Visibility = Visibility.Visible;
        if (!string.Equals(SoundEffectTransportTitle.Text, effect.Name, StringComparison.Ordinal))
            SoundEffectTransportTitle.Text = effect.Name;
        var duration = effect.DurationSeconds;
        var position = effect.PositionSeconds;
        if (ViewModel is not null && _soundEffectHandles.TryGetValue(effect.Id, out var handle))
        {
            duration = Math.Max(duration, ViewModel.AudioEngine.GetDuration(handle));
            position = Math.Max(0, ViewModel.AudioEngine.GetPosition(handle));
            ViewModel.UpdateSoundEffectLiveProgress(effect, position, duration);
        }

        if (!_soundEffectSeeking)
        {
            SoundEffectSeekSlider.Maximum = Math.Max(1, duration);
            SoundEffectSeekSlider.Value = Math.Clamp(position, 0, SoundEffectSeekSlider.Maximum);
        }
        var timeText = $"{FormatSoundEffectTime(position)} / {FormatSoundEffectTime(duration)}";
        if (!string.Equals(SoundEffectTransportTime.Text, timeText, StringComparison.Ordinal))
            SoundEffectTransportTime.Text = timeText;
        _updatingSoundEffectVolumeUi = true;
        try
        {
            var effectVolume = double.IsFinite(effect.Volume) ? Math.Clamp(effect.Volume, 0, 1) : 1;
            if (Math.Abs(SoundEffectVolumeSlider.Value - effectVolume) > 0.0001)
                SoundEffectVolumeSlider.Value = effectVolume;
            var volText = $"{effectVolume:P0}";
            if (!string.Equals(SoundEffectVolumeText.Text, volText, StringComparison.Ordinal))
                SoundEffectVolumeText.Text = volText;
        }
        finally
        {
            _updatingSoundEffectVolumeUi = false;
        }
        SoundEffectPlayPauseButton.Content = effect.IsPlaying ? "PAUSE" : "PLAY";
        SoundEffectLoopButton.Content = effect.Loop ? "LOOP: ON" : "LOOP: OFF";
        if (effect.Loop)
        {
            if (!ReferenceEquals(SoundEffectLoopButton.Background, SoundEffectLoopActiveBrush))
                SoundEffectLoopButton.Background = SoundEffectLoopActiveBrush;
        }
        else
        {
            SoundEffectLoopButton.ClearValue(Button.BackgroundProperty);
        }
        SyncSoundEffectTimerState();
    }

    private static string FormatSoundEffectTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }

    private double GetEffectiveKaraokeVolume()
        => _systemVolumeMonitor.IsAttached
            ? Math.Clamp(_mcDuckMultiplier, 0, 1)
            : Math.Clamp((ViewModel?.MasterVolume ?? 1.0) * _mcDuckMultiplier, 0, 1);

    private void ApplyEffectiveMasterVolumes()
    {
        ViewModel?.VideoPlayer.OutputWindow?.SetKaraokeVolume(GetEffectiveKaraokeVolume());
        ViewModel?.ApplyShowCueDuckMultiplier(_mcDuckMultiplier);
        ApplyAllSoundEffectVolumes();
    }

    private async void BtnMcTalkover_Click(object sender, RoutedEventArgs e)
        => await ToggleMcTalkoverAsync();

    private async Task ToggleMcTalkoverAsync()
    {
        if (ViewModel is null || _isClosing) return;

        var enabling = !ViewModel.IsMcTalkoverActive;
        ViewModel.IsMcTalkoverActive = enabling;

        var duckPercent = Math.Clamp(ViewModel.Settings.Current.McTalkoverVolumePercent, 5, 50);
        var startMult = _mcDuckMultiplier;
        var targetMult = enabling ? duckPercent / 100.0 : 1.0;
        var baseFadeMs = Math.Clamp(ViewModel.Settings.Current.McTalkoverFadeMs, 150, 2000);
        var durationMs = enabling ? baseFadeMs : Math.Min(2000, (int)Math.Round(baseFadeMs * 1.15));

        var previous = _mcTalkoverCts;
        var cts = new CancellationTokenSource();
        _mcTalkoverCts = cts;
        previous?.Cancel();
        previous?.Dispose();

        ViewModel.StatusMessage = enabling
            ? $"🎤 MC NÓI · Đang hạ êm nhạc nền xuống {duckPercent}% (nhấn F9 để nâng lại)"
            : "🔊 MC NÓI TẮT · Đang nâng nhạc nền trở lại mức chuẩn";

        try
        {
            const int steps = 18;
            var stepDelayMs = Math.Max(15, durationMs / steps);
            for (var i = 1; i <= steps; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var t = i / (double)steps;
                // Smooth cubic ease-in-out
                var eased = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
                _mcDuckMultiplier = startMult + (targetMult - startMult) * eased;
                ApplyEffectiveMasterVolumes();
                await Task.Delay(stepDelayMs, cts.Token);
            }

            _mcDuckMultiplier = targetMult;
            ApplyEffectiveMasterVolumes();
        }
        catch (OperationCanceledException) { /* superseded by rapid toggle */ }
        catch { /* ignore */ }
    }

    private void BtnEventBackdrop_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var enable = !ViewModel.IsEventBackdropActive;
        var imagePath = ViewModel.Settings.Current.EmergencySafeSceneImagePath;
        var ok = ViewModel.VideoPlayer.SetEventBackdrop(enable, imagePath);
        if (enable && ok)
        {
            var hasCustom = !string.IsNullOrWhiteSpace(imagePath) && System.IO.File.Exists(imagePath);
            ViewModel.StatusMessage = hasCustom
                ? $"🖼 Đang chiếu Ảnh nền sự kiện: {System.IO.Path.GetFileName(imagePath)}"
                : "🖼 Đang chiếu Ảnh nền sự kiện (logo mặc định · chuột phải nút NỀN để chọn ảnh riêng)";
        }
        else if (!enable)
        {
            ViewModel.StatusMessage = "🖼 Đã tắt Ảnh nền sự kiện · quay lại màn hình Karaoke";
        }
    }

    private async void BtnEventBackdrop_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        await ChooseEventBackdropImageAsync(activateAfterPick: true);
    }

    private async Task ChooseEventBackdropImageAsync(bool activateAfterPick)
    {
        if (ViewModel is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Chọn ảnh nền sự kiện (Backdrop / Logo / Ảnh cưới)",
            Filter = "File ảnh|*.png;*.jpg;*.jpeg;*.bmp;*.webp|Tất cả file|*.*",
            FileName = ViewModel.Settings.Current.EmergencySafeSceneImagePath
        };
        if (dialog.ShowDialog(this) != true) return;

        ViewModel.Settings.Current.EmergencySafeSceneImagePath = dialog.FileName;
        await ViewModel.Settings.SaveAsync();
        if (activateAfterPick || ViewModel.IsEventBackdropActive)
            ViewModel.VideoPlayer.SetEventBackdrop(true, dialog.FileName);
        ViewModel.StatusMessage = $"🖼 Đã đặt Ảnh nền sự kiện: {System.IO.Path.GetFileName(dialog.FileName)}";
    }

    private void BtnEventBlackout_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var enable = !ViewModel.IsLedBlackout;
        ViewModel.VideoPlayer.SetBlackout(enable);
        ViewModel.StatusMessage = enable
            ? "⬛ BLACKOUT ON · Màn hình chiếu đã tắt đen (nhạc và phiên vẫn giữ)"
            : "⬛ BLACKOUT OFF · Đã hiển thị lại màn hình chiếu";
    }

    private void BtnEventCountdown_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var menu = new ContextMenu();

        void AddPreset(string label, int seconds, string title)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                ViewModel.VideoPlayer.StartCountdown(seconds, title);
                ViewModel.StatusMessage = $"⏱ Đếm ngược sân khấu: {label}";
            };
            menu.Items.Add(item);
        }

        AddPreset("⏱ 10 giây (Khai mạc nhanh)", 10, "SẮP BẮT ĐẦU");
        AddPreset("⏱ 1 phút (01:00)", 60, "SẮP BẮT ĐẦU CHƯƠNG TRÌNH");
        AddPreset("⏱ 3 phút (03:00)", 180, "SẮP BẮT ĐẦU CHƯƠNG TRÌNH");
        AddPreset("⏱ 5 phút (05:00)", 300, "CHƯƠNG TRÌNH SẮP BẮT ĐẦU");
        AddPreset("⏱ 10 phút (10:00)", 600, "CHƯƠNG TRÌNH SẮP BẮT ĐẦU");
        menu.Items.Add(new Separator());

        var customItem = new MenuItem { Header = "✎ Nhập thời gian tùy chỉnh (mm:ss hoặc giây)…" };
        customItem.Click += (_, _) =>
        {
            var dlg = new Controls.Dialogs.InputDialog(
                "Đếm ngược sự kiện",
                "Nhập thời gian (vd: 2:30 hoặc 90 giây):",
                "03:00")
            {
                Owner = this
            };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.Result)) return;
            if (!TryParseCountdownSeconds(dlg.Result, out var totalSeconds))
            {
                MessageBox.Show(this, "Định dạng không hợp lệ. Hãy nhập dạng 2:30 hoặc số giây (vd: 90).",
                    "Đếm ngược sự kiện", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ViewModel.VideoPlayer.StartCountdown(totalSeconds, "SẮP BẮT ĐẦU CHƯƠNG TRÌNH");
            ViewModel.StatusMessage = $"⏱ Đếm ngược sân khấu: {FormatKaraokeTime(totalSeconds)}";
        };
        menu.Items.Add(customItem);

        menu.Items.Add(new Separator());
        var stopItem = new MenuItem
        {
            Header = "⬛ Tắt đếm ngược",
            Foreground = System.Windows.Media.Brushes.IndianRed,
            IsEnabled = ViewModel.IsCountdownActive
        };
        stopItem.Click += (_, _) =>
        {
            ViewModel.VideoPlayer.StopCountdown();
            ViewModel.StatusMessage = "⏱ Đã tắt đồng hồ đếm ngược";
        };
        menu.Items.Add(stopItem);

        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
    }

    private static bool TryParseCountdownSeconds(string raw, out int totalSeconds)
    {
        totalSeconds = 0;
        var text = raw.Trim();
        if (string.IsNullOrEmpty(text)) return false;

        if (text.Contains(':'))
        {
            var parts = text.Split(':');
            if (parts.Length == 2 &&
                int.TryParse(parts[0].Trim(), out var mins) &&
                int.TryParse(parts[1].Trim(), out var secs) &&
                mins >= 0 && secs >= 0 && secs < 60)
            {
                totalSeconds = mins * 60 + secs;
                return totalSeconds > 0 && totalSeconds <= 36000;
            }
            return false;
        }

        if (int.TryParse(text, out var directSeconds) && directSeconds > 0 && directSeconds <= 36000)
        {
            totalSeconds = directSeconds;
            return true;
        }
        return false;
    }

    private async void BtnEventMarquee_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        var dlg = new Views.MarqueeDialog(
            ViewModel.VideoPlayer.ActiveMarqueeText,
            ViewModel.VideoPlayer.ActiveMarqueeAtTop,
            ViewModel.Settings.Current.EventMarqueePresets)
        {
            Owner = this
        };
        var accepted = dlg.ShowDialog() == true;

        if (dlg.PresetsModified)
        {
            ViewModel.Settings.Current.EventMarqueePresets = dlg.UpdatedPresets;
            await ViewModel.Settings.SaveAsync();
        }

        if (!accepted) return;

        if (dlg.ClearRequested)
        {
            ViewModel.VideoPlayer.SetMarquee(null);
            ViewModel.StatusMessage = "📢 Đã tắt chữ chạy sự kiện";
        }
        else
        {
            ViewModel.VideoPlayer.SetMarquee(dlg.ResultText, dlg.PlaceAtTop);
            ViewModel.StatusMessage = $"📢 Đang chạy chữ sự kiện: {dlg.ResultText}";
        }
    }

    private void BtnClearMarqueeQuick_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.VideoPlayer.SetMarquee(null);
        ViewModel.StatusMessage = "📢 Đã tắt chữ chạy sự kiện";
    }

    private double GetEffectiveSoundEffectVolume(Models.KaraokeSoundEffect effect)
    {
        if (ShouldMutePlayerInternally() || ViewModel is null) return 0;
        var effectVolume = double.IsFinite(effect.Volume) ? Math.Clamp(effect.Volume, 0, 1) : 1;
        var baseGain = _systemVolumeMonitor.IsAttached
            ? Math.Clamp(_mcDuckMultiplier, 0, 1)
            : Math.Clamp(ViewModel.MasterVolume * _mcDuckMultiplier, 0, 1);
        return baseGain * effectVolume;
    }

    private void ApplyAllSoundEffectVolumes()
    {
        if (ViewModel is null) return;
        foreach (var (effectId, handle) in _soundEffectHandles)
        {
            if (_soundEffectPlaybackModels.TryGetValue(effectId, out var effect))
                ViewModel.AudioEngine.SetVolume(handle, GetEffectiveSoundEffectVolume(effect));
        }
    }

    private async void SoundEffectVolumeSlider_ValueChanged(
        object sender,
        RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSoundEffectVolumeUi || ViewModel is null || _selectedSoundEffect is not { } effect)
            return;

        effect.Volume = Math.Clamp(e.NewValue, 0, 1);
        SoundEffectVolumeText.Text = $"{effect.Volume:P0}";
        if (_soundEffectHandles.TryGetValue(effect.Id, out var handle))
            ViewModel.AudioEngine.SetVolume(handle, GetEffectiveSoundEffectVolume(effect));

        try
        {
            await ViewModel.Settings.SaveDebouncedAsync();
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Lỗi lưu âm lượng hiệu ứng: {ex.Message}";
        }
    }

    private void SoundEffectSeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        => _soundEffectSeeking = true;

    private void SoundEffectSeekSlider_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_soundEffectSeeking) return;
        _soundEffectSeeking = false;
        if (ViewModel is not null && _selectedSoundEffect is { } effect
            && _soundEffectHandles.TryGetValue(effect.Id, out var handle))
            ViewModel.AudioEngine.Seek(handle, SoundEffectSeekSlider.Value);
        UpdateSoundEffectTransport();
    }

    private void SoundEffectSelectTransport_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Models.KaraokeSoundEffect effect)
            return;
        _selectedSoundEffect = effect;
        UpdateSoundEffectTransport();
    }

    private void SeekSelectedSoundEffect(double deltaSeconds)
    {
        if (ViewModel is null || _selectedSoundEffect is not { } effect
            || !_soundEffectHandles.TryGetValue(effect.Id, out var handle)) return;
        var duration = Math.Max(0, ViewModel.AudioEngine.GetDuration(handle));
        var position = ViewModel.AudioEngine.GetPosition(handle);
        ViewModel.AudioEngine.Seek(handle, Math.Clamp(position + deltaSeconds, 0, duration));
        UpdateSoundEffectTransport();
    }

    private void BtnSoundEffectBack10_Click(object sender, RoutedEventArgs e)
        => SeekSelectedSoundEffect(-10);

    private void BtnSoundEffectForward10_Click(object sender, RoutedEventArgs e)
        => SeekSelectedSoundEffect(10);

    private async void BtnSoundEffectPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || _selectedSoundEffect is not { } effect) return;
        try
        {
            if (!_soundEffectHandles.TryGetValue(effect.Id, out var handle))
            {
                await StartSoundEffectAsync(effect);
                return;
            }
            if (ViewModel.AudioEngine.IsPlaying(handle))
            {
                ViewModel.AudioEngine.Pause(handle);
                effect.IsPlaying = false;
                effect.IsPaused = true;
            }
            else
            {
                ViewModel.AudioEngine.Resume(handle);
                effect.IsPlaying = true;
                effect.IsPaused = false;
            }
            RefreshSoundEffectsBoard();
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Lỗi hiệu ứng âm thanh: {ex.Message}";
        }
    }

    private void BtnSoundEffectStop_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSoundEffect is { } effect)
            StopSoundEffect(effect.Id);
    }

    private async void BtnSoundEffectLoop_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || _selectedSoundEffect is not { } effect) return;
        effect.Loop = !effect.Loop;
        if (_soundEffectHandles.TryGetValue(effect.Id, out var handle))
            ViewModel.AudioEngine.SetLoop(handle, effect.Loop);
        UpdateSoundEffectTransport();
        await SaveSoundEffectsAsync();
    }

    private async void SoundEffectRename_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || (sender as FrameworkElement)?.DataContext is not Models.KaraokeSoundEffect effect)
            return;
        var dialog = new Controls.Dialogs.InputDialog(
            "Đổi tên hiệu ứng", "Tên mới của nút hiệu ứng:", effect.Name) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.Result)) return;
        effect.Name = dialog.Result.Trim();
        await SaveSoundEffectsAsync();
    }

    private async void SoundEffectSetHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null
            || (sender as FrameworkElement)?.DataContext is not Models.KaraokeSoundEffect effect)
            return;

        var dialog = new Controls.Dialogs.HotkeyDialog(effect.HotkeyText, effect.Name) { Owner = this };
        bool? accepted;
        ViewModel.HotkeyService.IsSuspended = true;
        try
        {
            accepted = dialog.ShowDialog();
        }
        finally
        {
            ViewModel.HotkeyService.IsSuspended = false;
        }

        if (accepted != true) return;
        var requested = dialog.Result.Trim();
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var conflict = GetSoundEffectHotkeyConflict(effect, requested);
            if (conflict is not null)
            {
                MessageBox.Show(this, conflict, "Trùng hotkey",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        effect.HotkeyText = requested;
        await SaveSoundEffectsAsync();
        ViewModel.StatusMessage = string.IsNullOrWhiteSpace(requested)
            ? $"Đã xóa hotkey của hiệu ứng: {effect.Name}"
            : $"Hotkey {requested} → {effect.Name}";
    }

    private async void SoundEffectClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null
            || (sender as FrameworkElement)?.DataContext is not Models.KaraokeSoundEffect effect)
            return;
        effect.HotkeyText = string.Empty;
        await SaveSoundEffectsAsync();
        ViewModel.StatusMessage = $"Đã xóa hotkey của hiệu ứng: {effect.Name}";
    }

    private string? GetSoundEffectHotkeyConflict(Models.KaraokeSoundEffect effect, string requested)
        => ViewModel?.GetSoundEffectHotkeyConflict(effect, requested);

    private async void SoundEffectChangeFile_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || (sender as FrameworkElement)?.DataContext is not Models.KaraokeSoundEffect effect)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Đổi file cho hiệu ứng: {effect.Name}",
            Filter = "File âm thanh|*.mp3;*.wav;*.m4a;*.aac;*.wma;*.flac;*.ogg;*.opus|Tất cả file|*.*",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        StopSoundEffect(effect.Id, refresh: false);
        effect.FilePath = dialog.FileName;
        effect.DurationSeconds = 0;
        effect.PositionSeconds = 0;
        effect.PlaybackProgress = 0;
        await SaveSoundEffectsAsync();
    }

    private async void SoundEffectDelete_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || (sender as FrameworkElement)?.DataContext is not Models.KaraokeSoundEffect effect)
            return;
        var confirm = MessageBox.Show(this, $"Xóa hiệu ứng ‘{effect.Name}’?", "Xóa hiệu ứng",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        StopSoundEffect(effect.Id, refresh: false);
        ViewModel.Settings.Current.KaraokeSoundEffects.Remove(effect);
        await SaveSoundEffectsAsync();
    }

    private async Task SaveSoundEffectsAsync()
    {
        if (ViewModel is null) return;
        try
        {
            await ViewModel.Settings.SaveAsync();
            RefreshSoundEffectsBoard();
        }
        catch (Exception ex)
        {
            ViewModel.StatusMessage = $"Không lưu được Soundboard: {ex.Message}";
        }
    }

}
