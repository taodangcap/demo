using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ShowCuePlayer.Helpers;

/// <summary>
/// Cấu hình WebView2 cho màn OUTPUT karaoke mượt hơn (gần path USB/MediaElement).
/// Chromium mặc định throttle khi cửa sổ không focus / bị occlusion → giật trên màn phụ.
/// </summary>
public static class WebView2Performance
{
    private static CoreWebView2Environment? _outputEnv;
    private static string? _activeUserDataFolder;
    private static bool _usingFallbackUserDataFolder;
    private static readonly SemaphoreSlim EnvLock = new(1, 1);
    private static readonly ConditionalWeakTable<CoreWebView2, object> ConfiguredCores = new();
    private static readonly object LiveCoresLock = new();
    private static readonly List<WeakReference<CoreWebView2>> LiveCores = new();
    private static TaskCompletionSource<CoreWebView2Profile> _firstProfileTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// True when the shared WebView2-Output user data folder was locked by another process and
    /// this session fell back to a process-isolated folder (extensions/cookies won't persist to the main profile).
    /// </summary>
    public static bool IsUsingFallbackUserDataFolder => _usingFallbackUserDataFolder;

    /// <summary>
    /// Flags chống throttle + ưu tiên GPU decode/raster — quan trọng cho màn OUTPUT không focus.
    /// </summary>
    public const string BrowserArgs =
        "--autoplay-policy=no-user-gesture-required " +
        "--disable-background-timer-throttling " +
        "--disable-renderer-backgrounding " +
        "--disable-backgrounding-occluded-windows " +
        "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling,EdgeVideoSuperResolution " +
        "--force-color-profile=srgb " +
        "--disable-direct-composition " +
        "--disable-direct-composition-video-overlays " +
        "--enable-gpu-rasterization " +
        "--enable-features=CanvasOopRasterization,PlatformHEVCDecoderSupport";

    public static async Task<CoreWebView2Environment> GetOutputEnvironmentAsync()
    {
        if (_outputEnv is not null) return _outputEnv;

        await EnvLock.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_outputEnv is not null) return _outputEnv;

            Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF000000");

            var options = new CoreWebView2EnvironmentOptions(BrowserArgs)
            {
                AreBrowserExtensionsEnabled = true
            };
            string baseFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ShowCuePlayer");
            Directory.CreateDirectory(baseFolder);

            string primaryUserData = Path.Combine(baseFolder, "WebView2-Output");
            Directory.CreateDirectory(primaryUserData);

