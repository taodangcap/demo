using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Diagnostics;
using ShowCuePlayer.Helpers;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;

namespace ShowCuePlayer.Views;

/// <summary>
/// Fullscreen output window for the secondary (audience) monitor.
/// Idle = black + logo. Playing = video. Never flashes desktop.
/// </summary>
public partial class VideoWindow : Window
{
    private bool _isLooping;
    private readonly DispatcherTimer _imageTimer;
    private System.Windows.Controls.Image? _visibleImage;
    private readonly Stopwatch _imageStopwatch = new();
    private double _imageElapsedSeconds;
    private double _imageDurationSeconds;
    private bool _isImageActive;
    private double _karaokeVolume = 1.0;
    private bool _karaokeMuted;
    private bool _karaokeAutoNext;
    private bool _karaokeHooksInstalled;
    private bool _processFailureHooked;
    private bool _watchHooksInstalled;
    private bool _isWatchFallbackActive;
    private bool _watchHiddenForOverlay;
    private bool _karaokeHiddenForWatch;
    private bool _isWindowClosed;
    private long _watchOperationId;
    private string? _activeWatchVideoId;
    private string _activeWatchTitle = string.Empty;
    private string _watchBannerJson = string.Empty;
    private bool _watchReportedPlaying;
    private readonly SemaphoreSlim _watchInitGate = new(1, 1);
    private LedOutputProfile _ledProfile = LedOutputProfile.CreatePresets()[0].Clone();
    private bool _isFrozen;
    private bool _isLocalMediaPlaying;
    private bool _isKaraokePlaying;
    private bool _isKaraokeNavigating;
    private bool _resumeMediaAfterFreeze;
    private bool _resumeImageAfterFreeze;
    private bool _resumeKaraokeAfterFreeze;
    private readonly SemaphoreSlim _karaokeNavigationStartGate = new(1, 1);
    private readonly SemaphoreSlim _localMediaStartGate = new(1, 1);
    private ulong? _activeKaraokeNavigationId;
    private long _localMediaOperationId;
    private TaskCompletionSource<bool>? _pendingLocalMediaStart;
    private TaskCompletionSource<bool>? _transitionFadeTcs;
    private bool _isEventBackdropActive;
    private readonly DispatcherTimer _countdownTimer;
    private DateTimeOffset _countdownEndsAtUtc;
    private int _countdownTotalSeconds;
    private bool _isCountdownActive;
    private long _countdownGeneration;
    private string _marqueeText = string.Empty;
    private bool _marqueeAtTop;
    private string _marqueeSpeed = "normal";
    private string _marqueeSize = "medium";
    private string _backdropStretchMode = "Uniform";

    public bool IsEventBackdropActive => _isEventBackdropActive;
    public bool IsCountdownActive => _isCountdownActive;
    public bool IsMarqueeActive => !string.IsNullOrWhiteSpace(_marqueeText);
    public string MarqueeText => _marqueeText;
    public bool MarqueeAtTop => _marqueeAtTop;

    public event EventHandler? EscapeRequested;
    public event EventHandler? ImageEnded;
    public event EventHandler<string>? KaraokeProcessFailed;
    public event Action<string?, string?>? KaraokeStateChanged;
    public event Action<double, double>? KaraokeProgressChanged;
    public event EventHandler? CountdownStateChanged;

    public VideoWindow()
    {
        InitializeComponent();
        _imageTimer = new DispatcherTimer();
        _imageTimer.Tick += OnImageTimerTick;
        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _countdownTimer.Tick += OnCountdownTimerTick;
        KaraokeWebView.NavigationStarting += (_, e) =>
        {
            _activeKaraokeNavigationId = e.NavigationId;
            _isKaraokeNavigating = true;
            _isKaraokePlaying = false;
            try
            {
                if (KaraokeWebView.CoreWebView2 is { } core)
                    core.IsMuted = true;
            }
            catch { /* WebView may still be attaching its Core instance. */ }
        };
        KaraokeWebView.NavigationCompleted += async (_, e) =>
        {
            if (_activeKaraokeNavigationId != e.NavigationId) return;
            _isKaraokeNavigating = false;
            // A successfully loaded player is only READY, not PLAYING. Keep the
            // whole browser muted until the page explicitly reports a playing state.
            _isKaraokePlaying = false;
            try
            {
                if (_isWatchFallbackActive)
                    await ApplyKaraokeVolumeAsync();
                if (e.IsSuccess)
                    await ApplyMarqueeToWebViewAsync();
                if (_isFrozen && e.IsSuccess)
                {
                    _resumeKaraokeAfterFreeze = true;
                    PauseKaraokeMedia();
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        };
        Player.MediaEnded += Player_MediaEnded;
        SizeChanged += (_, _) =>
        {
            ScheduleProgramLayout();
            RestartWpfMarqueeAnimationIfVisible();
        };
        Loaded += (_, _) => ScheduleProgramLayout();
        ContentRendered += (_, _) => ScheduleProgramLayout();
        StateChanged += (_, _) => ScheduleProgramLayout();
        MouseRightButtonUp += OnRightClick;
        Activated += (_, _) => Keyboard.Focus(this);
        PreviewMouseDown += (_, _) =>
        {
            Activate();
            Keyboard.Focus(this);
        };
        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape)
            {
                EscapeRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.System || e.Key == Key.F4)
                e.Handled = true;
        };
        ShowIdle();
    }

    public double Volume
    {
        get => Player.Volume;
        set => Player.Volume = value;
    }

    public Microsoft.Web.WebView2.Wpf.WebView2 PlayerWebView => KaraokeWebView;

    public void SetLoop(bool enabled) => _isLooping = enabled;

    public bool RestartProgram()
    {
        if (_isFrozen) return false;

        if (_isImageActive && _visibleImage is not null)
        {
            _imageElapsedSeconds = 0;
            StartImageClock();
            return true;
        }

        if (Player.Visibility == Visibility.Visible && Player.Source is not null)
        {
            Player.Position = TimeSpan.Zero;
            Player.Play();
            _isLocalMediaPlaying = true;
            return true;
        }

        return false;
    }

    public void ApplyLedProfile(LedOutputProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _ledProfile = profile.Clone();
        _ledProfile.CanvasWidth = Math.Clamp(_ledProfile.CanvasWidth, 64, 16384);
        _ledProfile.CanvasHeight = Math.Clamp(_ledProfile.CanvasHeight, 64, 16384);
        ScheduleProgramLayout();
    }

    /// <summary>
    /// Recalculate after WPF has committed the output window bounds. Calling this before
    /// the first render used to leave ProgramCanvas at 1x1 in the middle of the screen.
    /// </summary>
    public void RefreshProgramLayout() => ScheduleProgramLayout();

    private void ScheduleProgramLayout()
    {
        ApplyProgramLayout();
        if (!IsLoaded) return;
        Dispatcher.BeginInvoke(ApplyProgramLayout,
            System.Windows.Threading.DispatcherPriority.Loaded);
        Dispatcher.BeginInvoke(ApplyProgramLayout,
            System.Windows.Threading.DispatcherPriority.Render);
    }

    private bool _karaokeHiddenForOverlay;

    public void ShowTestPattern(LedTestPattern pattern)
    {
        ClearSafeScene();
        CancelPendingLocalMediaStart();
        CancelFreezeWithoutResume();
        PauseProgramForOverlay();
        HideKaraokeForAirspaceOverlay();
        TestPatternOverlay.Children.Clear();
        TestPatternOverlay.Background = pattern switch
        {
            LedTestPattern.Black => Brushes.Black,
            LedTestPattern.White => Brushes.White,
            LedTestPattern.Red => Brushes.Red,
            LedTestPattern.Green => Brushes.Lime,
            LedTestPattern.Blue => Brushes.Blue,
            LedTestPattern.Grid => CreateGridPatternBrush(),
            LedTestPattern.ColorBars => Brushes.Black,
            _ => Brushes.Black
        };

        if (pattern == LedTestPattern.ColorBars)
            AddColorBars();

        TestPatternOverlay.Visibility = Visibility.Visible;
    }

    public void ClearTestPattern()
    {
        TestPatternOverlay.Visibility = Visibility.Collapsed;
        TestPatternOverlay.Children.Clear();
        TestPatternOverlay.Background = null;
        RestoreKaraokeAfterAirspaceOverlay();
    }

    public void SetBlackout(bool enabled)
    {
        BlackoutOverlay.BeginAnimation(OpacityProperty, null);
        if (enabled)
        {
            HideKaraokeForAirspaceOverlay();
            BlackoutOverlay.Opacity = 0;
            BlackoutOverlay.Visibility = Visibility.Visible;
            BlackoutOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            SyncMarqueeOverlayVisibility();
        }
        else
        {
            BlackoutOverlay.Opacity = 0;
            BlackoutOverlay.Visibility = Visibility.Collapsed;
            RestoreKaraokeAfterAirspaceOverlay();
        }
    }

    /// <summary>
    /// Non-destructive Event Backdrop overlay (company logo / wedding photo / stage graphic).
    /// Keeps Karaoke WebView session alive underneath while safely hiding HwndHost airspace.
    /// </summary>
    public bool SetEventBackdrop(bool enabled, string? imagePath)
    {
        SafeSceneOverlay.BeginAnimation(OpacityProperty, null);
        if (!enabled)
        {
            _isEventBackdropActive = false;
            SafeSceneOverlay.Opacity = 1;
            SafeSceneOverlay.Visibility = Visibility.Collapsed;
            SafeSceneImage.Source = null;
            RestoreKaraokeAfterAirspaceOverlay();
            return true;
        }

        try
        {
            SafeSceneImage.Source = !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath)
                ? LoadDisplayBitmap(imagePath)
                : LoadBuiltInLogoBitmap();
        }
        catch
        {
            try
            {
                SafeSceneImage.Source = LoadBuiltInLogoBitmap();
            }
            catch
            {
                SafeSceneImage.Source = null;
                _isEventBackdropActive = false;
                SafeSceneOverlay.Visibility = Visibility.Collapsed;
                RestoreKaraokeAfterAirspaceOverlay();
                return false;
            }
        }

