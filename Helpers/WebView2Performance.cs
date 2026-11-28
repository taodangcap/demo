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
    private static readonly SemaphoreSlim EnvLock = new(1, 1);
    private static readonly ConditionalWeakTable<CoreWebView2, object> ConfiguredCores = new();

    /// <summary>
    /// Flags chống throttle + ưu tiên GPU decode/raster — quan trọng cho màn OUTPUT không focus.
    /// </summary>
    public const string BrowserArgs =
        "--autoplay-policy=no-user-gesture-required " +
        "--disable-background-timer-throttling " +
        "--disable-renderer-backgrounding " +
        "--disable-backgrounding-occluded-windows " +
        "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling " +
        "--enable-gpu-rasterization " +
        "--enable-zero-copy " +
        "--enable-features=CanvasOopRasterization,PlatformHEVCDecoderSupport";

    public static async Task<CoreWebView2Environment> GetOutputEnvironmentAsync()
    {
        if (_outputEnv is not null) return _outputEnv;

        await EnvLock.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_outputEnv is not null) return _outputEnv;

            var options = new CoreWebView2EnvironmentOptions(BrowserArgs);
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
            }

            return _outputEnv;
        }
        finally
        {
            EnvLock.Release();
        }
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

        if (!ConfiguredCores.TryGetValue(core, out _))
        {
            ConfiguredCores.Add(core, new object());
            try
            {
                core.AddWebResourceRequestedFilter("https://*.youtube.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("https://*.youtube-nocookie.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("https://*.googlevideo.com/*", CoreWebView2WebResourceContext.All);

                core.WebResourceRequested += OnWebResourceRequested;
            }
            catch { /* ignore */ }
        }

        try { core.IsMuted = false; }
        catch { /* ignore */ }
    }

    private static void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = e.Request.Uri ?? string.Empty;
            // Only supply YouTube referer for direct media streams when stripped; do not mismatch embed iframe origin.
            if (!uri.Contains("googlevideo.com", StringComparison.OrdinalIgnoreCase))
                return;
            var headers = e.Request.Headers;
            if (!headers.Contains("Referer") || string.IsNullOrWhiteSpace(headers.GetHeader("Referer")))
            {
                headers.SetHeader("Referer", "https://www.youtube.com/");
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