            try
            {
                _outputEnv = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: primaryUserData,
                    options: options).ConfigureAwait(true);
                _activeUserDataFolder = primaryUserData;
                _usingFallbackUserDataFolder = false;
            }
            catch (Exception)
            {
                // Fallback to process-specific directory if primary user data folder is locked (0x800700AA) or inaccessible
                string fallbackUserData = Path.Combine(baseFolder, $"WebView2-{Environment.ProcessId}");
                Directory.CreateDirectory(fallbackUserData);
                _outputEnv = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: fallbackUserData,
                    options: options).ConfigureAwait(true);
                _activeUserDataFolder = fallbackUserData;
                _usingFallbackUserDataFolder = true;
            }

            return _outputEnv;
        }
        finally
        {
            EnvLock.Release();
        }
    }

    /// <summary>Register a live CoreWebView2 so Settings/maintenance can access its shared Profile safely.</summary>
    public static void RegisterLiveCore(CoreWebView2? core)
    {
        if (core is null) return;
        CoreWebView2Profile? profile = null;
        try { profile = core.Profile; } catch { return; }
        if (profile is null) return;

        lock (LiveCoresLock)
        {
            for (int i = LiveCores.Count - 1; i >= 0; i--)
            {
                if (!LiveCores[i].TryGetTarget(out var existing))
                {
                    LiveCores.RemoveAt(i);
                    continue;
                }
                if (ReferenceEquals(existing, core))
                    return;
            }
            LiveCores.Add(new WeakReference<CoreWebView2>(core));
            _firstProfileTcs.TrySetResult(profile);
        }
    }

    /// <summary>
    /// Resolve a live CoreWebView2Profile from active app WebViews (Operator / Player) without spawning hidden windows.
    /// </summary>
    public static async Task<CoreWebView2Profile?> GetSharedProfileAsync(
        TimeSpan? waitTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (TryGetLiveProfile(out var live))
            return live;

        var timeout = waitTimeout ?? TimeSpan.FromSeconds(5);
        if (timeout <= TimeSpan.Zero)
            return null;

        Task<CoreWebView2Profile> waitTask;
        lock (LiveCoresLock)
        {
            if (TryGetLiveProfileLocked(out live))
                return live;
            waitTask = _firstProfileTcs.Task;
        }

        try
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(timeout, delayCts.Token);
            var finished = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(true);
            if (ReferenceEquals(finished, waitTask))
            {
                delayCts.Cancel();
                return TryGetLiveProfile(out var fresh) ? fresh : await waitTask.ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) { }
        catch { /* ignore */ }

        return TryGetLiveProfile(out var fallback) ? fallback : null;
    }

    private static bool TryGetLiveProfile(out CoreWebView2Profile? profile)
    {
        try
        {
            var mainWin = System.Windows.Application.Current?.MainWindow as ShowCuePlayer.MainWindow;
            if (mainWin?.OperatorControlWebViewCore is { } opCore)
            {
                try
                {
                    if (opCore.Profile is { } opProfile)
                    {
                        profile = opProfile;
                        return true;
                    }
                }
                catch { /* disposed */ }
            }
            if (mainWin?.ViewModel?.VideoPlayer.OutputWindow?.PlayerWebView?.CoreWebView2 is { } playerCore)
            {
                try
                {
                    if (playerCore.Profile is { } playerProfile)
                    {
                        profile = playerProfile;
                        return true;
                    }
                }
                catch { /* disposed */ }
            }
        }
        catch { /* headless / test host without WPF Application */ }

        lock (LiveCoresLock)
        {
            return TryGetLiveProfileLocked(out profile);
        }
    }

    private static bool TryGetLiveProfileLocked(out CoreWebView2Profile? profile)
    {
        for (int i = LiveCores.Count - 1; i >= 0; i--)
        {
            if (!LiveCores[i].TryGetTarget(out var core))
            {
                LiveCores.RemoveAt(i);
                continue;
            }
            try
            {
                if (core.Profile is { } candidate)
                {
                    profile = candidate;
                    return true;
                }
            }
            catch
            {
                LiveCores.RemoveAt(i);
            }
        }
        profile = null;
        return false;
    }

    /// <summary>Apply once after CoreWebView2 is ready — UI chrome off, hardware path on.</summary>
    public static void ApplyOutputSettings(CoreWebView2 core)
    {
        if (core is null) return;
        try
        {
            var s = core.Settings;
            s.IsStatusBarEnabled = false;
            s.AreDefaultContextMenusEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsBuiltInErrorPageEnabled = true;
            s.IsScriptEnabled = true;
            s.IsWebMessageEnabled = true;
            try { s.IsGeneralAutofillEnabled = false; } catch { /* runtime */ }
            try { s.IsPasswordAutosaveEnabled = false; } catch { /* runtime */ }
            try { s.IsSwipeNavigationEnabled = false; } catch { /* runtime */ }
            try { s.AreBrowserAcceleratorKeysEnabled = false; } catch { /* runtime */ }
            try { s.IsPinchZoomEnabled = false; } catch { /* runtime */ }
        }
        catch { /* older runtime */ }

        RegisterLiveCore(core);

        if (!ConfiguredCores.TryGetValue(core, out _))
        {
            ConfiguredCores.Add(core, new object());
            try
            {
                // Intercept ONLY googlevideo.com streams + embed HTML documents (never JS/image assets)
                // so YouTube embed never fails with Error 153 from loopback/missing Referer.
                core.AddWebResourceRequestedFilter("https://*.googlevideo.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("https://www.youtube.com/embed/*", CoreWebView2WebResourceContext.Document);
                core.AddWebResourceRequestedFilter("https://www.youtube-nocookie.com/embed/*", CoreWebView2WebResourceContext.Document);
                core.WebResourceRequested += OnWebResourceRequested;
            }
            catch { /* ignore */ }
            try { core.IsMuted = false; } catch { /* ignore */ }
        }
    }

    private static void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = e.Request.Uri ?? string.Empty;
            var headers = e.Request.Headers;
            if (uri.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
            {
                if (!headers.Contains("Referer") || string.IsNullOrWhiteSpace(headers.GetHeader("Referer")))
                {
                    headers.SetHeader("Referer", "https://www.youtube.com/");
                }
                return;
            }

            if (uri.Contains("/embed/", StringComparison.OrdinalIgnoreCase) &&
                (uri.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Contains("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase)))
            {
                var currentRef = headers.Contains("Referer") ? (headers.GetHeader("Referer") ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(currentRef) ||
                    currentRef.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    currentRef.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
                {
                    headers.SetHeader("Referer", "https://huy.sale/");
                }
            }
        }
        catch { /* ignore */ }
    }

    public static async Task EnsureOptimizedAsync(WebView2 webView)
    {
        ArgumentNullException.ThrowIfNull(webView);
        var env = await GetOutputEnvironmentAsync().ConfigureAwait(true);
        await webView.EnsureCoreWebView2Async(env).ConfigureAwait(true);
        if (webView.CoreWebView2 is { } core)
            ApplyOutputSettings(core);

        try
        {
            webView.DefaultBackgroundColor = System.Drawing.Color.Black;
            webView.ZoomFactor = 1.0;
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// Giảm tải bộ nhớ RAM khi WebView2 không hoạt động hoặc ở chế độ Standby/Blackout.
    /// </summary>
    public static void TrimMemoryWorkingSet(CoreWebView2? core, bool lowMemory)
    {
        if (core is null) return;
        try
        {
            core.MemoryUsageTargetLevel = lowMemory
                ? CoreWebView2MemoryUsageTargetLevel.Low
                : CoreWebView2MemoryUsageTargetLevel.Normal;
        }
        catch { /* older WebView2 runtime fallback */ }
    }

    /// <summary>
    /// Xóa bộ nhớ đệm (HTTP cache, GPU cache, Code cache) của WebView2 mà không xóa dữ liệu cài đặt app.
    /// </summary>
    public static async Task<string> ClearCacheAsync(CoreWebView2? activeCore = null)
    {
        if (activeCore is not null)
        {
            try
            {
                await activeCore.Profile.ClearBrowsingDataAsync(
                    CoreWebView2BrowsingDataKinds.DiskCache |
                    CoreWebView2BrowsingDataKinds.CacheStorage |
                    CoreWebView2BrowsingDataKinds.ServiceWorkers);
                return "Đã dọn sạch bộ nhớ đệm WebView2 (Disk Cache & Cache Storage).";
            }
            catch { /* fallback to folder cleanup */ }
        }

        string rootUserData = !string.IsNullOrWhiteSpace(_activeUserDataFolder)
            ? _activeUserDataFolder
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ShowCuePlayer",
                "WebView2-Output");
        string baseFolder = Path.Combine(rootUserData, "EBWebView", "Default");

        var cacheDirs = new[] { "Cache", "Code Cache", "GPUCache", "Service Worker" };
        int removedFiles = 0;
        await Task.Run(() =>
        {
            foreach (var sub in cacheDirs)
            {
                var full = Path.Combine(baseFolder, sub);
                if (!Directory.Exists(full)) continue;
                foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.Delete(file);
                        removedFiles++;
                    }
                    catch { /* locked by active renderer */ }
                }
            }
        });

        return removedFiles > 0
            ? $"Đã dọn {removedFiles} tệp cache WebView2."
            : "Bộ nhớ đệm đang được dùng hoặc đã sạch (bấm Tải lại hoặc mở lại app để hoàn tất).";
    }
}
