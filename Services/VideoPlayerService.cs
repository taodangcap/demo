using System.Windows;
using System.Windows.Forms;
using ShowCuePlayer.Views;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShowCuePlayer.Models;

namespace ShowCuePlayer.Services;

public interface IVideoPlayerService
{
    /// <summary>True when the fullscreen output window is showing on a monitor.</summary>
    bool IsOutputArmed { get; }

    /// <summary>True when media is currently playing on the output.</summary>
    bool IsPlaying { get; }
    Guid? ActiveOwnerId { get; }
    LedOutputProfile ActiveLedProfile { get; }
    LedTestPattern? ActiveTestPattern { get; }
    long TestPatternVersion { get; }
    long SafeSceneVersion { get; }
    bool IsBlackout { get; }
    bool IsMuted { get; }
    bool IsStandby { get; }
    bool IsFrozen { get; }
    bool IsSafeScene { get; }
    bool IsEventBackdropActive { get; }
    bool IsCountdownActive { get; }
    bool IsMarqueeActive { get; }
    string ActiveMarqueeText { get; }
    bool ActiveMarqueeAtTop { get; }

    Screen? TargetScreen { get; }

    Task<bool> PrepareAsync(string filePath);
    Task<bool> PlayAsync(Guid ownerId, string filePath, double volume = 1.0, bool loop = false, double startSeconds = 0);
    void Pause();
    void Resume();
    bool Restart(Guid ownerId);
    void Stop(Guid ownerId);
    double GetPosition();
    double GetDuration();
    void Seek(double positionSeconds);

    /// <summary>Stop transport while preserving the current Program frame.</summary>
    void Stop();

    void SetVolume(double volume);
    void SetMasterVolume(double masterVolume);
    void SetMuted(bool enabled);
    void SetLoop(bool enabled);
    void SetImageStretchMode(System.Windows.Media.Stretch stretch);
    void SetSlideCaption(string? caption);
    void ShowKaraokeProgram(bool autoResumeMedia = false);
    void SetTargetScreen(Screen? screen, bool forceFullscreen = false);
    List<Screen> GetAvailableScreens();
    void ApplyLedProfile(LedOutputProfile profile);
    void ShowTestPattern(LedTestPattern pattern);
    void ClearTestPattern();
    void SetBlackout(bool enabled);
    void ShowStandby();
    void SetFreeze(bool enabled);
    bool ShowSafeScene(string? imagePath);
    void ClearSafeScene();
    bool SetEventBackdrop(bool enabled, string? imagePath = null);
    void StartCountdown(int totalSeconds, string? title = null);
    void StopCountdown();
    void SetMarquee(string? text, bool atTop = false);
    void ApplyStagePreferences(string? backdropStretchMode, string? marqueeSpeed, string? marqueeSize);
    Task<bool> FadeProgramMaskAsync(bool toBlack, double durationSeconds);
    void ClearProgramTransitionMask();
    void CancelPendingProgramStart();

    /// <summary>
    /// Arm = fullscreen black window on output monitor (safe for live).
    /// Disarm = close output window completely.
    /// </summary>
    void SetOutputEnabled(bool enabled);
    void EnsureOutputArmed();

    bool IsWindowedOutput { get; }
    bool IsPreviewOnlyOutput { get; }
    /// <summary>Keep the Program window alive offscreen so the control monitor can preview it.</summary>
    void SetPreviewOnlyOutput();
    void SetWindowedOutput(bool windowed, Screen? screen = null);
    void CaptureOutputScreenshot();

    event EventHandler<Guid>? MediaEnded;
    event EventHandler? WindowCreated;
    event EventHandler? OutputStateChanged;

    VideoWindow? OutputWindow { get; }
}

public sealed class VideoPlayerService : IVideoPlayerService
{
    private VideoWindow? _videoWindow;
    private Screen? _targetScreen;
    private double _masterVolume = 1.0;
    private double _currentVolume = 1.0;
    private bool _isOutputArmed;
    private bool _isPreviewOnlyOutput;
    private bool _isPlaying;
    private bool _isLooping;
    private Guid? _activeOwnerId;
    private LedOutputProfile _activeLedProfile = LedOutputProfile.CreatePresets()[0].Clone();
    private LedTestPattern? _activeTestPattern;
    private long _testPatternVersion;
    private long _safeSceneVersion;
    private long _playOperationId;
    private bool _isBlackout;
    private bool _isMuted;
    private bool _isStandby;
    private bool _isFrozen;
    private bool _isSafeScene;
    private bool _isEventBackdropActive;
    private string? _eventBackdropImagePath;
    private bool _isCountdownActive;
    private string _activeMarqueeText = string.Empty;
    private bool _activeMarqueeAtTop;
    private string _backdropStretchMode = "Uniform";
    private string _marqueeSpeed = "normal";
    private string _marqueeSize = "medium";
    private readonly Dictionary<string, PreparedMediaSignature> _preparedMedia = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct PreparedMediaSignature(long Length, long LastWriteTimeUtcTicks);

    private bool _isWindowedOutput;
    private bool _forceFullscreen;
    private System.Windows.Media.Stretch _imageStretchMode = System.Windows.Media.Stretch.Uniform;