        _isEventBackdropActive = true;
        HideKaraokeForAirspaceOverlay();
        SafeSceneOverlay.Opacity = 0;
        SafeSceneOverlay.Visibility = Visibility.Visible;
        SafeSceneOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        SyncMarqueeOverlayVisibility();
        return SafeSceneImage.Source is not null;
    }

    public void StartCountdown(int totalSeconds, string? title = null)
    {
        totalSeconds = Math.Clamp(totalSeconds, 1, 36000);
        _countdownGeneration++;
        _countdownTotalSeconds = totalSeconds;
        _countdownEndsAtUtc = DateTimeOffset.UtcNow.AddSeconds(totalSeconds);
        _isCountdownActive = true;

        CountdownTitleText.Text = string.IsNullOrWhiteSpace(title)
            ? "SẮP BẮT ĐẦU CHƯƠNG TRÌNH"
            : title.Trim().ToUpperInvariant();
        CountdownProgressFill.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x00));

        HideKaraokeForAirspaceOverlay();
        CountdownOverlay.Visibility = Visibility.Visible;
        UpdateCountdownVisuals();
        _countdownTimer.Start();
        SyncMarqueeOverlayVisibility();
        CountdownStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void StopCountdown()
    {
        var wasActive = _isCountdownActive || CountdownOverlay.Visibility == Visibility.Visible;
        _countdownGeneration++;
        _countdownTimer.Stop();
        _isCountdownActive = false;
        CountdownOverlay.Visibility = Visibility.Collapsed;
        RestoreKaraokeAfterAirspaceOverlay();
        if (wasActive)
            CountdownStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCountdownTimerTick(object? sender, EventArgs e)
    {
        if (!_isCountdownActive)
        {
            _countdownTimer.Stop();
            return;
        }
        UpdateCountdownVisuals();
    }

    private void UpdateCountdownVisuals()
    {
        var remaining = _countdownEndsAtUtc - DateTimeOffset.UtcNow;
        var remainingSeconds = Math.Max(0, remaining.TotalSeconds);
        var displaySeconds = (int)Math.Ceiling(remainingSeconds);

        if (displaySeconds <= 0)
        {
            _countdownTimer.Stop();
            CountdownClockText.Text = "🎉 BẮT ĐẦU!";
            CountdownProgressFill.Width = 600;
            CountdownProgressFill.Background = new SolidColorBrush(Color.FromRgb(0x00, 0xE6, 0x76));
            var gen = _countdownGeneration;
            _ = AutoDismissFinishedCountdownAsync(gen);
            return;
        }

        var span = TimeSpan.FromSeconds(displaySeconds);
        CountdownClockText.Text = span.TotalHours >= 1
            ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";

        var ratio = _countdownTotalSeconds > 0
            ? Math.Clamp(remainingSeconds / _countdownTotalSeconds, 0, 1)
            : 0;
        CountdownProgressFill.Width = Math.Round(600.0 * ratio);
    }

    private async Task AutoDismissFinishedCountdownAsync(long generation)
    {
        try
        {
            await Task.Delay(2500);
            if (_countdownGeneration != generation || !_isCountdownActive)
                return;
            Dispatcher.Invoke(StopCountdown);
        }
        catch { /* window closed */ }
    }

    public void ApplyStagePreferences(string? backdropStretchMode, string? marqueeSpeed, string? marqueeSize)
    {
        _backdropStretchMode = string.Equals(backdropStretchMode, "UniformToFill", StringComparison.OrdinalIgnoreCase)
            ? "UniformToFill"
            : "Uniform";
        SafeSceneImage.Stretch = _backdropStretchMode == "UniformToFill"
            ? Stretch.UniformToFill
            : Stretch.Uniform;

        _marqueeSpeed = marqueeSpeed?.Trim().ToLowerInvariant() switch
        {
            "slow" => "slow",
            "fast" => "fast",
            _ => "normal"
        };
        _marqueeSize = marqueeSize?.Trim().ToLowerInvariant() switch
        {
            "small" => "small",
            "large" => "large",
            _ => "medium"
        };

        var (wpfFont, barHeight, topOffset) = _marqueeSize switch
        {
            "small" => (22.0, 46.0, 8.0),
            "large" => (36.0, 68.0, 10.0),
            _ => (28.0, 56.0, 9.0)
        };
        MarqueeTextBlock.FontSize = wpfFont;
        MarqueeOverlay.Height = barHeight;
        Canvas.SetTop(MarqueeTextBlock, topOffset);

        if (IsMarqueeActive)
        {
            RestartWpfMarqueeAnimationIfVisible();
            _ = ApplyMarqueeToWebViewAsync();
        }
    }

    public void SetMarquee(string? text, bool atTop = false)
    {
        _marqueeText = text?.Trim() ?? string.Empty;
        _marqueeAtTop = atTop;
        SyncMarqueeOverlayVisibility();
        _ = ApplyMarqueeToWebViewAsync();
    }

    private void SyncMarqueeOverlayVisibility()
    {
        var shouldShowWpfBar = !string.IsNullOrWhiteSpace(_marqueeText)
                               && BlackoutOverlay.Visibility != Visibility.Visible
                               && KaraokeWebView.Visibility != Visibility.Visible
                               && YouTubeWatchWebView.Visibility != Visibility.Visible;
        if (!shouldShowWpfBar)
        {
            MarqueeTextBlock.BeginAnimation(Canvas.LeftProperty, null);
            MarqueeOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        MarqueeOverlay.VerticalAlignment = _marqueeAtTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        MarqueeTextBlock.Text = _marqueeText;
        MarqueeOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(RestartWpfMarqueeAnimationIfVisible, DispatcherPriority.Loaded);
    }

    private void RestartWpfMarqueeAnimationIfVisible()
    {
        if (MarqueeOverlay.Visibility != Visibility.Visible || string.IsNullOrWhiteSpace(_marqueeText))
            return;

        MarqueeTextBlock.BeginAnimation(Canvas.LeftProperty, null);
        MarqueeTextBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var trackWidth = ProgramCanvas.ActualWidth > 40 ? ProgramCanvas.ActualWidth : (ActualWidth > 40 ? ActualWidth : 1280);
        var textWidth = Math.Max(120, MarqueeTextBlock.DesiredSize.Width);
        var totalDistance = trackWidth + textWidth + 60;
        var pxPerSec = _marqueeSpeed switch
        {
            "slow" => 92.0,
            "fast" => 195.0,
            _ => 135.0
        };
        var durationSeconds = Math.Clamp(totalDistance / pxPerSec, 5.5, 58.0);

        var animation = new DoubleAnimation(trackWidth + 24, -textWidth - 36, TimeSpan.FromSeconds(durationSeconds))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        MarqueeTextBlock.BeginAnimation(Canvas.LeftProperty, animation);
    }

    private async Task ApplyMarqueeToWebViewAsync()
    {
        await ApplyMarqueeToCoreAsync(KaraokeWebView.CoreWebView2);
        if (_isWatchFallbackActive)
            await ApplyMarqueeToCoreAsync(YouTubeWatchWebView.CoreWebView2);
    }

    private async Task ApplyMarqueeToCoreAsync(Microsoft.Web.WebView2.Core.CoreWebView2? core)
    {
        try
        {
            if (core is null) return;

            if (string.IsNullOrWhiteSpace(_marqueeText))
            {
                await core.ExecuteScriptAsync(
                    "(function(){var b=document.getElementById('__scpMarqueeBar');if(b)b.remove();})();");
                return;
            }

            var escapedText = System.Text.Json.JsonSerializer.Serialize(_marqueeText);
            var posCss = _marqueeAtTop ? "top:0;bottom:auto;" : "bottom:0;top:auto;";
            var baseDuration = 10.0 + _marqueeText.Length * 0.16;
            var speedFactor = _marqueeSpeed switch
            {
                "slow" => 1.45,
                "fast" => 0.68,
                _ => 1.0
            };
            var durationSec = Math.Clamp(baseDuration * speedFactor, 6.0, 56.0)
                .ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            var fontPx = _marqueeSize switch
            {
                "small" => "22px",
                "large" => "36px",
                _ => "28px"
            };
            var padCss = _marqueeSize switch
            {
                "small" => "7px 0",
                "large" => "13px 0",
                _ => "10px 0"
            };

            var script =
                "(function(){" +
                "var style=document.getElementById('__scpMarqueeStyle');" +
                "if(!style){style=document.createElement('style');style.id='__scpMarqueeStyle';" +
                "style.textContent='@keyframes __scpMarqueeMove{0%{transform:translate3d(100vw,0,0);}100%{transform:translate3d(-100%,0,0);}}';" +
                "document.head.appendChild(style);}" +
                "var bar=document.getElementById('__scpMarqueeBar');" +
                "if(!bar){bar=document.createElement('div');bar.id='__scpMarqueeBar';document.body.appendChild(bar);}" +
                "bar.style.cssText='position:fixed;left:0;right:0;" + posCss +
                "z-index:2147483646;pointer-events:none;overflow:hidden;white-space:nowrap;" +
                "background:rgba(10,14,22,0.88);border-top:2px solid #FFB300;border-bottom:2px solid #FFB300;" +
                "padding:" + padCss + ";box-shadow:0 4px 18px rgba(0,0,0,0.65);';" +
                "bar.textContent='';" +
                "var span=document.createElement('span');" +
                "span.textContent=" + escapedText + ";" +
                "span.style.cssText='display:inline-block;color:#FFF6D6;font:700 " + fontPx + "/1.2 \"Segoe UI\",Arial,sans-serif;" +
                "letter-spacing:0.4px;will-change:transform;animation:__scpMarqueeMove " + durationSec + "s linear infinite;';" +
                "bar.appendChild(span);" +
                "})();";
            await core.ExecuteScriptAsync(script);
        }
        catch { /* navigation in progress */ }
    }

    public bool IsKaraokeSessionActive
        => KaraokeWebView.Visibility == Visibility.Visible
           || _karaokeHiddenForOverlay
           || _karaokeHiddenForWatch
           || _isKaraokeNavigating
           || _isWatchFallbackActive
           || _watchHiddenForOverlay;

    /// <summary>
    /// Set to true before intentionally closing/disarming the output window (e.g. app exit or DisarmOutput).
    /// When false and a Karaoke session is active, clicking the window's X button hides the external window
    /// back to offscreen PROGRAM preview instead of destroying the live Karaoke player.
    /// </summary>
    public bool AllowClose { get; set; }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!AllowClose
            && IsKaraokeSessionActive
            && Application.Current is not null
            && !Application.Current.Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => EscapeRequested?.Invoke(this, EventArgs.Empty));
            return;
        }
        base.OnClosing(e);
    }

    private bool HasBlockingAirspaceOverlay()
        => BlackoutOverlay.Visibility == Visibility.Visible
           || TestPatternOverlay.Visibility == Visibility.Visible
           || SafeSceneOverlay.Visibility == Visibility.Visible
           || CountdownOverlay.Visibility == Visibility.Visible;

    private void HideKaraokeForAirspaceOverlay()
    {
        if (KaraokeWebView.Visibility == Visibility.Visible)
        {
            _karaokeHiddenForOverlay = true;
            KaraokeWebView.Visibility = Visibility.Collapsed;
        }
        if (YouTubeWatchWebView.Visibility == Visibility.Visible)
        {
            _watchHiddenForOverlay = true;
            YouTubeWatchWebView.Visibility = Visibility.Collapsed;
        }
        SyncMarqueeOverlayVisibility();
    }

    private void RestoreKaraokeAfterAirspaceOverlay()
    {
        if (!_karaokeHiddenForOverlay && !_watchHiddenForOverlay)
        {
            SyncMarqueeOverlayVisibility();
            return;
        }
        if (HasBlockingAirspaceOverlay())
        {
            SyncMarqueeOverlayVisibility();
            return;
        }
        if (_karaokeHiddenForOverlay)
        {
            _karaokeHiddenForOverlay = false;
            if (!_karaokeHiddenForWatch && !_isWatchFallbackActive)
                KaraokeWebView.Visibility = Visibility.Visible;
        }
        if (_watchHiddenForOverlay)
        {
            _watchHiddenForOverlay = false;
            if (_isWatchFallbackActive)
            {
                KaraokeWebView.Visibility = Visibility.Collapsed;
                _karaokeHiddenForWatch = true;
                YouTubeWatchWebView.Visibility = Visibility.Visible;
            }
        }
        SyncMarqueeOverlayVisibility();
        _ = ApplyMarqueeToWebViewAsync();
    }

    private static BitmapImage LoadBuiltInLogoBitmap()
        => new(new Uri("pack://application:,,,/ShowCuePlayer;component/Assets/logo.png", UriKind.Absolute));

    public bool ShowSafeScene(string? imagePath)
    {
        bool keepBlackout = BlackoutOverlay.Visibility == Visibility.Visible;
        ShowStandby();
        if (keepBlackout) SetBlackout(true);
        IdlePanel.Visibility = Visibility.Collapsed;
        try
        {
            SafeSceneImage.Source = !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath)
                ? LoadDisplayBitmap(imagePath)
                : LoadBuiltInLogoBitmap();
            SafeSceneOverlay.Visibility = Visibility.Visible;
            return SafeSceneImage.Source is not null;
        }
        catch
        {
            try
            {
                SafeSceneImage.Source = LoadBuiltInLogoBitmap();
                SafeSceneOverlay.Visibility = Visibility.Visible;
                return true;
            }
            catch
            {
                SafeSceneImage.Source = null;
                SafeSceneOverlay.Visibility = Visibility.Collapsed;
                ShowIdle();
                return false;
            }
        }
    }

    public void ClearSafeScene()
    {
        _isEventBackdropActive = false;
        SafeSceneOverlay.BeginAnimation(OpacityProperty, null);
        SafeSceneOverlay.Opacity = 1;
        SafeSceneOverlay.Visibility = Visibility.Collapsed;
        SafeSceneImage.Source = null;
        RestoreKaraokeAfterAirspaceOverlay();
    }

    public Task FadeTransitionMaskAsync(double targetOpacity, double durationSeconds)
    {
        targetOpacity = Math.Clamp(targetOpacity, 0, 1);
        durationSeconds = Math.Clamp(durationSeconds, 0, 5);
        _transitionFadeTcs?.TrySetResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _transitionFadeTcs = completion;
        TransitionMaskOverlay.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation(
            TransitionMaskOverlay.Opacity,
            targetOpacity,
            TimeSpan.FromSeconds(durationSeconds));
        animation.Completed += (_, _) =>
        {
            if (ReferenceEquals(_transitionFadeTcs, completion))
                _transitionFadeTcs = null;
            TransitionMaskOverlay.BeginAnimation(OpacityProperty, null);
            TransitionMaskOverlay.Opacity = targetOpacity;
            if (targetOpacity <= 0)
                TransitionMaskOverlay.Visibility = Visibility.Collapsed;
            completion.TrySetResult(true);
        };
        TransitionMaskOverlay.BeginAnimation(OpacityProperty, animation);
        return completion.Task;
    }

    public void ClearTransitionMask()
    {
        _transitionFadeTcs?.TrySetResult(false);
        _transitionFadeTcs = null;
        TransitionMaskOverlay.BeginAnimation(OpacityProperty, null);
        TransitionMaskOverlay.Opacity = 0;
        TransitionMaskOverlay.Visibility = Visibility.Collapsed;
    }

    private void PauseProgramForOverlay()
    {
        if (_isImageActive && _imageTimer.IsEnabled)
            PauseImageClock();
        if (_isLocalMediaPlaying && Player.Visibility == Visibility.Visible)
        {
            Player.Pause();
            _isLocalMediaPlaying = false;
        }
        if (KaraokeWebView.Visibility == Visibility.Visible || YouTubeWatchWebView.Visibility == Visibility.Visible)
            PauseKaraokeMedia();
    }

    private void CancelFreezeWithoutResume()
    {
        _isFrozen = false;
        _resumeMediaAfterFreeze = false;
        _resumeImageAfterFreeze = false;
        _resumeKaraokeAfterFreeze = false;
    }

    public void SetFreeze(bool enabled)
    {
        if (_isFrozen == enabled) return;
        _isFrozen = enabled;

        if (enabled)
        {
            CancelPendingLocalMediaStart();
            _resumeMediaAfterFreeze = _isLocalMediaPlaying && Player.Visibility == Visibility.Visible;
            _resumeImageAfterFreeze = _isImageActive && _imageTimer.IsEnabled;
            _resumeKaraokeAfterFreeze = (_isKaraokePlaying || _isKaraokeNavigating) &&
                                         (KaraokeWebView.Visibility == Visibility.Visible || YouTubeWatchWebView.Visibility == Visibility.Visible);

            if (_resumeMediaAfterFreeze)
            {
                Player.Pause();
                _isLocalMediaPlaying = false;
            }
            if (_resumeImageAfterFreeze)
                PauseImageClock();
            if (_resumeKaraokeAfterFreeze)
            {
                if (_isKaraokeNavigating)
                {
                    try { KaraokeWebView.CoreWebView2?.Stop(); } catch { /* navigation teardown */ }
                    _isKaraokeNavigating = false;
                }
                PauseKaraokeMedia();
            }
            return;
        }

        if (_resumeMediaAfterFreeze && Player.Visibility == Visibility.Visible)
        {
            Player.Play();
            _isLocalMediaPlaying = true;
        }
        if (_resumeImageAfterFreeze && _isImageActive)
            StartImageClock();
        if (_resumeKaraokeAfterFreeze && (KaraokeWebView.Visibility == Visibility.Visible || YouTubeWatchWebView.Visibility == Visibility.Visible))
            ResumeKaraokeMedia();

        _resumeMediaAfterFreeze = false;
        _resumeImageAfterFreeze = false;
        _resumeKaraokeAfterFreeze = false;
    }

    private void ApplyProgramLayout()
    {
        double availableWidth = OutputRoot.ActualWidth;
        double availableHeight = OutputRoot.ActualHeight;
        if (!double.IsFinite(availableWidth) || !double.IsFinite(availableHeight)
            || availableWidth < 2 || availableHeight < 2)
            return;
        double canvasWidth = Math.Max(1, _ledProfile.CanvasWidth);
        double canvasHeight = Math.Max(1, _ledProfile.CanvasHeight);

        switch (_ledProfile.ScalingMode)
        {
            case LedScalingMode.Stretch:
                ProgramCanvas.Width = availableWidth;
                ProgramCanvas.Height = availableHeight;
                break;
            case LedScalingMode.PixelPerfect:
                var dpi = VisualTreeHelper.GetDpi(this);
                ProgramCanvas.Width = canvasWidth / dpi.DpiScaleX;
                ProgramCanvas.Height = canvasHeight / dpi.DpiScaleY;
                break;
            default:
                double scaleX = availableWidth / canvasWidth;
                double scaleY = availableHeight / canvasHeight;
                double scale = _ledProfile.ScalingMode == LedScalingMode.Fill
                    ? Math.Max(scaleX, scaleY)
                    : Math.Min(scaleX, scaleY);
                ProgramCanvas.Width = canvasWidth * scale;
                ProgramCanvas.Height = canvasHeight * scale;
                break;
        }
    }

    private static DrawingBrush CreateGridPatternBrush()
    {
        var drawing = new GeometryDrawing(
            Brushes.Black,
            new System.Windows.Media.Pen(new SolidColorBrush(Color.FromRgb(96, 96, 96)), 1),
            new RectangleGeometry(new Rect(0, 0, 64, 64)));
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 64, 64),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 64, 64),
            ViewboxUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    private void AddColorBars()
    {
        var colors = new[]
        {
            Colors.White, Colors.Yellow, Colors.Cyan, Colors.Lime,
            Colors.Magenta, Colors.Red, Colors.Blue
        };
        var grid = new Grid();
        foreach (var color in colors)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var bar = new Border { Background = new SolidColorBrush(color) };
            Grid.SetColumn(bar, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(bar);
        }
        TestPatternOverlay.Children.Add(grid);
    }

    public async Task<bool> NavigateAsync(string url)
    {
        if (_isFrozen) return false;
        try
        {
            // Giải phóng pipeline MediaElement (USB/local) trước khi bật WebView
            CancelPendingLocalMediaStart();
            try
            {
                Player.Stop();
                Player.Close();
                Player.Source = null;
            }
            catch { /* ignore */ }
            Player.Visibility = Visibility.Collapsed;
            _isLocalMediaPlaying = false;
            StopImageTimer();
            _isImageActive = false;
            HideImages();
            IdlePanel.Visibility = Visibility.Collapsed;
            StopYouTubeWatch(restoreKaraokeView: false);

            // Env GPU + chống throttle khi màn OUTPUT không focus (mượt hơn, gần USB)
            await WebView2Performance.EnsureOptimizedAsync(KaraokeWebView);
            if (_isFrozen) return false;
            HookKaraokeProcessFailure();
            await EnsureKaraokeHooksAsync();
            if (_isFrozen) return false;

            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return false;
            core.IsMuted = true;

            var started = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ulong? navigationId = null;
            EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationStartingEventArgs>? startingHandler = null;
            EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs>? completedHandler = null;
            startingHandler = (_, args) =>
            {
                if (navigationId is not null) return;
                navigationId = args.NavigationId;
                started.TrySetResult(args.NavigationId);
            };
            completedHandler = (_, args) =>
            {
                if (navigationId == args.NavigationId)
                    completed.TrySetResult(args.IsSuccess);
            };
            if (HasBlockingAirspaceOverlay())
            {
                _karaokeHiddenForOverlay = true;
                KaraokeWebView.Visibility = Visibility.Collapsed;
            }
            else
            {
                KaraokeWebView.Visibility = Visibility.Visible;
            }
            SyncMarqueeOverlayVisibility();
            Helpers.WebView2Performance.TrimMemoryWorkingSet(core, lowMemory: false);
            try
            {
                await _karaokeNavigationStartGate.WaitAsync();
                try
                {
                    if (_isFrozen) return false;
                    KaraokeWebView.NavigationStarting += startingHandler;
                    KaraokeWebView.NavigationCompleted += completedHandler;
                    core.Navigate(url);
                    var startResult = await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                    if (!ReferenceEquals(startResult, started.Task))
                    {
                        try { core.Stop(); } catch { /* navigation start timeout */ }
                        return false;
                    }
                }
                finally
                {
                    _karaokeNavigationStartGate.Release();
                }

                var result = await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(30)));
                if (!ReferenceEquals(result, completed.Task))
                {
                    if (_activeKaraokeNavigationId == navigationId)
                    {
                        try { core.Stop(); } catch { /* navigation timeout */ }
                        _isKaraokeNavigating = false;
                        _isKaraokePlaying = false;
                    }
                    return false;
                }

                return await completed.Task && !_isFrozen;
            }
            finally
            {
                KaraokeWebView.NavigationStarting -= startingHandler;
                KaraokeWebView.NavigationCompleted -= completedHandler;
            }
        }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Exception ex)
        {
            KaraokeProcessFailed?.Invoke(this, ex.Message);
            return false;
        }
    }

    private void HookKaraokeProcessFailure()
    {
        if (_processFailureHooked) return;
        var core = KaraokeWebView.CoreWebView2;
        if (core is null) return;
        core.ProcessFailed += OnKaraokeProcessFailed;
        _processFailureHooked = true;
    }

    private void OnKaraokeProcessFailed(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedEventArgs e)
    {
        KaraokeProcessFailed?.Invoke(this, e.ProcessFailedKind.ToString());
    }

    public void SetKaraokeAutoNext(bool enabled)
    {
        _karaokeAutoNext = enabled;
        _ = ApplyKaraokeAutoNextAsync();
    }

    private async Task EnsureKaraokeHooksAsync()
    {
        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null || _karaokeHooksInstalled) return;
            core.WebMessageReceived -= OnKaraokeWebMessageReceived;
            core.WebMessageReceived += OnKaraokeWebMessageReceived;
            core.NewWindowRequested -= OnWebViewNewWindowRequested;
            core.NewWindowRequested += OnWebViewNewWindowRequested;
            core.ContainsFullScreenElementChanged -= OnWebViewFullScreenElementChanged;
            core.ContainsFullScreenElementChanged += OnWebViewFullScreenElementChanged;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "(function(){" +
                "if(window.self !== window.top) return;" +
                "if(!window.__scpEscHook){window.__scpEscHook=true;window.addEventListener('keydown',function(e){" +
                "if(e.key!=='Escape')return;e.preventDefault();e.stopPropagation();" +
                "try{if(window.chrome&&window.chrome.webview)window.chrome.webview.postMessage('ESC');}catch(_){}},true);}" +
                "try{window.__scpAutoNext=new URL(location.href).searchParams.get('autonext')==='1';}" +
                "catch(_){window.__scpAutoNext=false;}" +
                "document.addEventListener('ended',function(e){" +
                "if(window.__scpAutoNext===false){" +
                "e.stopImmediatePropagation();e.preventDefault();" +
                "try{e.target.pause();}catch(_){}}},true);" +
                "window.__scpMedia=function(){return Array.from(document.querySelectorAll('video'))" +
                ".find(function(m){return Number.isFinite(m.duration)&&m.duration>0;});};" +
                "if(!window.__scpProgressInterval){window.__scpProgressInterval=window.setInterval(function(){try{" +
                "if(window.__scpNativeBridgeActive)return;" +
                "var m=window.__scpMedia();" +
                "if(m&&window.chrome&&window.chrome.webview){window.chrome.webview.postMessage(JSON.stringify({" +
                "type:'karaoke',action:'progress',position:m.currentTime||0,duration:m.duration||0}));}}catch(_){}},500);}" +
                "})();");
            _karaokeHooksInstalled = true;
            await ApplyKaraokeAutoNextAsync();
            // Pre-warm YouTubeWatchWebView in background so the very first Watch Mode song has 0ms WebView2 cold-start delay.
            _ = PrewarmYouTubeWatchAsync();
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private async Task PrewarmYouTubeWatchAsync()
    {
        if (_isWindowClosed || _watchHooksInstalled) return;
        bool gateAcquired = false;
        try
        {
            await _watchInitGate.WaitAsync();
            gateAcquired = true;
            if (_isWindowClosed || _watchHooksInstalled) return;
            await WebView2Performance.EnsureOptimizedAsync(YouTubeWatchWebView);
            if (_isWindowClosed) return;
            await EnsureWatchHooksAsync();
        }
        catch { /* best-effort pre-warm */ }
        finally
        {
            if (gateAcquired)
            {
                try { _watchInitGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void OnKaraokeWebMessageReceived(
        object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        string message;
        try { message = e.TryGetWebMessageAsString(); }
        catch { message = e.WebMessageAsJson ?? string.Empty; }
        if (string.IsNullOrWhiteSpace(message)) return;

        if (message.Trim().Equals("ESC", StringComparison.OrdinalIgnoreCase))
        {
            EscapeRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (message.Trim().Equals("TOGGLE_FULLSCREEN", StringComparison.OrdinalIgnoreCase))
        {
            KaraokeStateChanged?.Invoke("toggleWindowFullscreen", null);
            return;
        }

        var msgType = ExtractKaraokeMessageField(message, "type");
        if (string.Equals(msgType, "watchFallback", StringComparison.OrdinalIgnoreCase))
        {
            HandleWatchFallbackCommand(message);
            return;
        }

        var action = ExtractKaraokeMessageField(message, "action");
        if (!string.IsNullOrWhiteSpace(action) &&
            (action.Equals("esc", StringComparison.OrdinalIgnoreCase) ||
             action.Equals("escape", StringComparison.OrdinalIgnoreCase)))
        {
            EscapeRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (!string.IsNullOrWhiteSpace(action) &&
            !action.Equals("progress", StringComparison.OrdinalIgnoreCase))
        {
            ApplyKaraokePlaybackAction(action);
        }

        var position = ExtractKaraokeMessageNumber(message, "position")
                       ?? ExtractKaraokeMessageNumber(message, "currentTime")
                       ?? ExtractKaraokeMessageNumber(message, "time");
        var duration = ExtractKaraokeMessageNumber(message, "duration");
        if (position is >= 0 && duration is > 0)
            KaraokeProgressChanged?.Invoke(position.Value, duration.Value);

        if (string.IsNullOrWhiteSpace(action) ||
            action.Equals("progress", StringComparison.OrdinalIgnoreCase)) return;
        var title = ExtractKaraokeMessageField(message, "title");
        KaraokeStateChanged?.Invoke(action, title);
    }

    private void ApplyKaraokePlaybackAction(string action)
    {
        if (action.Equals("playing", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("play", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("resumed", StringComparison.OrdinalIgnoreCase))
        {
            if (_isFrozen)
            {
                _resumeKaraokeAfterFreeze = true;
                PauseKaraokeMedia();
                return;
            }

            _isKaraokePlaying = true;
            _resumeKaraokeAfterFreeze = false;
            _ = ApplyKaraokeVolumeAsync();
            return;
        }

        if (action.Equals("paused", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("pause", StringComparison.OrdinalIgnoreCase))
        {
            if (_isWatchFallbackActive) return;
            _resumeKaraokeAfterFreeze = false;
            PauseKaraokeMedia();
            return;
        }

        if (action.Equals("idle", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("ended", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("ready", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("stopped", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("stop", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("empty", StringComparison.OrdinalIgnoreCase))
        {
            if (_isWatchFallbackActive) return;
            _resumeKaraokeAfterFreeze = false;
            PauseKaraokeMedia(resetPosition: true);
        }
    }

    private static double? ExtractKaraokeMessageNumber(string json, string field)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var inner = root.GetString();
                if (!string.IsNullOrWhiteSpace(inner) && inner.TrimStart().StartsWith('{'))
                {
                    using var innerDoc = System.Text.Json.JsonDocument.Parse(inner);
                    if (innerDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                        return ExtractNumberFromElement(innerDoc.RootElement, field);
                }
                return null;
            }
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
                return ExtractNumberFromElement(root, field);
        }
        catch (System.Text.Json.JsonException) { }
        return null;
    }

    private static double? ExtractNumberFromElement(System.Text.Json.JsonElement element, string field)
    {
        if (!element.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetDouble(out var number))
            return number;
        if (value.ValueKind == System.Text.Json.JsonValueKind.String &&
            double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out number))
            return number;
        return null;
    }

    private static string? ExtractKaraokeMessageField(string json, string field)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var inner = root.GetString();
                if (!string.IsNullOrWhiteSpace(inner) && inner.TrimStart().StartsWith('{'))
                {
                    using var innerDoc = System.Text.Json.JsonDocument.Parse(inner);
                    if (innerDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        innerDoc.RootElement.TryGetProperty(field, out var innerVal) &&
                        innerVal.ValueKind == System.Text.Json.JsonValueKind.String)
                        return innerVal.GetString();
                }
                return null;
            }
            return root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                   root.TryGetProperty(field, out var value) &&
                   value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async Task ApplyKaraokeAutoNextAsync()
    {
        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync($"window.__scpAutoNext={(_karaokeAutoNext ? "true" : "false")};");
        }
        catch { /* page is navigating */ }
    }

    public void PostMessage(string message)
    {
        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
            if (message.TrimStart().StartsWith('{')) core.PostWebMessageAsJson(message);
            else core.PostWebMessageAsString(message);
            if (message.Contains("\"action\":\"stop\"", StringComparison.OrdinalIgnoreCase))
            {
                _isKaraokePlaying = false;
                _resumeKaraokeAfterFreeze = false;
                PauseKaraokeMedia(resetPosition: true);
            }
            else if (message.Contains("\"action\":\"pause\"", StringComparison.OrdinalIgnoreCase))
            {
                _resumeKaraokeAfterFreeze = false;
                PauseKaraokeMedia();
            }
            else if (message.Contains("\"action\":\"play\"", StringComparison.OrdinalIgnoreCase))
            {
                if (_isFrozen)
                {
                    _resumeKaraokeAfterFreeze = true;
                    PauseKaraokeMedia();
                }
                else
                {
                    _isKaraokePlaying = true;
                    _resumeKaraokeAfterFreeze = false;
                    if (_isWatchFallbackActive)
                        ResumeKaraokeMedia();
                    _ = ApplyKaraokeVolumeAsync();
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    public void SetKaraokeVolume(double volume)
    {
        _karaokeVolume = Math.Clamp(volume, 0, 1);
        _ = ApplyKaraokeVolumeAsync();
    }

    public void SetKaraokeMuted(bool muted)
    {
        _karaokeMuted = muted;
        _ = ApplyKaraokeVolumeAsync();
    }

    public async Task SeekKaraokeAsync(double positionSeconds)
    {
        positionSeconds = Math.Max(0, positionSeconds);
        var value = positionSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_isWatchFallbackActive)
        {
            await SendWatchControlAsync($"seek:{value}");
            return;
        }
        PostMessage($"{{\"type\":\"karaoke\",\"action\":\"seek\",\"position\":{value},\"time\":{value}}}");
        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
            await core.ExecuteScriptAsync(
                $"try{{var m=window.__scpMedia?window.__scpMedia():document.querySelector('video,audio');" +
                $"if(m){{m.currentTime=Math.min({value},Number.isFinite(m.duration)?m.duration:{value});}}}}catch(_){{}}");
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private async Task ApplyKaraokeVolumeAsync()
    {
        var value = _karaokeVolume.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var effectiveMuted = _karaokeMuted;
        var muted = effectiveMuted ? "true" : "false";
        var percent = (_karaokeVolume * 100).ToString(System.Globalization.CultureInfo.InvariantCulture);

        try
        {
            if (_isWatchFallbackActive && YouTubeWatchWebView.CoreWebView2 is { } watchCore)
            {
                watchCore.IsMuted = effectiveMuted;
                await watchCore.ExecuteScriptAsync(
                    $"window.__scpWatchVolume={value};window.__scpWatchMuted={muted};" +
                    $"if(window.__scpWatchApplyAudio)window.__scpWatchApplyAudio();");
            }
        }
        catch { /* watch navigation in progress */ }

        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
            // While Native Watch Mode owns audio, keep KaraokeWebView muted so hidden embeds never bleed audio.
            if (_isWatchFallbackActive)
            {
                core.IsMuted = true;
                return;
            }
            core.IsMuted = effectiveMuted;
            if (!effectiveMuted)
                PostMessage($"{{\"type\":\"karaoke\",\"action\":\"volume\",\"value\":{percent},\"scale\":\"percent\"}}");
            PostMessage($"{{\"type\":\"karaoke\",\"action\":\"mute\",\"muted\":{muted}}}");
            await core.ExecuteScriptAsync($"document.querySelectorAll('video').forEach(e=>{{e.muted={muted};e.volume={value};}});");
        }
        catch { /* navigation in progress */ }
    }

    public void HideKaraoke()
    {
        StopYouTubeWatch(restoreKaraokeView: false);
        PauseKaraokeMedia();
        try { KaraokeWebView.CoreWebView2?.Stop(); } catch { /* ignore */ }
        _isKaraokeNavigating = false;
        _karaokeHiddenForOverlay = false;
        _karaokeHiddenForWatch = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        Helpers.WebView2Performance.TrimMemoryWorkingSet(KaraokeWebView.CoreWebView2, lowMemory: true);
        _isKaraokePlaying = false;
        ShowIdle();
    }

    public async Task<bool> PlayAsync(string filePath, double volume, bool loop)
    {
        var operationId = ++_localMediaOperationId;
        _pendingLocalMediaStart?.TrySetResult(false);
        await _localMediaStartGate.WaitAsync();
        try
        {
            if (operationId != _localMediaOperationId || _isFrozen)
                return false;
            var started = await PlayOwnedAsync(filePath, volume, loop);
            if (operationId == _localMediaOperationId && !_isFrozen)
                return started;

            if (started)
                ResetLocalMediaPipeline();
            return false;
        }
        finally
        {
            _localMediaStartGate.Release();
        }
    }

    private async Task<bool> PlayOwnedAsync(string filePath, double volume, bool loop)
    {
        _isLooping = loop;

        if (MetadataService.IsImageFormat(filePath))
        {
            try
            {
                PlayImage(filePath);
                return !_isFrozen;
            }
            catch
            {
                return false;
            }
        }

        StopYouTubeWatch(restoreKaraokeView: false);
        PauseKaraokeMedia();
        _karaokeHiddenForOverlay = false;
        _karaokeHiddenForWatch = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        _isKaraokePlaying = false;
        IdlePanel.Visibility = Visibility.Collapsed;

        StopImageTimer();
        _isImageActive = false;
        HideImages();
        Player.Visibility = Visibility.Visible;

        try
        {
            Player.Stop();
            Player.Close();
            Player.Source = null;
        }
        catch { /* previous media teardown */ }
        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingLocalMediaStart = opened;
        RoutedEventHandler onOpened = (_, _) => opened.TrySetResult(true);
        EventHandler<ExceptionRoutedEventArgs> onFailed = (_, _) => opened.TrySetResult(false);
        Player.MediaOpened += onOpened;
        Player.MediaFailed += onFailed;
        try
        {
            Player.Source = new Uri(filePath, UriKind.Absolute);
            Player.Volume = volume;
            Player.Play();

            var result = await Task.WhenAny(opened.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            var started = ReferenceEquals(result, opened.Task) && await opened.Task;
            if (!started || _isFrozen)
            {
                try
                {
                    Player.Stop();
                    Player.Close();
                    Player.Source = null;
                }
                catch { /* failed media cleanup */ }
                Player.Visibility = Visibility.Collapsed;
                _isLocalMediaPlaying = false;
                return false;
            }

            _isLocalMediaPlaying = true;
            return true;
        }
        catch
        {
            try
            {
                Player.Stop();
                Player.Close();
                Player.Source = null;
            }
            catch { /* failed media cleanup */ }
            Player.Visibility = Visibility.Collapsed;
            _isLocalMediaPlaying = false;
            return false;
        }
        finally
        {
            Player.MediaOpened -= onOpened;
            Player.MediaFailed -= onFailed;
            if (ReferenceEquals(_pendingLocalMediaStart, opened))
                _pendingLocalMediaStart = null;
        }
    }

    private void CancelPendingLocalMediaStart()
    {
        _localMediaOperationId++;
        _pendingLocalMediaStart?.TrySetResult(false);
    }

    public void CancelPendingProgramStart()
        => CancelPendingLocalMediaStart();

    private void ResetLocalMediaPipeline()
    {
        try
        {
            Player.Stop();
            Player.Close();
            Player.Source = null;
        }
        catch { /* local media teardown */ }
        Player.Visibility = Visibility.Collapsed;
        _isLocalMediaPlaying = false;
    }

    private void PauseKaraokeMedia(bool resetPosition = false)
    {
        _isKaraokePlaying = false;
        if (_isWatchFallbackActive)
        {
            try
            {
                if (YouTubeWatchWebView.CoreWebView2 is { } watchCore)
                {
                    watchCore.IsMuted = true;
                    _ = watchCore.ExecuteScriptAsync(resetPosition
                        ? "if(window.__scpWatchControl)window.__scpWatchControl('stop');"
                        : "if(window.__scpWatchControl)window.__scpWatchControl('pause');");
                }
            }
            catch { /* ignore */ }
        }
        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
            // Core-level mute also covers cross-origin YouTube/SoundCloud iframes,
            // which cannot be reached through document.querySelectorAll.
            // IMPORTANT: Never PostWebMessageAsJson("stop"/"pause") from here — ApplyKaraokePlaybackAction
            // invokes PauseKaraokeMedia in response to page "ready"/"idle"/"paused" events, so posting
            // back to the page creates an infinite stop <-> idle feedback loop that kills playback!
            core.IsMuted = true;
            var reset = resetPosition
                ? "try{media.currentTime=0;}catch(_){}"
                : string.Empty;
            _ = core.ExecuteScriptAsync(
                $"document.querySelectorAll('video,audio').forEach(media=>{{media.pause();media.muted=true;{reset}}});");
        }
        catch { /* WebView may be navigating while the Program source changes. */ }
    }

    private void ResumeKaraokeMedia()
    {
        if (_isWatchFallbackActive)
        {
            try
            {
                if (YouTubeWatchWebView.CoreWebView2 is { } watchCore)
                {
                    watchCore.IsMuted = _karaokeMuted;
                    var value = _karaokeVolume.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var muted = _karaokeMuted ? "true" : "false";
                    _ = watchCore.ExecuteScriptAsync(
                        $"window.__scpWatchVolume={value};window.__scpWatchMuted={muted};" +
                        "if(window.__scpWatchControl)window.__scpWatchControl('play');");
                    _isKaraokePlaying = true;
                }
            }
            catch { /* ignore */ }
            return;
        }
        try
        {
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
            var value = _karaokeVolume.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var muted = _karaokeMuted ? "true" : "false";
            core.IsMuted = _karaokeMuted;
            _ = core.ExecuteScriptAsync(
                $"document.querySelectorAll('video,audio').forEach(media=>{{media.muted={muted};media.volume={value};media.play().catch(()=>{{}});}});");
            _isKaraokePlaying = true;
        }
        catch { /* WebView may be navigating while freeze is released. */ }
    }

    public void Pause()
    {
        if (_isImageActive)
        {
            _resumeImageAfterFreeze = false;
            _imageElapsedSeconds = GetPosition();
            _imageStopwatch.Reset();
            _imageTimer.Stop();
            return;
        }
        if (Player.CanPause)
        {
            _resumeMediaAfterFreeze = false;
            Player.Pause();
            _isLocalMediaPlaying = false;
        }
    }

    public void Resume()
    {
        if (_isFrozen)
        {
            if (_isImageActive)
                _resumeImageAfterFreeze = true;
            else if (Player.Visibility == Visibility.Visible && Player.Source is not null)
                _resumeMediaAfterFreeze = true;
            return;
        }

        if (_isImageActive)
        {
            StartImageClock();
            return;
        }
        Player.Play();
        _isLocalMediaPlaying = true;
    }

    public double GetPosition() => _isImageActive
        ? (_imageDurationSeconds > 0
            ? Math.Min(_imageDurationSeconds, _imageElapsedSeconds + _imageStopwatch.Elapsed.TotalSeconds)
            : 0)
        : Player.Position.TotalSeconds;

    public double GetDuration() => _isImageActive
        ? _imageDurationSeconds
        : (Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan.TotalSeconds : 0);

    public void Seek(double positionSeconds)
    {
        if (_isImageActive)
        {
            if (_imageDurationSeconds <= 0) return;
            _imageElapsedSeconds = Math.Clamp(positionSeconds, 0, _imageDurationSeconds);
            StartImageClock();
        }
        else
        {
            Player.Position = TimeSpan.FromSeconds(Math.Max(0, positionSeconds));
        }
    }

    /// <summary>Clear media, show black + logo (safe between songs).</summary>
    public void ShowStandby()
    {
        // Hide WebViews BEFORE clearing airspace overlays so overlays never flash a 1-frame WebView underneath.
        StopYouTubeWatch(restoreKaraokeView: false);
        PauseKaraokeMedia();
        try { KaraokeWebView.CoreWebView2?.Stop(); } catch { /* ignore */ }
        _isKaraokeNavigating = false;
        _karaokeHiddenForOverlay = false;
        _karaokeHiddenForWatch = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        Helpers.WebView2Performance.TrimMemoryWorkingSet(KaraokeWebView.CoreWebView2, lowMemory: true);
        _isKaraokePlaying = false;

        StopCountdown();
        ClearSafeScene();
        CancelPendingLocalMediaStart();
        ClearTestPattern();
        SetBlackout(false);
        CancelFreezeWithoutResume();
        StopImageTimer();
        _isImageActive = false;
        try
        {
            Player.Stop();
            Player.Source = null;
        }
        catch { /* ignore */ }

        Player.Visibility = Visibility.Collapsed;
        _isLocalMediaPlaying = false;
        HideImages();
        _resumeMediaAfterFreeze = false;
        _resumeImageAfterFreeze = false;
        _resumeKaraokeAfterFreeze = false;
        ShowIdle();
    }

    private void PlayImage(string filePath)
    {
        StopYouTubeWatch(restoreKaraokeView: false);
        PauseKaraokeMedia();
        _karaokeHiddenForOverlay = false;
        _karaokeHiddenForWatch = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        Helpers.WebView2Performance.TrimMemoryWorkingSet(KaraokeWebView.CoreWebView2, lowMemory: true);
        _isKaraokePlaying = false;
        IdlePanel.Visibility = Visibility.Collapsed;
        Player.Stop();
        Player.Source = null;
        Player.Visibility = Visibility.Collapsed;
        _isLocalMediaPlaying = false;

        var next = ReferenceEquals(_visibleImage, ImageFront) ? ImageBack : ImageFront;
        var previous = _visibleImage;
        next.Source = LoadDisplayBitmap(filePath);
        next.Visibility = Visibility.Visible;
        next.Opacity = 0;

        var fade = TimeSpan.FromMilliseconds(400);
        next.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, fade));
        if (previous is not null)
        {
            var fadeOut = new DoubleAnimation(previous.Opacity, 0, fade);
            fadeOut.Completed += (_, _) =>
            {
                if (!ReferenceEquals(previous, _visibleImage))
                {
                    previous.Visibility = Visibility.Collapsed;
                    previous.Source = null;
                }
            };
            previous.BeginAnimation(OpacityProperty, fadeOut);
        }

        _visibleImage = next;
        // Images are still sources: keep them on Program until another source or STOP replaces them.
        _imageDurationSeconds = 0;
        _imageElapsedSeconds = 0;
        _isImageActive = true;
        StartImageClock();
        if (_isFrozen)
        {
            _resumeImageAfterFreeze = true;
            PauseImageClock();
        }
    }

    private void StartImageClock()
    {
        if (!_isImageActive) return;
        _imageTimer.Stop();
        if (_imageDurationSeconds <= 0)
        {
            _imageStopwatch.Reset();
            return;
        }
        _imageTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.01, _imageDurationSeconds - _imageElapsedSeconds));
        _imageStopwatch.Restart();
        _imageTimer.Start();
    }

    private void PauseImageClock()
    {
        if (!_isImageActive || !_imageTimer.IsEnabled) return;
        _imageElapsedSeconds = GetPosition();
        _imageStopwatch.Reset();
        _imageTimer.Stop();
    }

    private static BitmapImage LoadDisplayBitmap(string filePath)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
        bitmap.DecodePixelWidth = 3840;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void OnImageTimerTick(object? sender, EventArgs e)
    {
        _imageTimer.Stop();
        _imageElapsedSeconds = _imageDurationSeconds;
        _imageStopwatch.Reset();
        if (_isLooping)
        {
            _imageElapsedSeconds = 0;
            _imageStopwatch.Restart();
            _imageTimer.Start();
            return;
        }
        ImageEnded?.Invoke(this, EventArgs.Empty);
    }

    private void StopImageTimer()
    {
        _imageTimer.Stop();
        _imageStopwatch.Reset();
        _imageElapsedSeconds = 0;
        _imageDurationSeconds = 0;
    }

    private void HideImages()
    {
        foreach (var image in new[] { ImageFront, ImageBack })
        {
            image.BeginAnimation(OpacityProperty, null);
            image.Opacity = 0;
            image.Visibility = Visibility.Collapsed;
            image.Source = null;
        }
        _visibleImage = null;
    }

    public void Stop() => Pause();

    private void ShowIdle()
    {
        IdlePanel.Visibility = Visibility.Visible;
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_isLooping)
        {
            Player.Position = TimeSpan.Zero;
            Player.Play();
            e.Handled = true;
            return;
        }

        // Natural end keeps the final Program frame until another source replaces it.
        Player.Pause();
        _isLocalMediaPlaying = false;
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        var menu = new System.Windows.Controls.ContextMenu();

        // 1) Toàn màn hình (Submenu)
        var fullscreenMenu = new System.Windows.Controls.MenuItem { Header = "Toàn màn hình" };
        int index = 1;
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var capture = screen;
            var n = index;
            var item = new System.Windows.Controls.MenuItem
            {
                Header = $"Display {n}{(screen.Primary ? " (Chính)" : "")} ({screen.Bounds.Width}×{screen.Bounds.Height})"
            };
            item.Click += (_, _) =>
            {
                VideoPlayerService.PlaceOnScreen(this, capture, showInTaskbar: false);
            };
            fullscreenMenu.Items.Add(item);
            index++;
        }
        menu.Items.Add(fullscreenMenu);

        // 2) Chỉnh cửa sổ khít với nội dung
        var fitItem = new System.Windows.Controls.MenuItem { Header = "Chỉnh cửa sổ khít với nội dung" };
        fitItem.Click += (_, _) =>
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            Width = 960;
            Height = 540;
            WindowState = WindowState.Normal;
            // Center on primary screen (convert physical pixels to WPF DIPs)
            var primaryScreen = System.Windows.Forms.Screen.PrimaryScreen
                                ?? System.Windows.Forms.Screen.AllScreens.FirstOrDefault();
            if (primaryScreen is null) return;
            var area = primaryScreen.WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            var areaLeft = area.Left / dpi.DpiScaleX;
            var areaTop = area.Top / dpi.DpiScaleY;
            var areaWidth = area.Width / dpi.DpiScaleX;
            var areaHeight = area.Height / dpi.DpiScaleY;
            Left = areaLeft + (areaWidth - Width) / 2;
            Top = areaTop + (areaHeight - Height) / 2;
        };
        menu.Items.Add(fitItem);

        // 3) Luôn hiện trên cùng (Checkable toggle)
        var topmostItem = new System.Windows.Controls.MenuItem
        {
            Header = "Luôn hiện trên cùng",
            IsCheckable = true,
            IsChecked = this.Topmost
        };
        topmostItem.Click += (_, _) =>
        {
            this.Topmost = !this.Topmost;
        };
        menu.Items.Add(topmostItem);

        menu.Items.Add(new System.Windows.Controls.Separator());

        // 4) Đóng
        var closeItem = new System.Windows.Controls.MenuItem { Header = "Đóng" };
        closeItem.Click += (_, _) =>
        {
            this.Close();
        };
        menu.Items.Add(closeItem);

        menu.IsOpen = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _isWindowClosed = true;
        Interlocked.Increment(ref _watchOperationId);
        CancelPendingLocalMediaStart();
        _transitionFadeTcs?.TrySetResult(false);
        _transitionFadeTcs = null;
        _countdownGeneration++;
        _countdownTimer.Stop();
        _countdownTimer.Tick -= OnCountdownTimerTick;
        MarqueeTextBlock.BeginAnimation(Canvas.LeftProperty, null);
        _imageTimer.Stop();
        _imageTimer.Tick -= OnImageTimerTick;
        Player.MediaEnded -= Player_MediaEnded;
        try
        {
            Player.Stop();
            Player.Close();
            Player.Source = null;
        }
        catch { }
        try
        {
            if (KaraokeWebView.CoreWebView2 is { } core)
            {
                core.WebMessageReceived -= OnKaraokeWebMessageReceived;
                core.NewWindowRequested -= OnWebViewNewWindowRequested;
                core.ContainsFullScreenElementChanged -= OnWebViewFullScreenElementChanged;
                if (_processFailureHooked)
                    core.ProcessFailed -= OnKaraokeProcessFailed;
            }
        }
        catch { }
        try
        {
            if (YouTubeWatchWebView.CoreWebView2 is { } watchCore)
            {
                watchCore.WebMessageReceived -= OnWatchWebMessageReceived;
                watchCore.NewWindowRequested -= OnWebViewNewWindowRequested;
                watchCore.ContainsFullScreenElementChanged -= OnWebViewFullScreenElementChanged;
                watchCore.ProcessFailed -= OnWatchProcessFailed;
            }
        }
        catch { }
        try { YouTubeWatchWebView.Dispose(); } catch { }
        try { KaraokeWebView.Dispose(); } catch { }
        _watchInitGate.Dispose();
        _karaokeNavigationStartGate.Dispose();
        _localMediaStartGate.Dispose();
        base.OnClosed(e);
    }

    private static void OnWebViewNewWindowRequested(
        object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Never allow popups/ads/extension tabs to open unmanaged windows on top of fullscreen TV.
        e.Handled = true;
    }

    private void OnWebViewFullScreenElementChanged(object? sender, object e)
    {
        // Keep fullscreen strictly scoped inside the PROGRAM WebView; never auto-toggle external M1/M2 window.
    }

    private void OnWatchProcessFailed(
        object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedEventArgs e)
    {
        if (_isWindowClosed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isWatchFallbackActive) return;
            var failedId = _activeWatchVideoId;
            StopYouTubeWatch(restoreKaraokeView: true);
            NotifyKaraokeWatchError(failedId, $"Watch process failed ({e.ProcessFailedKind})");
        });
    }

    /// <summary>
    /// Reloads active WebView2 content so newly installed/toggled browser extensions
    /// (e.g. uBlock Origin Lite) inject rules and scriptlets immediately.
    /// </summary>
    public void ReloadActiveMediaForExtensions()
    {
        if (_isWindowClosed) return;
        try
        {
            if (_isWatchFallbackActive && YouTubeWatchWebView.CoreWebView2 is { } watchCore)
            {
                watchCore.Reload();
            }
            else if (KaraokeWebView.Visibility == Visibility.Visible && KaraokeWebView.CoreWebView2 is { } karaokeCore)
            {
                karaokeCore.Reload();
            }
        }
        catch { /* best effort */ }
    }

    private void NotifyKaraokeWatchError(string? videoId, string reason)
    {
        try
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "watchError",
                videoId = videoId ?? string.Empty,
                reason
            });
            KaraokeWebView.CoreWebView2?.PostWebMessageAsJson(payload);
        }
        catch { /* ignore */ }
    }

    // ─── Native YouTube Watch Layer (0% embed-block playback on youtube.com/watch) ───

    private void HandleWatchFallbackCommand(string json)
    {
        var action = (ExtractKaraokeMessageField(json, "action") ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "play":
            {
                var videoId = (ExtractKaraokeMessageField(json, "videoId") ?? string.Empty).Trim();
                var title = ExtractKaraokeMessageField(json, "title") ?? string.Empty;
                if (!string.IsNullOrEmpty(videoId))
                    _ = StartYouTubeWatchAsync(videoId, title);
                break;
            }
            case "stop":
                StopYouTubeWatch();
                break;
            case "pause":
                _ = SendWatchControlAsync("pause");
                break;
            case "playmedia":
            case "resume":
                if (YouTubeWatchWebView.CoreWebView2 is { } resumeCore)
                {
                    try { resumeCore.IsMuted = _karaokeMuted; } catch { /* ignore */ }
                }
                _ = ApplyKaraokeVolumeAsync();
                _ = SendWatchControlAsync("play");
                break;
            case "toggle":
                if (YouTubeWatchWebView.CoreWebView2 is { } toggleCore)
                {
                    try { toggleCore.IsMuted = _karaokeMuted; } catch { /* ignore */ }
                }
                _ = ApplyKaraokeVolumeAsync();
                _ = SendWatchControlAsync("toggle");
                break;
            case "replay":
                if (YouTubeWatchWebView.CoreWebView2 is { } replayCore)
                {
                    try { replayCore.IsMuted = _karaokeMuted; } catch { /* ignore */ }
                }
                _ = ApplyKaraokeVolumeAsync();
                _ = SendWatchControlAsync("replay");
                break;
            case "seek":
            {
                var sec = ExtractKaraokeMessageNumber(json, "seconds") ?? ExtractKaraokeMessageNumber(json, "time");
                if (sec is >= 0)
                    _ = SendWatchControlAsync($"seek:{sec.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
                break;
            }
            case "banner":
                _watchBannerJson = json;
                if (_isWatchFallbackActive)
                    _ = ApplyBannerToWatchWebViewAsync();
                break;
            case "setfullscreen":
            {
                var enabled = json.Contains("\"enabled\":true", StringComparison.OrdinalIgnoreCase);
                _ = SendWatchControlAsync(enabled ? "fullscreen:1" : "fullscreen:0");
                break;
            }
        }
    }

    private async Task StartYouTubeWatchAsync(string videoId, string title)
    {
        if (_isWindowClosed || _isFrozen) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(videoId, @"^[A-Za-z0-9_-]{6,20}$"))
            return;

        var opId = Interlocked.Increment(ref _watchOperationId);
        bool gateAcquired = false;
        try
        {
            await _watchInitGate.WaitAsync();
            gateAcquired = true;
            if (_isWindowClosed || _isFrozen || opId != Volatile.Read(ref _watchOperationId))
                return;

            await WebView2Performance.EnsureOptimizedAsync(YouTubeWatchWebView);
            if (_isWindowClosed || _isFrozen || opId != Volatile.Read(ref _watchOperationId))
                return;

            await EnsureWatchHooksAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        catch
        {
            if (!_isWindowClosed && opId == Volatile.Read(ref _watchOperationId))
                NotifyKaraokeWatchError(videoId, "WebView2 watch init failed");
            return;
        }
        finally
        {
            if (gateAcquired)
            {
                try { _watchInitGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        if (_isWindowClosed || _isFrozen || opId != Volatile.Read(ref _watchOperationId))
            return;

        var core = YouTubeWatchWebView.CoreWebView2;
        if (core is null) return;

        _isWatchFallbackActive = true;
        _activeWatchVideoId = videoId;
        _activeWatchTitle = title ?? string.Empty;
        _watchReportedPlaying = false;
        core.IsMuted = _karaokeMuted;
        try
        {
            if (KaraokeWebView.CoreWebView2 is { } karaokeCore)
                karaokeCore.IsMuted = true;
        }
        catch { /* ignore */ }

        // Collapse KaraokeWebView's Win32 HWND so it NEVER overlaps YouTubeWatchWebView
        // in airspace/DWM thumbnail preview (its CoreWebView2/JS/WebSocket stay 100% alive).
        if (KaraokeWebView.Visibility == Visibility.Visible)
        {
            _karaokeHiddenForWatch = true;
            KaraokeWebView.Visibility = Visibility.Collapsed;
        }
        else if (_karaokeHiddenForOverlay)
        {
            _karaokeHiddenForWatch = true;
        }

        if (HasBlockingAirspaceOverlay())
        {
            _watchHiddenForOverlay = true;
            YouTubeWatchWebView.Visibility = Visibility.Collapsed;
        }
        else
        {
            _watchHiddenForOverlay = false;
            YouTubeWatchWebView.Visibility = Visibility.Visible;
            ScheduleProgramLayout();
            ProgramCanvas.UpdateLayout();
            YouTubeWatchWebView.UpdateLayout();
        }
        SyncMarqueeOverlayVisibility();

        // Sync target volume/mute before navigating so MC Talkover / Mute never blasts at 100%.
        _ = ApplyKaraokeVolumeAsync();

        var url = $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}&autoplay=1&rel=0";
        try
        {
            core.Navigate(url);
        }
        catch
        {
            NotifyKaraokeWatchError(videoId, "Watch navigation failed");
        }
    }

    private void StopYouTubeWatch(bool restoreKaraokeView = true)
    {
        Interlocked.Increment(ref _watchOperationId);
        var wasHiddenForWatch = _karaokeHiddenForWatch;
        _isWatchFallbackActive = false;
        _watchHiddenForOverlay = false;
        _karaokeHiddenForWatch = false;
        _activeWatchVideoId = null;
        _activeWatchTitle = string.Empty;
        _watchBannerJson = string.Empty;
        _watchReportedPlaying = false;
        YouTubeWatchWebView.Visibility = Visibility.Collapsed;
        try
        {
            if (YouTubeWatchWebView.CoreWebView2 is { } core)
            {
                core.IsMuted = true;
                core.Stop();
                core.Navigate("about:blank");
            }
        }
        catch { /* ignore */ }

        if (restoreKaraokeView && wasHiddenForWatch)
        {
            if (HasBlockingAirspaceOverlay())
            {
                _karaokeHiddenForOverlay = true;
            }
            else
            {
                KaraokeWebView.Visibility = Visibility.Visible;
                ScheduleProgramLayout();
                ProgramCanvas.UpdateLayout();
                KaraokeWebView.UpdateLayout();
            }
        }
        SyncMarqueeOverlayVisibility();
    }

    private async Task EnsureWatchHooksAsync()
    {
        var core = YouTubeWatchWebView.CoreWebView2;
        if (core is null || _watchHooksInstalled) return;

        core.WebMessageReceived -= OnWatchWebMessageReceived;
        core.WebMessageReceived += OnWatchWebMessageReceived;
        core.NewWindowRequested -= OnWebViewNewWindowRequested;
        core.NewWindowRequested += OnWebViewNewWindowRequested;
        core.ContainsFullScreenElementChanged -= OnWebViewFullScreenElementChanged;
        core.ContainsFullScreenElementChanged += OnWebViewFullScreenElementChanged;
        core.ProcessFailed -= OnWatchProcessFailed;
        core.ProcessFailed += OnWatchProcessFailed;

        // Block YouTube's built-in autoplay from hijacking the stage TV to a random unrelated video.
        YouTubeWatchWebView.NavigationStarting += (_, e) =>
        {
            if (!_isWatchFallbackActive || string.IsNullOrEmpty(_activeWatchVideoId)) return;
            var uriStr = e.Uri ?? string.Empty;
            if (uriStr.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
            if (Uri.TryCreate(uriStr, UriKind.Absolute, out var uri) &&
                uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                uri.AbsolutePath.Equals("/watch", StringComparison.OrdinalIgnoreCase))
            {
                var query = uri.Query;
                var match = System.Text.RegularExpressions.Regex.Match(query, @"(?:^\?|&)v=([^&]+)");
                if (match.Success)
                {
                    var navVideoId = Uri.UnescapeDataString(match.Groups[1].Value);
                    if (!string.Equals(navVideoId, _activeWatchVideoId, StringComparison.Ordinal))
                    {
                        e.Cancel = true;
                    }
                }
            }
        };

        YouTubeWatchWebView.NavigationCompleted += async (_, e) =>
        {
            if (!_isWatchFallbackActive) return;
            if (!e.IsSuccess)
            {
                if (e.WebErrorStatus != Microsoft.Web.WebView2.Core.CoreWebView2WebErrorStatus.OperationCanceled)
                {
                    NotifyKaraokeWatchError(_activeWatchVideoId, $"Navigation failed: {e.WebErrorStatus}");
                }
                return;
            }
            await ApplyKaraokeVolumeAsync();
            await ApplyMarqueeToWebViewAsync();
            await ApplyBannerToWatchWebViewAsync();
        };

        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            """
            (function () {
              if (window.self !== window.top) return;
              if (window.__scpWatchHooked) return;
              window.__scpWatchHooked = true;
              window.__scpWatchVolume = 1.0;
              window.__scpWatchMuted = false;
              window.__scpWatchFullBleed = true;
              var userPaused = false;
              var endedForId = null;
              var startedForId = null;
              var lastAdShowing = false;
              var adCooldownTicks = 0;
              var errorReportedForId = null;
              var pageLoadedAt = Date.now();

              function injectTheaterCss() {
                if (!location.hostname.includes('youtube.com') || !location.pathname.startsWith('/watch')) return;
                var existing = document.getElementById('__scpYtWatchStyle');
                if (!window.__scpWatchFullBleed) {
                  if (existing) existing.remove();
                  try {
                    var mp0 = document.getElementById('movie_player');
                    var v0 = document.querySelector('video.html5-main-video');
                    if (mp0) { mp0.style.removeProperty('position'); mp0.style.removeProperty('inset'); mp0.style.removeProperty('width'); mp0.style.removeProperty('height'); mp0.style.removeProperty('max-width'); mp0.style.removeProperty('max-height'); mp0.style.removeProperty('z-index'); }
                    if (v0) { v0.style.removeProperty('position'); v0.style.removeProperty('inset'); v0.style.removeProperty('left'); v0.style.removeProperty('top'); v0.style.removeProperty('width'); v0.style.removeProperty('height'); v0.style.removeProperty('max-width'); v0.style.removeProperty('max-height'); v0.style.removeProperty('object-fit'); }
                    window.dispatchEvent(new Event('resize'));
                  } catch (_) {}
                  return;
                }
                if (existing) return;
                var style = document.createElement('style');
                style.id = '__scpYtWatchStyle';
                style.textContent = [
                  'html, body { background: #000 !important; overflow: hidden !important; margin: 0 !important; padding: 0 !important; width: 100vw !important; height: 100vh !important; }',
                  'ytd-masthead, #masthead-container, #secondary, #below, #related, #comments, #guide, tp-yt-app-drawer, ytd-mini-guide-renderer, ytd-miniplayer, #chat, ytd-merch-shelf-renderer, #cinematics, ytd-popup-container, tp-yt-paper-dialog, .ytp-chrome-top, .ytp-watermark, .ytp-pause-overlay, .ytp-endscreen-content, .ytp-ce-element, .ytp-cards-teaser, .ytp-suggested-action, .ytp-fullscreen-grid-stills-container, .ytp-autonav-endscreen-upnext-container { display: none !important; }',
                  'ytd-app, #content, #page-manager, ytd-watch-flexy, #full-bleed-container, #player-full-bleed-container, #columns, #primary, #primary-inner, #player, #player-container-outer, #player-container-inner, #player-container, #ytd-player { position: static !important; transform: none !important; filter: none !important; perspective: none !important; contain: none !important; clip-path: none !important; overflow: visible !important; margin: 0 !important; padding: 0 !important; }',
                  '#movie_player { position: fixed !important; inset: 0 !important; top: 0 !important; left: 0 !important; right: 0 !important; bottom: 0 !important; width: 100vw !important; height: 100vh !important; max-width: none !important; max-height: none !important; z-index: 2147483000 !important; background: #000 !important; }',
                  '#movie_player .html5-video-container { position: absolute !important; inset: 0 !important; width: 100% !important; height: 100% !important; max-width: none !important; max-height: none !important; }',
                  '#movie_player video.html5-main-video { position: absolute !important; inset: 0 !important; width: 100% !important; height: 100% !important; max-width: none !important; max-height: none !important; left: 0 !important; top: 0 !important; object-fit: contain !important; }'
                ].join('\n');
                (document.head || document.documentElement).appendChild(style);
                try { window.dispatchEvent(new Event('resize')); } catch (_) {}
              }

              document.addEventListener('click', function (e) {
                try {
                  if (e.target && e.target.closest && e.target.closest('.ytp-fullscreen-button, .ytp-size-button')) {
                    e.preventDefault();
                    e.stopImmediatePropagation();
                    window.__scpWatchFullBleed = !window.__scpWatchFullBleed;
                    injectTheaterCss();
                  }
                } catch (_) {}
              }, true);

              window.__scpWatchApplyAudio = function () {
                try {
                  var v = document.querySelector('video.html5-main-video');
                  if (!v) return;
                  var vol = Math.max(0, Math.min(1, Number(window.__scpWatchVolume)));
                  if (Number.isFinite(vol) && Math.abs(v.volume - vol) > 0.01) v.volume = vol;
                  var targetMuted = !!window.__scpWatchMuted;
                  if (v.muted !== targetMuted) v.muted = targetMuted;
                } catch (_) {}
              };

              window.__scpWatchControl = function (cmd) {
                try {
                  var mp = document.getElementById('movie_player');
                  var v = document.querySelector('video.html5-main-video');
                  if (!v && !mp) return;
                  if (cmd === 'play') {
                    userPaused = false;
                    window.__scpWatchApplyAudio();
                    if (mp && typeof mp.playVideo === 'function') { try { mp.playVideo(); } catch (_) {} }
                    if (v) v.play().catch(function () {});
                  } else if (cmd === 'pause') {
                    userPaused = true;
                    if (mp && typeof mp.pauseVideo === 'function') { try { mp.pauseVideo(); } catch (_) {} }
                    if (v) v.pause();
                  } else if (cmd === 'toggle') {
                    var isPaused = v ? v.paused : (mp && typeof mp.getPlayerState === 'function' ? mp.getPlayerState() !== 1 : true);
                    if (isPaused) {
                      userPaused = false;
                      window.__scpWatchApplyAudio();
                      if (mp && typeof mp.playVideo === 'function') { try { mp.playVideo(); } catch (_) {} }
                      if (v) v.play().catch(function () {});
                    } else {
                      userPaused = true;
                      if (mp && typeof mp.pauseVideo === 'function') { try { mp.pauseVideo(); } catch (_) {} }
                      if (v) v.pause();
                    }
                  } else if (cmd === 'replay') {
                    userPaused = false;
                    endedForId = null;
                    if (mp && typeof mp.seekTo === 'function') { try { mp.seekTo(0, true); } catch (_) {} }
                    if (v) v.currentTime = 0;
                    window.__scpWatchApplyAudio();
                    if (mp && typeof mp.playVideo === 'function') { try { mp.playVideo(); } catch (_) {} }
                    if (v) v.play().catch(function () {});
                  } else if (cmd === 'stop') {
                    userPaused = true;
                    if (mp && typeof mp.pauseVideo === 'function') { try { mp.pauseVideo(); } catch (_) {} }
                    if (v) { v.pause(); v.muted = true; }
                  } else if (typeof cmd === 'string' && cmd.indexOf('fullscreen:') === 0) {
                    window.__scpWatchFullBleed = cmd === 'fullscreen:1';
                    injectTheaterCss();
                  } else if (typeof cmd === 'string' && cmd.indexOf('seek:') === 0) {
                    var sec = parseFloat(cmd.slice(5));
                    if (Number.isFinite(sec)) {
                      var dur = (mp && typeof mp.getDuration === 'function' ? Number(mp.getDuration()) : 0) || (v && Number.isFinite(v.duration) ? v.duration : 0);
                      var maxT = dur > 0 ? dur : sec;
                      var clamped = Math.max(0, Math.min(sec, maxT));
                      if (maxT > 0 && clamped < maxT - 1.5) endedForId = null;
                      if (mp && typeof mp.seekTo === 'function') { try { mp.seekTo(clamped, true); } catch (_) {} }
                      if (v) v.currentTime = clamped;
                    }
                  }
                } catch (_) {}
              };

              window.addEventListener('keydown', function (e) {
                if (e.key === 'Escape') {
                  e.preventDefault();
                  e.stopPropagation();
                  try { chrome.webview.postMessage('ESC'); } catch (_) {}
                }
              }, true);

              function watchTick() {
                injectTheaterCss();
                if (!location.hostname.includes('youtube.com') || !location.pathname.startsWith('/watch')) return;
                var vid = new URLSearchParams(location.search).get('v') || '';
                if (!vid) return;

                var mp = document.getElementById('movie_player');
                var errEl = document.querySelector('.ytp-error, ytd-player-error-message-renderer:not([hidden])');
                if (errEl && errEl.offsetParent !== null && errorReportedForId !== vid && (Date.now() - pageLoadedAt) > 2500) {
                  errorReportedForId = vid;
                  try {
                    chrome.webview.postMessage(JSON.stringify({
                      type: 'watchError',
                      videoId: vid,
                      reason: (errEl.textContent || 'YouTube player error').trim().slice(0, 140)
                    }));
                  } catch (_) {}
                  return;
                }

                var adShowing = !!(mp && (mp.classList.contains('ad-showing') || mp.classList.contains('ad-interrupting')));
                if (lastAdShowing && !adShowing) {
                  adCooldownTicks = 5;
                } else if (adCooldownTicks > 0 && !adShowing) {
                  adCooldownTicks--;
                }
                lastAdShowing = adShowing;

                var v = document.querySelector('video.html5-main-video');
                if (!v) return;

                // Override YouTube JS inline sizing only while full-bleed inside PROGRAM is active.
                if (window.__scpWatchFullBleed) {
                  try {
                    if (mp) {
                      mp.style.setProperty('position', 'fixed', 'important');
                      mp.style.setProperty('inset', '0', 'important');
                      mp.style.setProperty('width', '100vw', 'important');
                      mp.style.setProperty('height', '100vh', 'important');
                      mp.style.setProperty('max-width', 'none', 'important');
                      mp.style.setProperty('max-height', 'none', 'important');
                      mp.style.setProperty('z-index', '2147483000', 'important');
                    }
                    v.style.setProperty('position', 'absolute', 'important');
                    v.style.setProperty('inset', '0', 'important');
                    v.style.setProperty('left', '0', 'important');
                    v.style.setProperty('top', '0', 'important');
                    v.style.setProperty('width', '100%', 'important');
                    v.style.setProperty('height', '100%', 'important');
                    v.style.setProperty('max-width', 'none', 'important');
                    v.style.setProperty('max-height', 'none', 'important');
                    v.style.setProperty('object-fit', 'contain', 'important');
                  } catch (_) {}
                }

                // Keep MC Talkover / Mute / Master volume enforced even when YouTube restores its saved volume.
                window.__scpWatchApplyAudio();

                if (startedForId !== vid) {
                  if (!userPaused && v.paused) {
                    try { window.dispatchEvent(new Event('resize')); } catch (_) {}
                    v.play().catch(function () {});
                  }
                  if (!v.paused && v.readyState >= 2) {
                    startedForId = vid;
                    endedForId = null;
                    try { window.dispatchEvent(new Event('resize')); } catch (_) {}
                  }
                }

                var ct = Number.isFinite(v.currentTime) ? v.currentTime : 0;
                var dur = Number.isFinite(v.duration) && v.duration > 0 ? v.duration : 0;
                if (dur > 5 && ct < dur - 2.0 && endedForId === vid) {
                  endedForId = null;
                }

                var playing = !v.paused && !v.ended && v.readyState >= 2;
                var isEnded = !adShowing && adCooldownTicks === 0 && (v.ended || (dur > 5 && ct >= dur - 0.35));

                try {
                  chrome.webview.postMessage(JSON.stringify({
                    type: 'watchProgress',
                    videoId: vid,
                    playing: playing,
                    currentTime: ct,
                    duration: dur,
                    adShowing: adShowing
                  }));
                } catch (_) {}

                if (isEnded && endedForId !== vid) {
                  endedForId = vid;
                  try { v.pause(); } catch (_) {}
                  try {
                    chrome.webview.postMessage(JSON.stringify({
                      type: 'watchEnded',
                      videoId: vid
                    }));
                  } catch (_) {}
                }
              }

              // Inject theater CSS & start autoplay immediately without waiting for the first interval tick.
              injectTheaterCss();
              if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', function () { injectTheaterCss(); watchTick(); }, { once: true });
              } else {
                watchTick();
              }
              setInterval(watchTick, 200);
            })();
            """);

        _watchHooksInstalled = true;
    }

    private async Task SendWatchControlAsync(string command)
    {
        try
        {
            var core = YouTubeWatchWebView.CoreWebView2;
            if (core is null) return;
            var escaped = System.Text.Json.JsonSerializer.Serialize(command);
            await core.ExecuteScriptAsync($"if(window.__scpWatchControl)window.__scpWatchControl({escaped});");
        }
        catch { /* ignore */ }
    }

    private async Task ApplyBannerToWatchWebViewAsync()
    {
        try
        {
            var core = YouTubeWatchWebView.CoreWebView2;
            if (core is null) return;
            if (string.IsNullOrWhiteSpace(_watchBannerJson))
            {
                await core.ExecuteScriptAsync(
                    "(function(){var a=document.getElementById('__scpStageTopLeft');if(a)a.remove();var b=document.getElementById('__scpStageTopRight');if(b)b.remove();})();");
                return;
            }

            var currentSinger = ExtractKaraokeMessageField(_watchBannerJson, "currentSinger") ?? string.Empty;
            var nextTitle = ExtractKaraokeMessageField(_watchBannerJson, "nextTitle") ?? string.Empty;
            var nextSinger = ExtractKaraokeMessageField(_watchBannerJson, "nextSinger") ?? string.Empty;
            var showUpNext = string.Equals(ExtractKaraokeMessageField(_watchBannerJson, "showUpNext"), "1", StringComparison.Ordinal);
            var showSinger = string.Equals(ExtractKaraokeMessageField(_watchBannerJson, "showSinger"), "1", StringComparison.Ordinal);

            var csJson = System.Text.Json.JsonSerializer.Serialize(currentSinger);
            var ntJson = System.Text.Json.JsonSerializer.Serialize(nextTitle);
            var nsJson = System.Text.Json.JsonSerializer.Serialize(nextSinger);

            var script =
                "(function(){" +
                "var cs=" + csJson + ",nt=" + ntJson + ",ns=" + nsJson +
                ",showS=" + (showSinger ? "true" : "false") + ",showN=" + (showUpNext ? "true" : "false") + ";" +
                "var tl=document.getElementById('__scpStageTopLeft');" +
                "if(showS && cs){" +
                "  if(!tl){tl=document.createElement('div');tl.id='__scpStageTopLeft';document.body.appendChild(tl);}" +
                "  tl.style.cssText='position:fixed;top:22px;left:24px;z-index:2147483645;pointer-events:none;background:rgba(8,14,26,0.86);border:1.5px solid rgba(56,189,248,0.55);border-radius:14px;padding:10px 18px;box-shadow:0 12px 32px rgba(0,0,0,0.65);backdrop-filter:blur(10px);font-family:\"Segoe UI\",Arial,sans-serif;max-width:44vw;';" +
                "  tl.textContent='';" +
                "  var lbl=document.createElement('div');lbl.textContent='🎤 ĐANG HÁT';lbl.style.cssText='font-size:11px;font-weight:800;letter-spacing:1.2px;color:#38BDF8;text-transform:uppercase;margin-bottom:2px;';" +
                "  var nm=document.createElement('div');nm.textContent=cs;nm.style.cssText='font-size:20px;font-weight:800;color:#FFFFFF;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;';" +
                "  tl.appendChild(lbl);tl.appendChild(nm);" +
                "} else if(tl){tl.remove();}" +
                "var tr=document.getElementById('__scpStageTopRight');" +
                "if(showN && nt){" +
                "  if(!tr){tr=document.createElement('div');tr.id='__scpStageTopRight';document.body.appendChild(tr);}" +
                "  tr.style.cssText='position:fixed;top:22px;right:24px;z-index:2147483645;pointer-events:none;background:rgba(8,14,26,0.90);border:1.5px solid rgba(52,211,153,0.55);border-radius:14px;padding:12px 18px;box-shadow:0 12px 32px rgba(0,0,0,0.7);backdrop-filter:blur(10px);font-family:\"Segoe UI\",Arial,sans-serif;max-width:44vw;';" +
                "  tr.textContent='';" +
                "  var b=document.createElement('div');b.textContent='⏭ BÀI TIẾP THEO';b.style.cssText='font-size:11px;font-weight:800;letter-spacing:1.2px;color:#34D399;text-transform:uppercase;margin-bottom:3px;';" +
                "  var t=document.createElement('div');t.textContent=nt;t.style.cssText='font-size:19px;font-weight:800;color:#FFFFFF;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;';" +
                "  tr.appendChild(b);tr.appendChild(t);" +
                "  if(ns){var s=document.createElement('div');s.textContent='🎤 '+ns;s.style.cssText='font-size:14px;font-weight:700;color:#FCD34D;margin-top:3px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;';tr.appendChild(s);}" +
                "} else if(tr){tr.remove();}" +
                "})();";
            await core.ExecuteScriptAsync(script);
        }
        catch { /* navigation in progress */ }
    }

    private void OnWatchWebMessageReceived(
        object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        string message;
        try { message = e.TryGetWebMessageAsString(); }
        catch { message = e.WebMessageAsJson ?? string.Empty; }
        if (string.IsNullOrWhiteSpace(message)) return;

        if (message.Trim().Equals("ESC", StringComparison.OrdinalIgnoreCase))
        {
            EscapeRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (message.Trim().Equals("TOGGLE_FULLSCREEN", StringComparison.OrdinalIgnoreCase))
        {
            KaraokeStateChanged?.Invoke("toggleWindowFullscreen", null);
            return;
        }

        if (!_isWatchFallbackActive) return;

        var msgType = ExtractKaraokeMessageField(message, "type");
        var videoId = ExtractKaraokeMessageField(message, "videoId");
        if (!string.IsNullOrEmpty(_activeWatchVideoId) &&
            !string.IsNullOrEmpty(videoId) &&
            !string.Equals(videoId, _activeWatchVideoId, StringComparison.Ordinal))
            return;

        if (string.Equals(msgType, "watchProgress", StringComparison.OrdinalIgnoreCase))
        {
            var ct = ExtractKaraokeMessageNumber(message, "currentTime") ?? 0;
            var dur = ExtractKaraokeMessageNumber(message, "duration") ?? 0;
            var playing = message.Contains("\"playing\":true", StringComparison.OrdinalIgnoreCase);
            var adShowing = message.Contains("\"adShowing\":true", StringComparison.OrdinalIgnoreCase);

            if (!adShowing && dur > 0)
                KaraokeProgressChanged?.Invoke(ct, dur);

            _isKaraokePlaying = playing;
            if (playing && !_watchReportedPlaying)
            {
                _watchReportedPlaying = true;
                KaraokeStateChanged?.Invoke("playing", _activeWatchTitle);
            }

            try
            {
                var forward = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "watchState",
                    videoId = _activeWatchVideoId,
                    playing,
                    currentTime = ct,
                    duration = dur,
                    adShowing
                });
                KaraokeWebView.CoreWebView2?.PostWebMessageAsJson(forward);
            }
            catch { /* ignore */ }
            return;
        }

        if (string.Equals(msgType, "watchEnded", StringComparison.OrdinalIgnoreCase))
        {
            _isKaraokePlaying = false;
            try
            {
                var forward = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "watchEnded",
                    videoId = _activeWatchVideoId
                });
                KaraokeWebView.CoreWebView2?.PostWebMessageAsJson(forward);
            }
            catch { /* ignore */ }
            return;
        }

        if (string.Equals(msgType, "watchError", StringComparison.OrdinalIgnoreCase))
        {
            var reason = ExtractKaraokeMessageField(message, "reason") ?? "Watch playback error";
            _isKaraokePlaying = false;
            NotifyKaraokeWatchError(_activeWatchVideoId, reason);
        }
    }
}
