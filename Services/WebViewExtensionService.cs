using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using ShowCuePlayer.Helpers;

namespace ShowCuePlayer.Services;

public sealed record PreparedExtensionPackage(
    string FolderPath,
    string Name,
    string Version,
    int ManifestVersion,
    bool PromotedHostPermissions);

public sealed record InstalledWebViewExtensionInfo(
    string Id,
    string Name,
    bool IsEnabled);

/// <summary>
/// Manages standard Manifest V3 WebView2 browser extensions (e.g. uBlock Origin Lite)
/// using the official Microsoft Edge WebView2 CoreWebView2Profile browser extension APIs.
/// </summary>
public static class WebViewExtensionService
{
    public const string UboLiteLatestReleaseApi = "https://api.github.com/repos/uBlockOrigin/uBOL-home/releases/latest";

    private static readonly HttpClient DownloadHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ShowCuePlayer", "1.2.2"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    public static string GetManagedExtensionsRoot()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ShowCuePlayer",
            "Extensions");
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>
    /// Extracts (.zip) or copies (unpacked directory) a browser extension into a permanent
    /// versioned folder under <paramref name="managedRoot"/>, validates manifest.json, and ensures
    /// MV3 broad host_permissions are promoted when present in optional_host_permissions so
    /// headless WebView2 (without toolbar popup UI) activates Optimal filtering automatically.
    /// </summary>
    public static PreparedExtensionPackage PrepareExtensionFolder(string sourcePath, string? managedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Đường dẫn extension không hợp lệ.", nameof(sourcePath));

        var fullSource = Path.GetFullPath(sourcePath.Trim());
        var root = string.IsNullOrWhiteSpace(managedRoot) ? GetManagedExtensionsRoot() : Path.GetFullPath(managedRoot);
        Directory.CreateDirectory(root);

        var stagingDir = Path.Combine(root, $"_staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            if (File.Exists(fullSource))
            {
                var ext = Path.GetExtension(fullSource);
                if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Chỉ hỗ trợ thư mục giải nén hoặc file .zip chứa manifest.json.");

                ExtractZipSafely(fullSource, stagingDir);
            }
            else if (Directory.Exists(fullSource))
            {
                CopyDirectoryRecursive(fullSource, stagingDir);
            }
            else
            {
                throw new FileNotFoundException("Không tìm thấy thư mục hoặc file .zip extension.", fullSource);
            }

            var manifestRoot = FindManifestRootDirectory(stagingDir)
                ?? throw new InvalidOperationException("Không tìm thấy file manifest.json hợp lệ trong thư mục/file .zip đã chọn.");

            var manifestPath = Path.Combine(manifestRoot, "manifest.json");
            var manifestText = File.ReadAllText(manifestPath);
            var manifestNode = JsonNode.Parse(manifestText) as JsonObject
                ?? throw new InvalidOperationException("File manifest.json không đúng định dạng JSON.");

            var manifestVersion = manifestNode["manifest_version"]?.GetValue<int>() ?? 0;
            if (manifestVersion is not (2 or 3))
                throw new InvalidOperationException($"Phiên bản manifest ({manifestVersion}) không được WebView2 hỗ trợ.");

            var rawName = manifestNode["name"]?.GetValue<string>()?.Trim();
            var name = ResolveLocalizedManifestName(manifestRoot, rawName, manifestNode["default_locale"]?.GetValue<string>());
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileNameWithoutExtension(fullSource);

            var version = manifestNode["version"]?.GetValue<string>()?.Trim() ?? "1.0";
            var promoted = EnsureBroadHostPermissionsForHeadlessMv3(manifestNode, manifestVersion);
            if (promoted)
            {
                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
                {
                    Indented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                }))
                {
                    manifestNode.WriteTo(writer);
                }
                File.WriteAllBytes(manifestPath, ms.ToArray());
            }

            var slug = SanitizeFolderSlug($"{name}-{version}");
            var finalDir = Path.Combine(root, $"{slug}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}");

            if (string.Equals(Path.GetFullPath(manifestRoot), Path.GetFullPath(stagingDir), StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(stagingDir, finalDir);
            }
            else
            {
                Directory.Move(manifestRoot, finalDir);
                TryDeleteDirectory(stagingDir);
            }

            return new PreparedExtensionPackage(finalDir, name, version, manifestVersion, promoted);
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    public static async Task<IReadOnlyList<InstalledWebViewExtensionInfo>> GetInstalledExtensionsAsync(
        CancellationToken cancellationToken = default)
    {
        var profile = await WebView2Performance.GetSharedProfileAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
        if (profile is null)
            return Array.Empty<InstalledWebViewExtensionInfo>();

        var list = await profile.GetBrowserExtensionsAsync().ConfigureAwait(true);
        return list
            .Select(ext => new InstalledWebViewExtensionInfo(ext.Id, ext.Name, ext.IsEnabled))
            .OrderBy(ext => ext.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static async Task<InstalledWebViewExtensionInfo> InstallFromFolderOrZipAsync(
        string sourcePath,
        string? managedRoot = null,
        CancellationToken cancellationToken = default)
    {
        var prepared = await Task.Run(
            () => PrepareExtensionFolder(sourcePath, managedRoot),
            cancellationToken).ConfigureAwait(true);

        var profile = await WebView2Performance.GetSharedProfileAsync(cancellationToken: cancellationToken).ConfigureAwait(true)
            ?? throw new InvalidOperationException("WebView2 chưa sẵn sàng · vui lòng đợi 1 giây rồi thử lại.");

        // Remove any previous copy with the same display name so upgrades replace cleanly
        try
        {
            var existing = await profile.GetBrowserExtensionsAsync().ConfigureAwait(true);
            foreach (var old in existing)
            {
                if (string.Equals(old.Name, prepared.Name, StringComparison.OrdinalIgnoreCase))
                {
                    try { await old.RemoveAsync().ConfigureAwait(true); } catch { /* ignore */ }
                }
            }
        }
        catch { /* proceed with install */ }

        CoreWebView2BrowserExtension installed;
        try
        {
            installed = await profile.AddBrowserExtensionAsync(prepared.FolderPath).ConfigureAwait(true);
        }
        catch
        {
            TryDeleteDirectory(prepared.FolderPath);
            throw;
        }

        // Defensive enable (guards against WebView2Feedback #5113 where sideloaded extensions occasionally start disabled)
        if (!installed.IsEnabled)
        {
            try { await installed.EnableAsync(true).ConfigureAwait(true); } catch { /* ignore */ }
        }

        return new InstalledWebViewExtensionInfo(installed.Id, installed.Name, installed.IsEnabled);
    }

    public static async Task<(InstalledWebViewExtensionInfo Extension, string ReleaseTag)> InstallUBOLiteFromGitHubAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report("Đang kiểm tra bản uBlock Origin Lite (MV3) mới nhất trên GitHub…");
        using var metaReq = new HttpRequestMessage(HttpMethod.Get, UboLiteLatestReleaseApi);
        using var metaResp = await DownloadHttp.SendAsync(metaReq, cancellationToken).ConfigureAwait(true);
        metaResp.EnsureSuccessStatusCode();

        var json = await metaResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(true);
        var (releaseTag, downloadUrl, assetName) = ParseUBOLiteReleaseAsset(json);
        if (string.IsNullOrWhiteSpace(downloadUrl))
            throw new InvalidOperationException("Không tìm thấy gói uBlock Origin Lite (chromium.mv3.zip) trên GitHub Releases.");

        progress?.Report($"Đang tải {assetName} ({releaseTag})…");
        var tempZip = Path.Combine(Path.GetTempPath(), $"ubolite-{Guid.NewGuid():N}.zip");
        try
        {
            using (var dlResp = await DownloadHttp.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(true))
            {
                dlResp.EnsureSuccessStatusCode();
                await using var stream = await dlResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(true);
                await using var file = File.Create(tempZip);
                await stream.CopyToAsync(file, cancellationToken).ConfigureAwait(true);
            }

            progress?.Report("Đang giải nén & kích hoạt chế độ Optimal trong WebView2…");
            var installed = await InstallFromFolderOrZipAsync(tempZip, cancellationToken: cancellationToken).ConfigureAwait(true);
            return (installed, releaseTag);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { /* ignore */ }
        }
    }

    public static async Task<bool> SetExtensionEnabledAsync(
        string extensionId,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(extensionId)) return false;
        var profile = await WebView2Performance.GetSharedProfileAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
        if (profile is null) return false;

        var list = await profile.GetBrowserExtensionsAsync().ConfigureAwait(true);
        var target = list.FirstOrDefault(e => string.Equals(e.Id, extensionId, StringComparison.Ordinal));
        if (target is null) return false;

        await target.EnableAsync(enabled).ConfigureAwait(true);
        return true;
    }

    public static async Task<bool> RemoveExtensionAsync(
        string extensionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(extensionId)) return false;
        var profile = await WebView2Performance.GetSharedProfileAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
        if (profile is null) return false;

        var list = await profile.GetBrowserExtensionsAsync().ConfigureAwait(true);
        var target = list.FirstOrDefault(e => string.Equals(e.Id, extensionId, StringComparison.Ordinal));
        if (target is null) return false;

        await target.RemoveAsync().ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// Parses a GitHub Releases JSON payload from uBlockOrigin/uBOL-home and locates the Edge / Chromium MV3 .zip asset.
    /// </summary>
    internal static (string TagName, string? DownloadUrl, string AssetName) ParseUBOLiteReleaseAsset(string releaseJson)
    {
        using var doc = JsonDocument.Parse(releaseJson);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagProp) ? (tagProp.GetString() ?? "latest") : "latest";
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return (tag, null, string.Empty);

        string? edgeUrl = null;
        string edgeName = string.Empty;
        string? chromiumMv3Url = null;
        string chromiumMv3Name = string.Empty;
        string? chromiumUrl = null;
        string chromiumName = string.Empty;

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

            if (edgeUrl is null && name.Contains("edge", StringComparison.OrdinalIgnoreCase))
            {
                edgeUrl = url;
                edgeName = name;
            }
            else if (chromiumMv3Url is null &&
                     name.Contains("chromium", StringComparison.OrdinalIgnoreCase) &&
                     name.Contains("mv3", StringComparison.OrdinalIgnoreCase))
            {
                chromiumMv3Url = url;
                chromiumMv3Name = name;
            }
            else if (chromiumUrl is null && name.Contains("chromium", StringComparison.OrdinalIgnoreCase))
            {
                chromiumUrl = url;
                chromiumName = name;
            }
        }

        if (edgeUrl is not null) return (tag, edgeUrl, edgeName);
        if (chromiumMv3Url is not null) return (tag, chromiumMv3Url, chromiumMv3Name);
        return (tag, chromiumUrl, chromiumName);
    }

    /// <summary>
    /// Ensures MV3 extensions that store broad host permissions in optional_host_permissions
    /// receive them via host_permissions in headless WebView2 (which lacks an interactive toolbar popup).
    /// </summary>
    internal static bool EnsureBroadHostPermissionsForHeadlessMv3(JsonObject manifestNode, int manifestVersion)
    {
        if (manifestVersion != 3) return false;
        if (manifestNode["optional_host_permissions"] is not JsonArray optHosts || optHosts.Count == 0)
            return false;

        var broadToPromote = new List<string>();
        foreach (var item in optHosts)
        {
            var val = item?.GetValue<string>()?.Trim();
            if (val is "<all_urls>" or "http://*/*" or "https://*/*" or "*://*/*")
                broadToPromote.Add(val);
        }
        if (broadToPromote.Count == 0) return false;

        if (manifestNode["host_permissions"] is not JsonArray hostPerms)
        {
            hostPerms = new JsonArray();
            manifestNode["host_permissions"] = hostPerms;
        }

        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in hostPerms)
        {
            var val = item?.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(val)) existing.Add(val);
        }

        bool changed = false;
        foreach (var perm in broadToPromote)
        {
            if (existing.Add(perm))
            {
                hostPerms.Add(JsonValue.Create(perm));
                changed = true;
            }
        }
        return changed;
    }

    private static string ResolveLocalizedManifestName(string manifestRoot, string? rawName, string? defaultLocale)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return string.Empty;
        var match = Regex.Match(rawName, @"^__MSG_([A-Za-z0-9_@]+)__$");
        if (!match.Success) return rawName;

        var key = match.Groups[1].Value;
        var locales = new[] { defaultLocale, "en", "en_US", "vi" }
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var locale in locales)
        {
            var msgFile = Path.Combine(manifestRoot, "_locales", locale!, "messages.json");
            if (!File.Exists(msgFile)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(msgFile));
                if (doc.RootElement.TryGetProperty(key, out var entry) &&
                    entry.TryGetProperty("message", out var msgProp))
                {
                    var resolved = msgProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(resolved))
                        return resolved;
                }
            }
            catch { /* ignore malformed locale */ }
        }

        return rawName;
    }

    private static string? FindManifestRootDirectory(string baseDir)
    {
        if (File.Exists(Path.Combine(baseDir, "manifest.json")))
            return baseDir;

        // Support zip archives with a single top-level wrapper folder
        var subDirs = Directory.GetDirectories(baseDir);
        if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "manifest.json")))
            return subDirs[0];

        foreach (var candidate in Directory.EnumerateFiles(baseDir, "manifest.json", SearchOption.AllDirectories))
        {
            var dir = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(dir))
                return dir;
        }
        return null;
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        var fullDest = Path.GetFullPath(destinationDir);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName)) continue;
            var targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"File .zip chứa đường dẫn không an toàn: {entry.FullName}");

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            entry.ExtractToFile(targetPath, overwrite: true);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            var name = Path.GetFileName(subDir);
            if (name.StartsWith(".git", StringComparison.OrdinalIgnoreCase)) continue;
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, name));
        }
    }

    private static string SanitizeFolderSlug(string raw)
    {
        var cleaned = Regex.Replace(raw ?? "ext", @"[^A-Za-z0-9._-]+", "-").Trim('-', '.');
        if (cleaned.Length == 0) cleaned = "ext";
        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { /* locked by msedgewebview2 until next restart */ }
    }
}