    public bool IsOutputArmed => _isOutputArmed;
    public bool IsWindowedOutput => _isWindowedOutput;
    public bool IsPreviewOnlyOutput => _isPreviewOnlyOutput;
    public bool IsPlaying => _isPlaying;
    public Guid? ActiveOwnerId => _activeOwnerId;
    public LedOutputProfile ActiveLedProfile => _activeLedProfile.Clone();
    public LedTestPattern? ActiveTestPattern => _activeTestPattern;
    public long TestPatternVersion => _testPatternVersion;
    public long SafeSceneVersion => _safeSceneVersion;
    public bool IsBlackout => _isBlackout;
    public bool IsMuted => _isMuted;
    public bool IsStandby => _isStandby;
    public bool IsFrozen => _isFrozen;
    public bool IsSafeScene => _isSafeScene;
    public bool IsEventBackdropActive => _isEventBackdropActive;
    public bool IsCountdownActive => _isCountdownActive;
    public bool IsMarqueeActive => !string.IsNullOrWhiteSpace(_activeMarqueeText);
    public string ActiveMarqueeText => _activeMarqueeText;
    public bool ActiveMarqueeAtTop => _activeMarqueeAtTop;
    public Screen? TargetScreen => _targetScreen;
    public VideoWindow? OutputWindow => _videoWindow;

    public event EventHandler<Guid>? MediaEnded;
    public event EventHandler? WindowCreated;
    public event EventHandler? OutputStateChanged;

    public List<Screen> GetAvailableScreens() => Screen.AllScreens.ToList();

