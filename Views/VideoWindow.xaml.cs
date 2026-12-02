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
    private bool _isWindowClosed;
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
        OutputRoot.SizeChanged += (_, _) => ScheduleProgramLayout();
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

    internal LedOutputProfile CurrentLedProfile => _ledProfile;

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

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ScheduleProgramLayout();
        SyncWebViewLayoutForCurrentDpi();
    }

    private void SyncWebViewLayoutForCurrentDpi()
    {
        try
        {
            if (KaraokeWebView.CoreWebView2 is not null)
                KaraokeWebView.ZoomFactor = 1.0;
            KaraokeWebView.InvalidateMeasure();
            KaraokeWebView.InvalidateArrange();
            KaraokeWebView.UpdateLayout();

            if (KaraokeWebView.Visibility == Visibility.Visible && KaraokeWebView.Handle != IntPtr.Zero)
            {
                double canvasW = double.IsFinite(ProgramCanvas.ActualWidth) && ProgramCanvas.ActualWidth >= 2
                    ? ProgramCanvas.ActualWidth
                    : ProgramCanvas.Width;
                double canvasH = double.IsFinite(ProgramCanvas.ActualHeight) && ProgramCanvas.ActualHeight >= 2
                    ? ProgramCanvas.ActualHeight
                    : ProgramCanvas.Height;
                if (double.IsFinite(canvasW) && double.IsFinite(canvasH) && canvasW >= 2 && canvasH >= 2)
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    int targetW = Math.Max(2, (int)Math.Round(canvasW * Math.Max(0.5, dpi.DpiScaleX)));
                    int targetH = Math.Max(2, (int)Math.Round(canvasH * Math.Max(0.5, dpi.DpiScaleY)));
                    VideoPlayerService.EnsureChildHwndPixelSize(KaraokeWebView.Handle, targetW, targetH);
                }
            }
        }
        catch { /* WebView may not be initialized yet */ }
    }

    private void ScheduleProgramLayout()
    {
        ApplyProgramLayout();
        if (!IsLoaded) return;
        Dispatcher.BeginInvoke(ApplyProgramLayout,
            System.Windows.Threading.DispatcherPriority.Loaded);
        Dispatcher.BeginInvoke(ApplyProgramLayout,
            System.Windows.Threading.DispatcherPriority.Render);
        Dispatcher.BeginInvoke(() =>
            {
                ApplyProgramLayout();
                SyncWebViewLayoutForCurrentDpi();
            },
            System.Windows.Threading.DispatcherPriority.ContextIdle);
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
                               && KaraokeWebView.Visibility != Visibility.Visible;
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
           || _isKaraokeNavigating
           || KaraokeWebView.Source is not null;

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
        SyncMarqueeOverlayVisibility();
    }

    private void RestoreKaraokeAfterAirspaceOverlay()
    {
        if (!_karaokeHiddenForOverlay)
        {
            SyncMarqueeOverlayVisibility();
            return;
        }
        if (HasBlockingAirspaceOverlay())
        {
            SyncMarqueeOverlayVisibility();
            return;
        }
        _karaokeHiddenForOverlay = false;
        KaraokeWebView.Visibility = Visibility.Visible;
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
        if (KaraokeWebView.Visibility == Visibility.Visible)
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
                                         KaraokeWebView.Visibility == Visibility.Visible;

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
        if (_resumeKaraokeAfterFreeze && KaraokeWebView.Visibility == Visibility.Visible)
            ResumeKaraokeMedia();

        _resumeMediaAfterFreeze = false;
        _resumeImageAfterFreeze = false;
        _resumeKaraokeAfterFreeze = false;
    }

    internal static (double Width, double Height) ComputeProgramCanvasSize(
        double availableWidth,
        double availableHeight,
        LedOutputProfile profile,
        DpiScale dpi)
    {
        if (!double.IsFinite(availableWidth) || !double.IsFinite(availableHeight)
            || availableWidth < 2 || availableHeight < 2)
            return (double.NaN, double.NaN);

        double canvasWidth = Math.Max(1, profile.CanvasWidth);
        double canvasHeight = Math.Max(1, profile.CanvasHeight);

        switch (profile.ScalingMode)
        {
            case LedScalingMode.Stretch:
                return (availableWidth, availableHeight);
            case LedScalingMode.PixelPerfect:
                return (
                    canvasWidth / Math.Max(0.5, dpi.DpiScaleX),
                    canvasHeight / Math.Max(0.5, dpi.DpiScaleY));
            default:
                double scaleX = availableWidth / canvasWidth;
                double scaleY = availableHeight / canvasHeight;
                double scale = profile.ScalingMode == LedScalingMode.Fill
                    ? Math.Max(scaleX, scaleY)
                    : Math.Min(scaleX, scaleY);
                double width = canvasWidth * scale;
                double height = canvasHeight * scale;
                if (profile.ScalingMode == LedScalingMode.Fit
                    && Math.Abs(width - availableWidth) <= 2.0
                    && Math.Abs(height - availableHeight) <= 2.0)
                {
                    return (availableWidth, availableHeight);
                }
                return (width, height);
        }
    }

    private void ApplyProgramLayout()
    {
        double availableWidth = OutputRoot.ActualWidth;
        double availableHeight = OutputRoot.ActualHeight;
        if (!double.IsFinite(availableWidth) || !double.IsFinite(availableHeight)
            || availableWidth < 2 || availableHeight < 2)
        {
            availableWidth = ActualWidth;
            availableHeight = ActualHeight;
        }
        if (!double.IsFinite(availableWidth) || !double.IsFinite(availableHeight)
            || availableWidth < 2 || availableHeight < 2)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var (width, height) = ComputeProgramCanvasSize(availableWidth, availableHeight, _ledProfile, dpi);
        if (!double.IsFinite(width) || !double.IsFinite(height))
            return;

        ProgramCanvas.Width = width;
        ProgramCanvas.Height = height;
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
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void OnKaraokeWebMessageReceived(
        object? sender,
        Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        string message;
        try { message = e.TryGetWebMessageAsString(); }
        catch { message = e.WebMessageAsJson ?? string.Empty; }
        if (string.IsNullOrWhiteSpace(message)) return;

        var parsed = ParseKaraokeBridgeMessage(message);
        if (string.Equals(parsed.Action, "esc", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parsed.Action, "escape", StringComparison.OrdinalIgnoreCase))
        {
            EscapeRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (string.Equals(parsed.Action, "toggleWindowFullscreen", StringComparison.OrdinalIgnoreCase))
        {
            KaraokeStateChanged?.Invoke("toggleWindowFullscreen", null);
            return;
        }

        var action = parsed.Action;
        if (!string.IsNullOrWhiteSpace(action) &&
            !action.Equals("progress", StringComparison.OrdinalIgnoreCase))
        {
            ApplyKaraokePlaybackAction(action);
        }

        if (parsed.Position is >= 0 && parsed.Duration is > 0)
            KaraokeProgressChanged?.Invoke(parsed.Position.Value, parsed.Duration.Value);

        if (string.IsNullOrWhiteSpace(action) ||
            action.Equals("progress", StringComparison.OrdinalIgnoreCase)) return;
        KaraokeStateChanged?.Invoke(action, parsed.Title);
    }

    internal readonly record struct BridgeMessageEnvelope(
        string? Type,
        int Version,
        string? Action,
        double? Position,
        double? Duration,
        string? Title);

    internal static BridgeMessageEnvelope ParseKaraokeBridgeMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return default;

        var trimmed = raw.Trim();
        if (trimmed.Equals("ESC", StringComparison.OrdinalIgnoreCase))
            return new BridgeMessageEnvelope(null, 1, "esc", null, null, null);
        if (trimmed.Equals("TOGGLE_FULLSCREEN", StringComparison.OrdinalIgnoreCase))
            return new BridgeMessageEnvelope(null, 1, "toggleWindowFullscreen", null, null, null);

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var inner = root.GetString();
                if (string.IsNullOrWhiteSpace(inner))
                    return default;
                var innerTrimmed = inner.Trim();
                if (innerTrimmed.Equals("ESC", StringComparison.OrdinalIgnoreCase))
                    return new BridgeMessageEnvelope(null, 1, "esc", null, null, null);
                if (innerTrimmed.Equals("TOGGLE_FULLSCREEN", StringComparison.OrdinalIgnoreCase))
                    return new BridgeMessageEnvelope(null, 1, "toggleWindowFullscreen", null, null, null);
                if (!innerTrimmed.StartsWith('{'))
                    return default;
                using var innerDoc = System.Text.Json.JsonDocument.Parse(innerTrimmed);
                return ParseBridgeJsonElement(innerDoc.RootElement);
            }
            return ParseBridgeJsonElement(root);
        }
        catch (System.Text.Json.JsonException)
        {
            return default;
        }
    }

    private static BridgeMessageEnvelope ParseBridgeJsonElement(System.Text.Json.JsonElement root)
    {
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            return default;

        var msgType = ExtractStringFromElement(root, "type");
        var version = (int?)ExtractNumberFromElement(root, "v") ?? (string.Equals(msgType, "scp", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
        var hasPayload = root.TryGetProperty("payload", out var payload)
                         && payload.ValueKind == System.Text.Json.JsonValueKind.Object;

        var action = ExtractStringFromElement(root, "action")
                     ?? (hasPayload ? ExtractStringFromElement(payload, "action") : null);
        var title = (hasPayload ? ExtractStringFromElement(payload, "title") : null)
                    ?? ExtractStringFromElement(root, "title");
        var position = (hasPayload
                           ? ExtractNumberFromElement(payload, "position")
                             ?? ExtractNumberFromElement(payload, "currentTime")
                             ?? ExtractNumberFromElement(payload, "time")
                           : null)
                       ?? ExtractNumberFromElement(root, "position")
                       ?? ExtractNumberFromElement(root, "currentTime")
                       ?? ExtractNumberFromElement(root, "time");
        var duration = (hasPayload ? ExtractNumberFromElement(payload, "duration") : null)
                       ?? ExtractNumberFromElement(root, "duration");

        return new BridgeMessageEnvelope(msgType, version, action, position, duration, title);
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
            _resumeKaraokeAfterFreeze = false;
            PauseKaraokeMedia(resetPosition: true);
        }
    }

    private static string? ExtractStringFromElement(System.Text.Json.JsonElement element, string field)
    {
        if (!element.TryGetProperty(field, out var value)) return null;
        return value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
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
            var action = ParseKaraokeBridgeMessage(message).Action;
            if (string.Equals(action, "stop", StringComparison.OrdinalIgnoreCase))
            {
                _isKaraokePlaying = false;
                _resumeKaraokeAfterFreeze = false;
                PauseKaraokeMedia(resetPosition: true);
            }
            else if (string.Equals(action, "pause", StringComparison.OrdinalIgnoreCase))
            {
                _resumeKaraokeAfterFreeze = false;
                PauseKaraokeMedia();
            }
            else if (string.Equals(action, "play", StringComparison.OrdinalIgnoreCase))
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
            var core = KaraokeWebView.CoreWebView2;
            if (core is null) return;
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
        PauseKaraokeMedia();
        try { KaraokeWebView.CoreWebView2?.Stop(); } catch { /* ignore */ }
        _isKaraokeNavigating = false;
        _karaokeHiddenForOverlay = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        Helpers.WebView2Performance.TrimMemoryWorkingSet(KaraokeWebView.CoreWebView2, lowMemory: true);
        _isKaraokePlaying = false;
        ShowIdle();
    }

    public void SetImageStretchMode(Stretch stretch)
    {
        ImageFront.Stretch = stretch;
        ImageBack.Stretch = stretch;
    }

    public void SetSlideCaption(string? caption)
    {
        SlideCaptionOverlay.BeginAnimation(OpacityProperty, null);
        if (string.IsNullOrWhiteSpace(caption))
        {
            SlideCaptionOverlay.Opacity = 0;
            SlideCaptionOverlay.Visibility = Visibility.Collapsed;
            SlideCaptionText.Text = string.Empty;
            return;
        }

        SlideCaptionText.Text = caption.Trim();
        SlideCaptionOverlay.Opacity = 0;
        SlideCaptionOverlay.Visibility = Visibility.Visible;
        SlideCaptionOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
    }

    public void ShowKaraokeProgram(bool autoResumeMedia = false)
    {
        CancelPendingLocalMediaStart();
        ResetLocalMediaPipeline();
        StopImageTimer();
        _isImageActive = false;
        HideImages();
        SetSlideCaption(null);
        IdlePanel.Visibility = Visibility.Collapsed;
        _karaokeHiddenForOverlay = false;
        KaraokeWebView.Visibility = Visibility.Visible;
        try
        {
            if (KaraokeWebView.CoreWebView2 is { } core)
                core.IsMuted = _karaokeMuted;
        }
        catch { /* navigation in progress */ }
        if (autoResumeMedia)
            ResumeKaraokeMedia();
        RefreshProgramLayout();
    }

    public async Task<bool> PlayAsync(string filePath, double volume, bool loop, double startSeconds = 0)
    {
        var operationId = ++_localMediaOperationId;
        _pendingLocalMediaStart?.TrySetResult(false);
        await _localMediaStartGate.WaitAsync();
        try
        {
            if (operationId != _localMediaOperationId || _isFrozen)
                return false;
            var started = await PlayOwnedAsync(filePath, volume, loop, startSeconds);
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

    private async Task<bool> PlayOwnedAsync(string filePath, double volume, bool loop, double startSeconds = 0)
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

        PauseKaraokeMedia();
        _karaokeHiddenForOverlay = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        _isKaraokePlaying = false;
        IdlePanel.Visibility = Visibility.Collapsed;
        SetSlideCaption(null);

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

            if (startSeconds > 0.05)
            {
                var maxStart = Player.NaturalDuration.HasTimeSpan
                    ? Math.Max(0, Player.NaturalDuration.TimeSpan.TotalSeconds - 0.1)
                    : startSeconds;
                Player.Position = TimeSpan.FromSeconds(Math.Min(startSeconds, maxStart));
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
        // Hide WebView BEFORE clearing airspace overlays so overlays never flash a 1-frame WebView underneath.
        PauseKaraokeMedia();
        try { KaraokeWebView.CoreWebView2?.Stop(); } catch { /* ignore */ }
        _isKaraokeNavigating = false;
        _karaokeHiddenForOverlay = false;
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
        SetSlideCaption(null);
        _resumeMediaAfterFreeze = false;
        _resumeImageAfterFreeze = false;
        _resumeKaraokeAfterFreeze = false;
        ShowIdle();
    }

    private void PlayImage(string filePath)
    {
        bool wasKaraokeVisible = KaraokeWebView.Visibility == Visibility.Visible;
        PauseKaraokeMedia();
        _karaokeHiddenForOverlay = false;
        KaraokeWebView.Visibility = Visibility.Collapsed;
        if (wasKaraokeVisible)
            Helpers.WebView2Performance.TrimMemoryWorkingSet(KaraokeWebView.CoreWebView2, lowMemory: true);
        _isKaraokePlaying = false;
        IdlePanel.Visibility = Visibility.Collapsed;
        ResetLocalMediaPipeline();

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
        try { KaraokeWebView.Dispose(); } catch { }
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

    /// <summary>
    /// Reloads active WebView2 content so newly installed/toggled browser extensions
    /// (e.g. uBlock Origin Lite) inject rules and scriptlets immediately.
    /// </summary>
    public void ReloadActiveMediaForExtensions()
    {
        if (_isWindowClosed) return;
        try
        {
            if (KaraokeWebView.Visibility == Visibility.Visible && KaraokeWebView.CoreWebView2 is { } karaokeCore)
            {
                karaokeCore.Reload();
            }
        }
        catch { /* best effort */ }
    }
}