    public async Task<bool> PrepareAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !TryGetMediaSignature(filePath, out var signature))
            return false;
        lock (_preparedMedia)
        {
            if (_preparedMedia.TryGetValue(filePath, out var cached) && cached == signature)
                return true;
            _preparedMedia.Remove(filePath);
        }

        bool ready;
        if (MetadataService.IsImageFormat(filePath))
        {
            ready = await Task.Run(() =>
            {
                try
                {
                    var frame = BitmapFrame.Create(
                        new Uri(filePath, UriKind.Absolute),
                        BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.OnLoad);
                    return frame.PixelWidth > 0 && frame.PixelHeight > 0;
                }
                catch { return false; }
            });
        }
        else
        {
            ready = await RunOnUiAsync(() => ProbeVideoAsync(filePath));
        }

        if (ready && TryGetMediaSignature(filePath, out var verifiedSignature) && verifiedSignature == signature)
        {
            lock (_preparedMedia)
                _preparedMedia[filePath] = signature;
        }
        return ready;
    }

    private static bool TryGetMediaSignature(string filePath, out PreparedMediaSignature signature)
    {
        try
        {
            var info = new System.IO.FileInfo(filePath);
            if (!info.Exists)
            {
                signature = default;
                return false;
            }

            signature = new PreparedMediaSignature(info.Length, info.LastWriteTimeUtc.Ticks);
            return true;
        }
        catch
        {
            signature = default;
            return false;
        }
    }

    public void SetTargetScreen(Screen? screen, bool forceFullscreen = false)
    {
        _isPreviewOnlyOutput = false;
        _targetScreen = screen;
        _isWindowedOutput = false;
        _forceFullscreen = forceFullscreen;
        if (_videoWindow != null && _videoWindow.IsLoaded && _isOutputArmed)
        {
            RunOnUi(() =>
            {
                var target = _targetScreen ?? GetPrimaryScreen();
                PlaceOnScreen(_videoWindow, target, showInTaskbar: false, forceFullscreen: _forceFullscreen);
            });
        }
        RaiseState();
    }

    public void SetWindowedOutput(bool windowed, Screen? screen = null)
    {
        _isPreviewOnlyOutput = false;
        _isWindowedOutput = windowed;
        _forceFullscreen = false;
        if (windowed)
            _targetScreen = screen ?? _targetScreen ?? GetPrimaryScreen();
        else if (screen is not null)
            _targetScreen = screen;

        if (_videoWindow != null && _videoWindow.IsLoaded && _isOutputArmed)
        {
            if (windowed)
                RunOnUi(() => PlaceWindowedOnScreen(_videoWindow, _targetScreen ?? GetPrimaryScreen(), activate: true));
            else
            {
                var target = _targetScreen ?? GetPrimaryScreen();
                RunOnUi(() => PlaceOnScreen(_videoWindow, target, showInTaskbar: false, forceFullscreen: _forceFullscreen));
            }
        }
        RaiseState();
    }

    public void SetPreviewOnlyOutput()
    {
        _isPreviewOnlyOutput = true;
        _isWindowedOutput = false;
        _forceFullscreen = false;
        if (_videoWindow is { IsLoaded: true } && _isOutputArmed)
            RunOnUi(() => PlaceOffScreen(_videoWindow));
        RaiseState();
    }

    public void CaptureOutputScreenshot()
    {
        RunOnUi(() =>
        {
            if (_videoWindow == null || !_isOutputArmed)
            {
                System.Windows.MessageBox.Show("Output chưa được bật (Armed).", "Thông báo", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            try
            {
                using var bmp = CaptureOutputBitmap(_videoWindow);
                if (bmp is null)
                {
                    System.Windows.MessageBox.Show("Không chụp được khung hình Program hiện tại.", "Lỗi", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    return;
                }

                string picturesPath = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                if (!System.IO.Directory.Exists(picturesPath))
                    System.IO.Directory.CreateDirectory(picturesPath);

                string filePath = System.IO.Path.Combine(picturesPath, $"Program_Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                bmp.Save(filePath, System.Drawing.Imaging.ImageFormat.Png);

                System.Windows.MessageBox.Show($"Đã chụp màn hình chương trình và lưu vào:\n{filePath}", "Chụp màn hình", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Lỗi chụp màn hình: {ex.Message}", "Lỗi", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
        });
    }

    private System.Drawing.Bitmap? CaptureOutputBitmap(VideoWindow window)
    {
        // Offscreen preview-only windows sit at (-20000, -20000), so CopyFromScreen would return black.
        if (_isPreviewOnlyOutput)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && GetClientRect(hwnd, out var rc))
            {
                int w = Math.Max(1, rc.Right - rc.Left);
                int h = Math.Max(1, rc.Bottom - rc.Top);
                var offscreenBmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = System.Drawing.Graphics.FromImage(offscreenBmp))
                {
                    var hdc = g.GetHdc();
                    try
                    {
                        if (PrintWindow(hwnd, hdc, PW_CLIENTONLY | PW_RENDERFULLCONTENT))
                            return offscreenBmp;
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }
                offscreenBmp.Dispose();
            }
        }

        int left, top, width, height;
        if (!_isWindowedOutput && !_isPreviewOnlyOutput && _targetScreen != null)
        {
            var bounds = _targetScreen.Bounds;
            left = bounds.Left;
            top = bounds.Top;
            width = bounds.Width;
            height = bounds.Height;
        }
        else
        {
            var topLeft = window.PointToScreen(new System.Windows.Point(0, 0));
            var bottomRight = window.PointToScreen(
                new System.Windows.Point(window.ActualWidth, window.ActualHeight));
            left = (int)Math.Round(topLeft.X);
            top = (int)Math.Round(topLeft.Y);
            width = Math.Max(1, (int)Math.Round(bottomRight.X - topLeft.X));
            height = Math.Max(1, (int)Math.Round(bottomRight.Y - topLeft.Y));
        }

        var bmp = new System.Drawing.Bitmap(width, height);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(left, top, 0, 0, new System.Drawing.Size(width, height));
        return bmp;
    }

    public void ApplyLedProfile(LedOutputProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _activeLedProfile = profile.Clone();
        RunOnUi(() => _videoWindow?.ApplyLedProfile(_activeLedProfile));
        RaiseState();
    }

    public void ShowTestPattern(LedTestPattern pattern)
    {
        RunOnUi(() =>
        {
            if (!_isOutputArmed) ArmOutput();
            _playOperationId++;
            _isFrozen = false;
            _testPatternVersion++;
            _activeTestPattern = pattern;
            _isPlaying = false;
            _activeOwnerId = null;
            _isStandby = false;
            _safeSceneVersion++;
            _isSafeScene = false;
            _isEventBackdropActive = false;
            _videoWindow?.ShowTestPattern(pattern);
            RaiseState();
        });
    }

    public void ClearTestPattern()
    {
        _testPatternVersion++;
        _activeTestPattern = null;
        RunOnUi(() =>
        {
            _videoWindow?.ClearTestPattern();
            RaiseState();
        });
    }

    public void SetBlackout(bool enabled)
    {
        RunOnUi(() =>
        {
            if (enabled && !_isOutputArmed) ArmOutput();
            _isBlackout = enabled;
            _videoWindow?.SetBlackout(enabled);
            RaiseState();
        });
    }

    public void ShowStandby()
    {
        RunOnUi(() =>
        {
            if (!_isOutputArmed) ArmOutput();
            _playOperationId++;
            _testPatternVersion++;
            _activeTestPattern = null;
            _isBlackout = false;
            _isFrozen = false;
            _safeSceneVersion++;
            _isSafeScene = false;
            _isEventBackdropActive = false;
            _videoWindow?.ShowStandby();
            _isPlaying = false;
            _activeOwnerId = null;
            _isStandby = true;
            RaiseState();
        });
    }

    public void SetFreeze(bool enabled)
    {
        RunOnUi(() =>
        {
            if (enabled && !_isOutputArmed) ArmOutput();
            if (enabled) _playOperationId++;
            _isFrozen = enabled;
            _videoWindow?.SetFreeze(enabled);
            RaiseState();
        });
    }

    public bool ShowSafeScene(string? imagePath)
    {
        bool shown = false;
        RunOnUi(() =>
        {
            if (!_isOutputArmed) ArmOutput();
            _playOperationId++;
            _testPatternVersion++;
            _activeTestPattern = null;
            _isFrozen = false;
            _isPlaying = false;
            _activeOwnerId = null;
            _isStandby = false;
            shown = _videoWindow?.ShowSafeScene(imagePath) == true;
            _safeSceneVersion++;
            _isSafeScene = shown;
            _isEventBackdropActive = false;
            RaiseState();
        });
        return shown;
    }

    public void ClearSafeScene()
    {
        if (!_isSafeScene && !_isEventBackdropActive) return;
        RunOnUi(() =>
        {
            _videoWindow?.ClearSafeScene();
            _safeSceneVersion++;
            _isSafeScene = false;
            _isEventBackdropActive = false;
            RaiseState();
        });
    }

    public bool SetEventBackdrop(bool enabled, string? imagePath = null)
    {
        bool ok = false;
        RunOnUi(() =>
        {
            if (enabled && !_isOutputArmed) ArmOutput();
            _eventBackdropImagePath = imagePath;
            ok = _videoWindow?.SetEventBackdrop(enabled, imagePath) ?? !enabled;
            _isEventBackdropActive = enabled && ok;
            _safeSceneVersion++;
            RaiseState();
        });
        return ok;
    }

    public void StartCountdown(int totalSeconds, string? title = null)
    {
        RunOnUi(() =>
        {
            if (!_isOutputArmed) ArmOutput();
            _videoWindow?.StartCountdown(totalSeconds, title);
            _isCountdownActive = _videoWindow?.IsCountdownActive == true;
            RaiseState();
        });
    }

    public void StopCountdown()
    {
        RunOnUi(() =>
        {
            _videoWindow?.StopCountdown();
            _isCountdownActive = false;
            RaiseState();
        });
    }

    public void SetMarquee(string? text, bool atTop = false)
    {
        RunOnUi(() =>
        {
            _activeMarqueeText = text?.Trim() ?? string.Empty;
            _activeMarqueeAtTop = atTop;
            if (!string.IsNullOrWhiteSpace(_activeMarqueeText) && !_isOutputArmed)
                ArmOutput();
            _videoWindow?.SetMarquee(_activeMarqueeText, _activeMarqueeAtTop);
            RaiseState();
        });
    }

    public void ApplyStagePreferences(string? backdropStretchMode, string? marqueeSpeed, string? marqueeSize)
    {
        _backdropStretchMode = string.Equals(backdropStretchMode, "UniformToFill", StringComparison.OrdinalIgnoreCase)
            ? "UniformToFill"
            : "Uniform";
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
        RunOnUi(() => _videoWindow?.ApplyStagePreferences(_backdropStretchMode, _marqueeSpeed, _marqueeSize));
    }

    public async Task<bool> FadeProgramMaskAsync(bool toBlack, double durationSeconds)
    {
        if (_isFrozen)
            return false;
        try
        {
            return await RunOnUiAsync(async () =>
            {
                if (_videoWindow is null) return false;
                var fade = _videoWindow.FadeTransitionMaskAsync(toBlack ? 1 : 0, durationSeconds);
                var timeout = Task.Delay(TimeSpan.FromSeconds(Math.Max(1, durationSeconds + 0.75)));
                var completed = await Task.WhenAny(fade, timeout);
                return ReferenceEquals(completed, fade);
            });
        }
        catch
        {
            RunOnUi(() => _videoWindow?.ClearTransitionMask());
            return false;
        }
    }

    public void ClearProgramTransitionMask()
        => RunOnUi(() => _videoWindow?.ClearTransitionMask());

    public void CancelPendingProgramStart()
    {
        _playOperationId++;
        RunOnUi(() => _videoWindow?.CancelPendingProgramStart());
    }

    public void EnsureOutputArmed()
    {
        if (!_isOutputArmed || _videoWindow is not { IsLoaded: true })
        {
            RunOnUi(() => ArmOutput());
        }
    }

    public void SetOutputEnabled(bool enabled)
    {
        RunOnUi(() =>
        {
            if (enabled)
            {
                _isPreviewOnlyOutput = false;
                _isOutputArmed = true;
                ArmOutput();
            }
            else
            {
                var mainVm = System.Windows.Application.Current.MainWindow?.DataContext as ViewModels.MainViewModel;
                bool keepArmedOffscreen = mainVm?.IsKaraokeOutputOn == true;
                if (keepArmedOffscreen)
                {
                    _isOutputArmed = true;
                    if (_videoWindow != null)
                    {
                        PlaceOffScreen(_videoWindow);
                    }
                    _isPlaying = false;
                    RaiseState();
                }
                else
                {
                    DisarmOutput();
                }
            }
        });
    }

    public async Task<bool> PlayAsync(Guid ownerId, string filePath, double volume = 1.0, bool loop = false, double startSeconds = 0)
    {
        return await RunOnUiAsync(async () =>
        {
            if (_isFrozen) return false;

            // Auto-arm so first video cue always hits the output monitor
            if (!_isOutputArmed)
                ArmOutput();

            EnsureWindowCreated();
            _currentVolume = volume;
            _isLooping = loop;
            var playOperationId = ++_playOperationId;
            var testPatternVersion = _testPatternVersion;
            var safeSceneVersion = _safeSceneVersion;
            var started = await _videoWindow!.PlayAsync(filePath, GetEffectiveVolume(), loop, startSeconds);
            if (!started || _isFrozen || playOperationId != _playOperationId)
            {
                if (playOperationId == _playOperationId)
                {
                    _isPlaying = false;
                    _activeOwnerId = null;
                    RaiseState();
                }
                return false;
            }
            if (_activeTestPattern is not null && _testPatternVersion == testPatternVersion)
            {
                _videoWindow.ClearTestPattern();
                _testPatternVersion++;
                _activeTestPattern = null;
            }
            if (_isSafeScene && _safeSceneVersion == safeSceneVersion)
            {
                _videoWindow.ClearSafeScene();
                _safeSceneVersion++;
                _isSafeScene = false;
            }
            _activeOwnerId = ownerId;
            _isPlaying = true;
            _isStandby = false;
            _isSafeScene = false;
            RaiseState();
            return true;
        });
    }

    public void Stop(Guid ownerId)
    {
        if (_activeOwnerId != ownerId) return;
        RunOnUi(() => _videoWindow?.Pause());
        _isPlaying = false;
        _activeOwnerId = null;
        RaiseState();
    }

    public double GetPosition() => _videoWindow?.GetPosition() ?? 0;
    public double GetDuration() => _videoWindow?.GetDuration() ?? 0;
    public void Seek(double positionSeconds) => RunOnUi(() => _videoWindow?.Seek(positionSeconds));

    public void Pause()
    {
        RunOnUi(() =>
        {
            _videoWindow?.Pause();
            if (_isPlaying)
            {
                _isPlaying = false;
                RaiseState();
            }
        });
    }

    public void Resume()
    {
        RunOnUi(() =>
        {
            if (_videoWindow == null) return;
            _videoWindow.Resume();
            _isPlaying = true;
            RaiseState();
        });
    }

    public bool Restart(Guid ownerId)
    {
        if (_activeOwnerId != ownerId || _videoWindow is null) return false;
        bool restarted = false;
        RunOnUi(() => restarted = _videoWindow?.RestartProgram() == true);
        if (restarted)
        {
            _isPlaying = true;
            RaiseState();
        }
        return restarted;
    }

    public void Stop()
    {
        RunOnUi(() => _videoWindow?.Pause());
        _isPlaying = false;
        _activeOwnerId = null;
        RaiseState();
    }

    public void SetVolume(double volume)
    {
        _currentVolume = volume;
        RunOnUi(() =>
        {
            if (_videoWindow != null)
                _videoWindow.Volume = GetEffectiveVolume();
        });
    }

    public void SetMasterVolume(double masterVolume)
    {
        _masterVolume = masterVolume;
        RunOnUi(() =>
        {
            if (_videoWindow != null)
                _videoWindow.Volume = GetEffectiveVolume();
        });
    }

    public void SetMuted(bool enabled)
    {
        _isMuted = enabled;
        RunOnUi(() =>
        {
            if (_videoWindow != null)
                _videoWindow.Volume = GetEffectiveVolume();
        });
        RaiseState();
    }

    public void SetLoop(bool enabled)
    {
        _isLooping = enabled;
        RunOnUi(() => _videoWindow?.SetLoop(enabled));
    }

    public void SetImageStretchMode(System.Windows.Media.Stretch stretch)
    {
        _imageStretchMode = stretch;
        RunOnUi(() => _videoWindow?.SetImageStretchMode(stretch));
    }

    public void SetSlideCaption(string? caption)
        => RunOnUi(() => _videoWindow?.SetSlideCaption(caption));

    public void ShowKaraokeProgram(bool autoResumeMedia = false)
    {
        _playOperationId++;
        _isPlaying = false;
        _activeOwnerId = null;
        _isStandby = false;
        RunOnUi(() => _videoWindow?.ShowKaraokeProgram(autoResumeMedia));
        RaiseState();
    }

    private double GetEffectiveVolume()
        => _isMuted ? 0 : Math.Clamp(_currentVolume * _masterVolume, 0, 1);

    // ─── Internals ────────────────────────────────────────────────

    private void ArmOutput()
    {
        EnsureWindowCreated();
        
        var mainVm = System.Windows.Application.Current.MainWindow?.DataContext as ViewModels.MainViewModel;
        if (_isPreviewOnlyOutput || (!_isWindowedOutput && !_forceFullscreen && mainVm != null && !mainVm.IsVideoOutputEnabled))
        {
            PlaceOffScreen(_videoWindow!);
        }
        else
        {
            if (_isWindowedOutput)
                PlaceWindowedOnScreen(_videoWindow!, _targetScreen ?? GetPrimaryScreen(), activate: true);
            else
            {
                var target = _targetScreen ?? GetPrimaryScreen();
                PlaceOnScreen(_videoWindow!, target, showInTaskbar: false, forceFullscreen: _forceFullscreen);
            }
        }

        _videoWindow!.ShowStandby();
        _videoWindow.Show();
        if (_isWindowedOutput)
            _videoWindow.Activate();
        else
            // Keep keyboard focus on control window
            System.Windows.Application.Current.MainWindow?.Activate();

        _isOutputArmed = true;
        _isPlaying = false;
        _isStandby = true;
        RaiseState();
    }

    private void DisarmOutput()
    {
        if (_videoWindow != null)
        {
            _videoWindow.Stop();
            _videoWindow.AllowClose = true;
            _videoWindow.Close();
            _videoWindow = null;
        }
        ResetClosedOutputState();
        RaiseState();
    }

    private void EnsureWindowCreated()
    {
        if (_videoWindow != null && _videoWindow.IsLoaded) return;

        _videoWindow = new VideoWindow();
        _videoWindow.ApplyLedProfile(_activeLedProfile);
        _videoWindow.ApplyStagePreferences(_backdropStretchMode, _marqueeSpeed, _marqueeSize);
        _videoWindow.SetImageStretchMode(_imageStretchMode);
        if (_activeTestPattern is LedTestPattern pattern)
            _videoWindow.ShowTestPattern(pattern);
        if (_isEventBackdropActive)
            _videoWindow.SetEventBackdrop(true, _eventBackdropImagePath);
        if (!string.IsNullOrWhiteSpace(_activeMarqueeText))
            _videoWindow.SetMarquee(_activeMarqueeText, _activeMarqueeAtTop);
        _videoWindow.SetBlackout(_isBlackout);
        _videoWindow.SetFreeze(_isFrozen);
        _videoWindow.CountdownStateChanged += (_, _) =>
        {
            _isCountdownActive = _videoWindow?.IsCountdownActive == true;
            RaiseState();
        };
        _videoWindow.EscapeRequested += (_, _) =>
        {
            // Keep active Karaoke session & audio alive when escaping fullscreen (even during Backdrop/Blackout/Countdown overlays).
            if (_videoWindow?.IsKaraokeSessionActive == true)
                SetPreviewOnlyOutput();
            else
                DisarmOutput();
        };
        _videoWindow.Closed += (_, _) =>
        {
            _videoWindow = null;
            ResetClosedOutputState();
            RaiseState();
        };
        _videoWindow.Player.MediaEnded += (_, _) =>
        {
            // Loop is restarted inside VideoWindow — do not treat as end
            if (_isLooping) return;
            _isPlaying = false;
            var owner = _activeOwnerId;
            _activeOwnerId = null;
            RaiseState();
            if (owner is Guid endedOwner)
                MediaEnded?.Invoke(this, endedOwner);
        };
        _videoWindow.ImageEnded += (_, _) =>
        {
            if (_isLooping) return;
            _isPlaying = false;
            var owner = _activeOwnerId;
            _activeOwnerId = null;
            RaiseState();
            if (owner is Guid endedOwner)
                MediaEnded?.Invoke(this, endedOwner);
        };

        if (_isPreviewOnlyOutput)
            PlaceOffScreen(_videoWindow);
        else if (_isWindowedOutput)
            PlaceWindowedOnScreen(_videoWindow, _targetScreen ?? GetPrimaryScreen());
        else if (_targetScreen != null)
            PlaceOnScreen(_videoWindow, _targetScreen, showInTaskbar: false, forceFullscreen: _forceFullscreen);

        WindowCreated?.Invoke(this, EventArgs.Empty);
    }

    private void ResetClosedOutputState()
    {
        _isOutputArmed = false;
        _isPreviewOnlyOutput = false;
        _isWindowedOutput = false;
        _isPlaying = false;
        _activeOwnerId = null;
        _playOperationId++;
        _testPatternVersion++;
        _safeSceneVersion++;
        _activeTestPattern = null;
        _isBlackout = false;
        _isStandby = false;
        _isFrozen = false;
        _isSafeScene = false;
        _isEventBackdropActive = false;
        _isCountdownActive = false;
    }

    /// <summary>
    /// Place window on a specific monitor using explicit bounds.
    /// Avoid WindowState.Maximized — it can jump to primary on multi-DPI setups.
    /// </summary>
    /// <param name="showInTaskbar">
    /// Video output thường ẩn taskbar để ứng dụng chỉ có một biểu tượng.
    /// </param>
    public static void PlaceOnScreen(Window window, Screen screen, bool showInTaskbar = true, bool forceFullscreen = false)
    {
        if (window == null || screen == null)
            return; // Prevent null reference exception

        try
        {
            var bounds = screen.Bounds;
            if (!forceFullscreen && screen.Primary && window is VideoWindow)
            {
                PlaceWindowedOnScreen(window, screen, activate: false);
                return;
            }

            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            window.ShowInTaskbar = showInTaskbar;
            window.Topmost = true;
            // VideoWindow (USB + karaoke OUTPUT): activate 1 lần để WebView/MediaElement không bị background-throttle
            window.ShowActivated = window is VideoWindow;
            window.WindowState = WindowState.Normal;
            // Giảm jank compose: làm tròn pixel, không blur
            System.Windows.Media.RenderOptions.SetBitmapScalingMode(window, System.Windows.Media.BitmapScalingMode.NearestNeighbor);
            window.UseLayoutRounding = true;
            window.SnapsToDevicePixels = true;

            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            ClearOffscreenToolWindowStyles(hwnd, showInTaskbar: showInTaskbar);
            ApplyDpiAwareMonitorBounds(
                window,
                hwnd,
                HWND_TOPMOST,
                bounds,
                SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_FRAMECHANGED);
            // Force redraw after move — WebView đôi khi kẹt 1 frame đen
            try { window.InvalidateVisual(); } catch { /* ignore */ }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"PlaceOnScreen error: {ex.Message}");
        }
    }

    public static void PlaceWindowedOnScreen(
        Window window,
        Screen screen,
        int preferredWidth = 960,
        int preferredHeight = 540,
        bool activate = true)
    {
        if (window == null || screen == null)
            return;

        try
        {
            window.WindowState = WindowState.Normal;
            window.Topmost = false;
            window.WindowStyle = WindowStyle.SingleBorderWindow;
            window.ResizeMode = ResizeMode.CanResize;
            window.ShowInTaskbar = true;
            window.ShowActivated = activate;

            var hwnd = new WindowInteropHelper(window).EnsureHandle();
            ClearOffscreenToolWindowStyles(hwnd, showInTaskbar: true);

            var area = screen.WorkingArea;
            // Move onto the target monitor first so GetDpi(window) reflects target monitor DPI on mixed-DPI systems.
            SetWindowPos(
                hwnd,
                HWND_TOP,
                area.Left,
                area.Top,
                0,
                0,
                SWP_NOSIZE | (activate ? 0u : SWP_NOACTIVATE));

            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
            double scaleX = Math.Max(0.5, dpi.DpiScaleX);
            double scaleY = Math.Max(0.5, dpi.DpiScaleY);
            int width = Math.Min((int)Math.Round(preferredWidth * scaleX), (int)(area.Width * 0.8));
            int height = Math.Min((int)Math.Round(preferredHeight * scaleY), (int)(area.Height * 0.8));
            int left = area.Left + (area.Width - width) / 2;
            int top = area.Top + (area.Height - height) / 2;

            ClearOffscreenToolWindowStyles(hwnd, showInTaskbar: true);
            ApplyDpiAwareMonitorBounds(
                window,
                hwnd,
                HWND_TOP,
                new System.Drawing.Rectangle(left, top, width, height),
                (activate ? 0u : SWP_NOACTIVATE) | SWP_SHOWWINDOW | SWP_FRAMECHANGED);

            if (window.IsLoaded)
            {
                if (!window.IsVisible)
                    window.Show();
                if (activate)
                    window.Activate();
            }

            try { window.InvalidateVisual(); } catch { /* ignore */ }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"PlaceWindowedOnScreen error: {ex.Message}");
        }
    }

    public static void PlaceOffScreen(Window window)
    {
        window.WindowStyle = WindowStyle.None;
        window.ResizeMode = ResizeMode.NoResize;
        window.ShowInTaskbar = false;
        window.Topmost = false;
        window.WindowState = WindowState.Normal;

        // Use a standard screen size to prevent WebView2 / layout distortion (in physical pixels + DIPs)
        var targetScreen = Screen.AllScreens.Length > 1 ? Screen.AllScreens[1] : GetPrimaryScreen();
        var bounds = targetScreen.Bounds;
        var widthPx = bounds.Width > 0 ? bounds.Width : 1920;
        var heightPx = bounds.Height > 0 ? bounds.Height : 1080;
        var allBounds = Screen.AllScreens.Select(s => s.Bounds).ToArray();
        var anchor = ComputeOffscreenAnchorBounds(allBounds, widthPx, heightPx);

        // Keep 1x1px anchored on a display edge behind all windows/taskbar (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)
        // so DWM keeps active 60fps surface composition alive instead of starving/blacking out -20000,-20000 windows.
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        if (hwnd != IntPtr.Zero)
        {
            ApplyOffscreenToolWindowStyles(hwnd);
            ApplyDpiAwareMonitorBounds(
                window,
                hwnd,
                HWND_BOTTOM,
                new System.Drawing.Rectangle(anchor.Left, anchor.Top, widthPx, heightPx),
                SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
    }

    private static void ApplyDpiAwareMonitorBounds(
        Window window,
        IntPtr hwnd,
        IntPtr zOrderInsertAfter,
        System.Drawing.Rectangle boundsPx,
        uint finalFlags)
    {
        // Anchor onto target monitor first so GetDpi(window) matches target monitor DPI on mixed-DPI displays.
        SetWindowPos(
            hwnd,
            zOrderInsertAfter,
            boundsPx.Left,
            boundsPx.Top,
            0,
            0,
            SWP_NOSIZE | SWP_NOACTIVATE);

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(window);
        double scaleX = Math.Max(0.5, dpi.DpiScaleX);
        double scaleY = Math.Max(0.5, dpi.DpiScaleY);
        window.Left = boundsPx.Left / scaleX;
        window.Top = boundsPx.Top / scaleY;
        window.Width = boundsPx.Width / scaleX;
        window.Height = boundsPx.Height / scaleY;

        SetWindowPos(
            hwnd,
            zOrderInsertAfter,
            boundsPx.Left,
            boundsPx.Top,
            boundsPx.Width,
            boundsPx.Height,
            finalFlags);

        try { window.UpdateLayout(); } catch { /* ignore */ }
        if (window is VideoWindow videoWindow)
            videoWindow.RefreshProgramLayout();
    }

    internal static System.Drawing.Rectangle ComputeOffscreenAnchorBounds(
        IReadOnlyList<System.Drawing.Rectangle> screens,
        int widthPx,
        int heightPx)
    {
        widthPx = Math.Max(320, widthPx);
        heightPx = Math.Max(240, heightPx);
        if (screens == null || screens.Count == 0)
            return new System.Drawing.Rectangle(1919, 1079, widthPx, heightPx);

        System.Drawing.Rectangle? bestRect = null;
        long bestOverlapArea = long.MaxValue;

        foreach (var s in screens)
        {
            var candidates = new[]
            {
                new System.Drawing.Rectangle(s.Right - 1, s.Bottom - 1, widthPx, heightPx),
                new System.Drawing.Rectangle(s.Left - widthPx + 1, s.Bottom - 1, widthPx, heightPx),
                new System.Drawing.Rectangle(s.Right - 1, s.Top - heightPx + 1, widthPx, heightPx),
                new System.Drawing.Rectangle(s.Left - widthPx + 1, s.Top - heightPx + 1, widthPx, heightPx)
            };

            foreach (var cand in candidates)
            {
                long totalOverlap = 0;
                foreach (var other in screens)
                {
                    var inter = System.Drawing.Rectangle.Intersect(cand, other);
                    if (!inter.IsEmpty)
                        totalOverlap += (long)inter.Width * inter.Height;
                }

                if (totalOverlap >= 1 && totalOverlap < bestOverlapArea)
                {
                    bestOverlapArea = totalOverlap;
                    bestRect = cand;
                    if (totalOverlap == 1)
                        return cand;
                }
            }
        }

        if (bestRect.HasValue)
            return bestRect.Value;

        var primary = screens[0];
        return new System.Drawing.Rectangle(primary.Right - 1, primary.Bottom - 1, widthPx, heightPx);
    }

    private static void ApplyOffscreenToolWindowStyles(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var exStyle = GetWindowLongPtrCompat(hwnd).ToInt64();
        var updated = (exStyle & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE;
        if (updated != exStyle)
            SetWindowLongPtrCompat(hwnd, new IntPtr(updated));
    }

    private static void ClearOffscreenToolWindowStyles(IntPtr hwnd, bool showInTaskbar = false)
    {
        if (hwnd == IntPtr.Zero) return;
        var exStyle = GetWindowLongPtrCompat(hwnd).ToInt64();
        var updated = exStyle & ~(WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
        updated = showInTaskbar ? (updated | WS_EX_APPWINDOW) : (updated & ~WS_EX_APPWINDOW);
        if (updated != exStyle)
            SetWindowLongPtrCompat(hwnd, new IntPtr(updated));
    }

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x00000020L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint PW_CLIENTONLY = 0x00000001;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    private static IntPtr GetWindowLongPtrCompat(IntPtr hwnd)
        => IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE) : new IntPtr(GetWindowLong32(hwnd, GWL_EXSTYLE));

    private static IntPtr SetWindowLongPtrCompat(IntPtr hwnd, IntPtr newStyle)
        => IntPtr.Size == 8
            ? SetWindowLongPtr64(hwnd, GWL_EXSTYLE, newStyle)
            : new IntPtr(SetWindowLong32(hwnd, GWL_EXSTYLE, newStyle.ToInt32()));

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    internal static void EnsureChildHwndPixelSize(IntPtr childHwnd, int targetWidthPx, int targetHeightPx)
    {
        if (childHwnd == IntPtr.Zero || targetWidthPx < 2 || targetHeightPx < 2)
            return;

        try
        {
            if (!GetClientRect(childHwnd, out var rc))
                return;

            int currentW = rc.Right - rc.Left;
            int currentH = rc.Bottom - rc.Top;
            if (Math.Abs(currentW - targetWidthPx) <= 2 && Math.Abs(currentH - targetHeightPx) <= 2)
                return;

            const uint swpNoSizeMove = 0x0002; // SWP_NOMOVE
            const uint swpNoZOrder = 0x0004;   // SWP_NOZORDER
            SetWindowPos(
                childHwnd,
                IntPtr.Zero,
                0,
                0,
                targetWidthPx,
                targetHeightPx,
                swpNoSizeMove | swpNoZOrder | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch { /* ignore native HWND sync failures during teardown */ }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    private static Screen GetPrimaryScreen()
        => Screen.PrimaryScreen ?? Screen.AllScreens.First();

    private void RaiseState() => OutputStateChanged?.Invoke(this, EventArgs.Empty);

    private static async Task<bool> ProbeVideoAsync(string filePath)
    {
        var player = new MediaPlayer { Volume = 0 };
        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler onOpened = (_, _) => opened.TrySetResult(true);
        EventHandler<ExceptionEventArgs> onFailed = (_, _) => opened.TrySetResult(false);
        player.MediaOpened += onOpened;
        player.MediaFailed += onFailed;

        try
        {
            player.Open(new Uri(filePath, UriKind.Absolute));
            var completed = await Task.WhenAny(opened.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            return ReferenceEquals(completed, opened.Task) && await opened.Task;
        }
        catch
        {
            return false;
        }
        finally
        {
            player.MediaOpened -= onOpened;
            player.MediaFailed -= onFailed;
            player.Close();
        }
    }

    private static async Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            return await action();
        return await (await dispatcher.InvokeAsync(action));
    }

    private static void RunOnUi(Action action)
    {
        var app = System.Windows.Application.Current;
        if (app?.Dispatcher == null || app.Dispatcher.CheckAccess())
            action();
        else
            app.Dispatcher.Invoke(action);
    }
}
