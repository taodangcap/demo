using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ShowCuePlayer.Services;

/// <summary>
/// Built-in YouTube / Google Autocomplete / SoundCloud proxy with in-memory TTL caching
/// and single-flight request deduplication so search and suggestions run locally without a Node sidecar.
/// </summary>
public sealed class YouTubeProxyService : IDisposable
{
    private const string WorkerBaseUrl = "https://youtube-search-api.trinhhuy12343.workers.dev";
    private const string WorkerApiKey = "sk_e8ad55ac66e07d016ebf4e086a3bd60fc36334b8b64e7cfe";

    private static readonly Dictionary<string, string> AcronymsMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hnkm"] = "hoa nở không màu karaoke",
        ["actdm"] = "ai chung tình được mãi karaoke",
        ["vlmb"] = "vùng lá me bay karaoke",
        ["dp"] = "duyên phận karaoke",
        ["sg"] = "sóng gió karaoke",
        ["bp"] = "bạc phận karaoke",
        ["hn"] = "hồng nhan karaoke",
        ["egm"] = "em gái mưa karaoke",
        ["psmcg"] = "phía sau một cô gái karaoke",
        ["lt"] = "lạc trôi karaoke",
        ["ctcht"] = "chúng ta của hiện tại karaoke",
        ["nnca"] = "nơi này có anh karaoke",
        ["cmnq"] = "cơn mưa ngang qua karaoke",
        ["cctvlc"] = "có chàng trai viết lên cây karaoke",
        ["stc"] = "sau tất cả karaoke",
        ["xtllndce"] = "tháng tư là lời nói dối của em karaoke",
        ["cha"] = "chiều hôm ấy karaoke",
        ["bca"] = "buồn của anh karaoke",
        ["slca"] = "sai lầm của anh karaoke",
        ["atn"] = "anh thanh niên karaoke",
        ["gvh"] = "gió vẫn hát karaoke",
        ["dtkdn"] = "độ ta không độ nàng karaoke",
        ["xnkkv"] = "xuân này con không về karaoke",
        ["tc"] = "tình cha karaoke",
        ["lm"] = "lòng mẹ karaoke",
        ["lkn"] = "liên khúc nghèo karaoke",
        ["lkmt"] = "liên khúc mưa tình karaoke",
        ["hcy"] = "hơn cả yêu karaoke",
        ["ndt"] = "ngày đầu tiên karaoke",
        ["gnkol"] = "gặp nhưng không ở lại karaoke",
        ["chtt"] = "chạy về khóc với anh karaoke",
        ["dd"] = "đế vương karaoke",
        ["tlt"] = "từng yêu karaoke",
        ["dnlim"] = "đau nhất là lặng im karaoke"
    };

    private const string AndroidVrUserAgent =
        "com.google.android.apps.youtube.vr.oculus/1.60.19 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip";

    private static readonly Regex ValidVideoIdRegex = new(@"^[A-Za-z0-9_-]{6,20}$", RegexOptions.Compiled);

    public sealed record ResolvedStreamInfo(
        string Url,
        string Title,
        string Source,
        string? UserAgent,
        string MimeType);

    private static readonly string[] InvidiousInstances =
    {
        "https://yewtu.be",
        "https://iv.melmac.space",
        "https://invidious.snopyta.org",
        "https://invidious.rocks"
    };

    private sealed record CacheEntry(object Data, DateTimeOffset ExpiresAtUtc);

    private readonly ILogger<YouTubeProxyService> _logger;
    private readonly HttpClient _http;
    private readonly HttpClient _streamHttp;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _inFlightLocks = new();

    public YouTubeProxyService(ILogger<YouTubeProxyService> logger)
    {
        _logger = logger;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 12
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");

        var streamHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        _streamHttp = new HttpClient(streamHandler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<List<object>> GetSearchSuggestionsAsync(string rawQuery, CancellationToken ct)
    {
        var query = rawQuery.Trim().ToLowerInvariant();
        if (query.Length < 2) return new List<object>();

        if (AcronymsMap.TryGetValue(query, out var expanded))
            query = expanded;

        var cacheKey = $"suggest:{query}";
        return await GetOrFetchAsync(cacheKey, TimeSpan.FromMinutes(5), async innerCt =>
        {
            try
            {
                var url = $"https://suggestqueries.google.com/complete/search?client=firefox&ds=yt&q={Uri.EscapeDataString(query)}";
                using var resp = await _http.GetAsync(url, innerCt);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
                    var doc = await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
                    if (doc is JsonArray arr && arr.Count > 1 && arr[1] is JsonArray items)
                    {
                        var list = new List<object>(items.Count);
                        foreach (var item in items)
                        {
                            var text = item?.GetValue<string?>();
                            if (!string.IsNullOrWhiteSpace(text))
                                list.Add(new { title = text });
                        }
                        if (list.Count > 0) return list;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                _logger.LogDebug(ex, "Google autocomplete fallback for {Query}", query);
            }

            try
            {
                var search = await SearchVideosInternalAsync(query, 8, innerCt);
                return search.Select(static v => (object)new { title = v.Title }).ToList();
            }
            catch
            {
                return new List<object>();
            }
        }, ct);
    }

    public Task<List<VideoDto>> SearchVideosAsync(string keyword, int maxResults, CancellationToken ct)
    {
        var clean = keyword.Trim();
        var clamped = Math.Clamp(maxResults, 1, 50);
        var cacheKey = $"search:{clean.ToLowerInvariant()}:{clamped}";
        return GetOrFetchAsync(cacheKey, TimeSpan.FromMinutes(5),
            innerCt => SearchVideosInternalAsync(clean, clamped, innerCt), ct);
    }

    public Task<List<VideoDto>> GetTrendingAsync(int maxResults, CancellationToken ct)
    {
        var clamped = Math.Clamp(maxResults, 1, 30);
        return GetOrFetchAsync($"trending:vn:{clamped}", TimeSpan.FromHours(1),
            innerCt => SearchVideosInternalAsync("nhạc trẻ karaoke hot hiện nay", clamped, innerCt), ct);
    }

    public async Task<List<VideoDto>> GetVideoDetailsAsync(string idsCsv, CancellationToken ct)
    {
        var ids = idsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .Take(25)
            .ToArray();
        if (ids.Length == 0) return new List<VideoDto>();

        var tasks = ids.Select(id => GetSingleVideoDetailsAsync(id, ct)).ToArray();
        var resolved = await Task.WhenAll(tasks);
        return resolved.Where(static v => v is not null).Cast<VideoDto>().ToList();
    }

    public Task<List<VideoDto>> GetPlaylistAsync(string playlistId, int maxResults, CancellationToken ct)
    {
        var clean = playlistId.Trim();
        var clamped = Math.Clamp(maxResults, 1, 50);
        return GetOrFetchAsync($"playlist:{clean}:{clamped}", TimeSpan.FromMinutes(5),
            async innerCt =>
            {
                // Mix playlists (RD...) use youtubei/v1/next (playlistPanelVideoRenderer) instead of browse VL...
                if (clean.StartsWith("RD", StringComparison.OrdinalIgnoreCase))
                {
                    var mixPayload = JsonSerializer.Serialize(new
                    {
                        context = CreateWebClientContext(),
                        playlistId = clean
                    });
                    using var mixReq = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/next?prettyPrint=false")
                    {
                        Content = new StringContent(mixPayload, Encoding.UTF8, "application/json")
                    };
                    using var mixResp = await _http.SendAsync(mixReq, innerCt);
                    mixResp.EnsureSuccessStatusCode();
                    await using var mixStream = await mixResp.Content.ReadAsStreamAsync(innerCt);
                    var mixRoot = await JsonNode.ParseAsync(mixStream, cancellationToken: innerCt);
                    var mixVideos = new List<VideoDto>();
                    CollectRenderers(mixRoot, "playlistPanelVideoRenderer", node =>
                    {
                        if (mixVideos.Count >= clamped) return;
                        var dto = ParseVideoRenderer(node, "youtubei-net");
                        if (dto is not null) mixVideos.Add(dto);
                    });
                    return mixVideos;
                }

                var browseId = clean.StartsWith("VL", StringComparison.Ordinal) ? clean : $"VL{clean}";
                var payload = JsonSerializer.Serialize(new
                {
                    context = CreateWebClientContext(),
                    browseId
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/browse?prettyPrint=false")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var resp = await _http.SendAsync(req, innerCt);
                resp.EnsureSuccessStatusCode();
                await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
                var root = await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
                var videos = new List<VideoDto>();
                CollectRenderers(root, "playlistVideoRenderer", node =>
                {
                    if (videos.Count >= clamped) return;
                    var dto = ParseVideoRenderer(node, "youtubei-net");
                    if (dto is not null) videos.Add(dto);
                });
                return videos;
            }, ct);
    }

    public Task<List<VideoDto>> GetChannelVideosAsync(string channelIdentifier, int maxResults, CancellationToken ct)
    {
        var clean = channelIdentifier.Trim();
        var clamped = Math.Clamp(maxResults, 1, 50);
        return GetOrFetchAsync($"channel:{clean}:{clamped}", TimeSpan.FromMinutes(5),
            async innerCt =>
            {
                if (clean.StartsWith("UC", StringComparison.Ordinal) && clean.Length >= 20)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        context = CreateWebClientContext(),
                        browseId = clean,
                        @params = "EgZ2aWRlb3PyBgQKAjoA" // Videos tab
                    });
                    using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/browse?prettyPrint=false")
                    {
                        Content = new StringContent(payload, Encoding.UTF8, "application/json")
                    };
                    using var resp = await _http.SendAsync(req, innerCt);
                    if (resp.IsSuccessStatusCode)
                    {
                        await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
                        var root = await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
                        var videos = new List<VideoDto>();
                        CollectRenderers(root, "videoRenderer", node =>
                        {
                            if (videos.Count >= clamped) return;
                            var dto = ParseVideoRenderer(node, "youtubei-net");
                            if (dto is not null) videos.Add(dto);
                        });
                        if (videos.Count > 0) return videos;
                    }
                }
                // Fallback for @handle or channel name -> Innertube search
                return await SearchVideosAsync(clean.TrimStart('@'), clamped, innerCt);
            }, ct);
    }

    public Task<List<VideoDto>> GetRelatedVideosAsync(string videoId, int maxResults, CancellationToken ct)
    {
        var clean = videoId.Trim();
        var clamped = Math.Clamp(maxResults, 1, 20);
        return GetOrFetchAsync($"related:{clean}:{clamped}", TimeSpan.FromMinutes(10),
            async innerCt =>
            {
                var payload = JsonSerializer.Serialize(new
                {
                    context = CreateWebClientContext(),
                    videoId = clean
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/next?prettyPrint=false")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var resp = await _http.SendAsync(req, innerCt);
                resp.EnsureSuccessStatusCode();
                await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
                var root = await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
                var videos = new List<VideoDto>();
                CollectRenderers(root, "compactVideoRenderer", node =>
                {
                    if (videos.Count >= clamped) return;
                    var dto = ParseVideoRenderer(node, "youtubei-net");
                    if (dto is not null) videos.Add(dto);
                });
                return videos;
            }, ct);
    }

    public async Task<object?> GetDirectStreamAsync(string videoId, CancellationToken ct)
    {
        var resolved = await ResolveDirectStreamAsync(videoId, ct);
        if (resolved is null) return null;
        return new
        {
            url = $"/api/youtube/stream-media/{Uri.EscapeDataString(videoId.Trim())}",
            directUrl = resolved.Url,
            title = resolved.Title,
            source = resolved.Source,
            mimeType = resolved.MimeType
        };
    }

    public async Task<ResolvedStreamInfo?> ResolveDirectStreamAsync(
        string videoId,
        CancellationToken ct,
        bool forceRefresh = false)
    {
        var cleanId = videoId?.Trim() ?? string.Empty;
        if (!ValidVideoIdRegex.IsMatch(cleanId))
            return null;

        var cacheKey = $"direct-stream:{cleanId}";
        if (forceRefresh)
            _cache.TryRemove(cacheKey, out _);

        return await GetOrFetchAsync<ResolvedStreamInfo?>(cacheKey, TimeSpan.FromMinutes(20), async innerCt =>
        {
            // Tier 1: Direct YouTube Innertube ANDROID_VR client (fast, muxed MP4, works for embed-blocked videos)
            var vrStream = await TryResolveViaAndroidVrAsync(cleanId, innerCt);
            if (vrStream is not null)
                return vrStream;

            // Tier 2: Optional local yt-dlp executable (next to app binary or on PATH)
            var ytDlpStream = await TryResolveViaYtDlpAsync(cleanId, innerCt);
            if (ytDlpStream is not null)
                return ytDlpStream;

            // Tier 3: Public Invidious instances fallback
            foreach (var instance in InvidiousInstances)
            {
                try
                {
                    using var instanceCts = CancellationTokenSource.CreateLinkedTokenSource(innerCt);
                    instanceCts.CancelAfter(TimeSpan.FromSeconds(4));
                    using var resp = await _http.GetAsync($"{instance}/api/v1/videos/{Uri.EscapeDataString(cleanId)}", instanceCts.Token);
                    if (!resp.IsSuccessStatusCode) continue;
                    await using var stream = await resp.Content.ReadAsStreamAsync(instanceCts.Token);
                    var doc = await JsonNode.ParseAsync(stream, cancellationToken: instanceCts.Token);
                    if (doc?["formatStreams"] is JsonArray formats && formats.Count > 0)
                    {
                        var mp4 = formats.FirstOrDefault(static f => string.Equals(f?["container"]?.GetValue<string?>(), "mp4", StringComparison.OrdinalIgnoreCase))
                            ?? formats[0];
                        var streamUrl = mp4?["url"]?.GetValue<string?>();
                        if (!string.IsNullOrEmpty(streamUrl))
                        {
                            return new ResolvedStreamInfo(
                                streamUrl,
                                doc["title"]?.GetValue<string?>() ?? string.Empty,
                                $"invidious:{instance}",
                                null,
                                "video/mp4");
                        }
                    }
                }
                catch { /* try next instance */ }
            }
            return null;
        }, ct);
    }

    private async Task<ResolvedStreamInfo?> TryResolveViaAndroidVrAsync(string videoId, CancellationToken ct)
    {
        try
        {
            using var vrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            vrCts.CancelAfter(TimeSpan.FromSeconds(6));
            var payload = JsonSerializer.Serialize(new
            {
                videoId,
                contentCheckOk = true,
                racyCheckOk = true,
                context = new
                {
                    client = new
                    {
                        clientName = "ANDROID_VR",
                        clientVersion = "1.60.19",
                        deviceMake = "Oculus",
                        deviceModel = "Quest 3",
                        osName = "Android",
                        osVersion = "12L",
                        androidSdkVersion = 32,
                        hl = "vi",
                        gl = "VN"
                    }
                }
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.UserAgent.Clear();
            req.Headers.TryAddWithoutValidation("User-Agent", AndroidVrUserAgent);

            using var resp = await _http.SendAsync(req, vrCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(vrCts.Token);
            var doc = await JsonNode.ParseAsync(stream, cancellationToken: vrCts.Token);
            var status = doc?["playabilityStatus"]?["status"]?.GetValue<string?>();
            if (!string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
                return null;

            if (doc?["streamingData"]?["formats"] is not JsonArray formats || formats.Count == 0)
                return null;

            // Prefer highest-resolution muxed MP4 with direct URL (e.g. 720p itag 22, then 360p itag 18)
            JsonNode? best = null;
            int bestScore = -1;
            foreach (var f in formats)
            {
                var url = f?["url"]?.GetValue<string?>();
                if (string.IsNullOrWhiteSpace(url)) continue;
                var mime = f?["mimeType"]?.GetValue<string?>() ?? string.Empty;
                var height = f?["height"]?.GetValue<int?>() ?? 0;
                int score = (mime.Contains("video/mp4", StringComparison.OrdinalIgnoreCase) ? 10000 : 0) + height;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = f;
                }
            }

            var resolvedUrl = best?["url"]?.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(resolvedUrl)) return null;

            var title = doc?["videoDetails"]?["title"]?.GetValue<string?>() ?? string.Empty;
            var mimeType = (best?["mimeType"]?.GetValue<string?>() ?? "video/mp4").Split(';')[0].Trim();
            return new ResolvedStreamInfo(
                resolvedUrl,
                title,
                "youtubei-vr",
                AndroidVrUserAgent,
                string.IsNullOrWhiteSpace(mimeType) ? "video/mp4" : mimeType);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "ANDROID_VR stream resolution failed for {VideoId}", videoId);
            return null;
        }
    }

    private async Task<ResolvedStreamInfo?> TryResolveViaYtDlpAsync(string videoId, CancellationToken ct)
    {
        try
        {
            var localExe = Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe");
            var exePath = File.Exists(localExe) ? localExe : "yt-dlp";
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--no-warnings");
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("best[ext=mp4][acodec!=none][vcodec!=none]/best[ext=mp4]/best");
            psi.ArgumentList.Add("-g");
            psi.ArgumentList.Add($"https://www.youtube.com/watch?v={videoId}");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(7));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            if (proc.ExitCode != 0) return null;

            var output = (await stdoutTask).Trim();
            var firstUrl = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(firstUrl)) return null;

            return new ResolvedStreamInfo(firstUrl, string.Empty, "yt-dlp", null, "video/mp4");
        }
        catch
        {
            return null;
        }
    }

    public async Task ProxyDirectStreamAsync(string videoId, HttpContext ctx, CancellationToken ct)
    {
        var cleanId = videoId?.Trim() ?? string.Empty;
        if (!ValidVideoIdRegex.IsMatch(cleanId))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var resolved = await ResolveDirectStreamAsync(cleanId, ct, forceRefresh: attempt > 0);
            if (resolved is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            using var upstreamReq = new HttpRequestMessage(HttpMethod.Get, resolved.Url);
            if (!string.IsNullOrWhiteSpace(resolved.UserAgent))
            {
                upstreamReq.Headers.UserAgent.Clear();
                upstreamReq.Headers.TryAddWithoutValidation("User-Agent", resolved.UserAgent);
            }
            upstreamReq.Headers.TryAddWithoutValidation("Referer", "https://www.youtube.com/");

            if (ctx.Request.Headers.TryGetValue("Range", out var rangeValues) && !string.IsNullOrWhiteSpace(rangeValues))
                upstreamReq.Headers.TryAddWithoutValidation("Range", rangeValues.ToString());

            using var upstreamResp = await _streamHttp.SendAsync(upstreamReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((upstreamResp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Gone) && attempt == 0)
            {
                continue; // Expired cached stream URL — refresh once
            }

            ctx.Response.StatusCode = (int)upstreamResp.StatusCode;
            ctx.Response.ContentType = upstreamResp.Content.Headers.ContentType?.ToString() ?? resolved.MimeType;
            ctx.Response.Headers["Accept-Ranges"] = "bytes";
            ctx.Response.Headers["Cache-Control"] = "no-store";

            if (upstreamResp.Content.Headers.ContentLength is long contentLen)
                ctx.Response.ContentLength = contentLen;
            if (upstreamResp.Content.Headers.ContentRange is ContentRangeHeaderValue contentRange)
                ctx.Response.Headers["Content-Range"] = contentRange.ToString();

            await using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(ct);
            try
            {
                await upstreamStream.CopyToAsync(ctx.Response.Body, 64 * 1024, ct);
            }
            catch (OperationCanceledException) { /* client seeked or aborted */ }
            catch (IOException) { /* client disconnected */ }
            return;
        }
    }

    public async Task<JsonNode?> SearchSoundCloudAsync(string query, int limit, string clientId, CancellationToken ct)
    {
        var cacheKey = $"sc:{query.Trim().ToLowerInvariant()}:{limit}";
        return await GetOrFetchAsync<JsonNode?>(cacheKey, TimeSpan.FromMinutes(5), async innerCt =>
        {
            var url = $"https://api-v2.soundcloud.com/search/tracks?q={Uri.EscapeDataString(query)}&client_id={Uri.EscapeDataString(clientId)}&limit={Math.Clamp(limit, 1, 50)}";
            using var resp = await _http.GetAsync(url, innerCt);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
            return await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
        }, ct);
    }

    private async Task<List<VideoDto>> SearchVideosInternalAsync(string keyword, int maxResults, CancellationToken ct)
    {
        try
        {
            // "EgIQAQ==" restricts Innertube search strictly to Video results (no shorts shelf / channels overhead).
            var payload = JsonSerializer.Serialize(new
            {
                context = CreateWebClientContext(),
                query = keyword,
                @params = "EgIQAQ=="
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/search?prettyPrint=false")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var root = await JsonNode.ParseAsync(stream, cancellationToken: ct);
            var results = new List<VideoDto>(maxResults);
            CollectRenderers(root, "videoRenderer", node =>
            {
                if (results.Count >= maxResults) return;
                var dto = ParseVideoRenderer(node, "youtubei-net");
                if (dto is not null) results.Add(dto);
            });
            if (results.Count > 0) return results;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "YouTube Innertube search failed for {Keyword}, using Worker fallback", keyword);
        }

        // Worker fallback
        var workerUrl = $"{WorkerBaseUrl}/search?q={Uri.EscapeDataString(keyword)}&key={WorkerApiKey}&maxResults={maxResults}&language=vi&region=VN";
        using var workerResp = await _http.GetAsync(workerUrl, ct);
        workerResp.EnsureSuccessStatusCode();
        await using var wStream = await workerResp.Content.ReadAsStreamAsync(ct);
        var json = await JsonNode.ParseAsync(wStream, cancellationToken: ct);
        if (json?["success"]?.GetValue<bool>() != true || json["data"]?["results"] is not JsonArray wItems)
            return new List<VideoDto>();

        var fallback = new List<VideoDto>();
        foreach (var item in wItems)
        {
            if (item is null) continue;
            var id = item["id"]?.GetValue<string?>();
            var itemType = item["type"]?.GetValue<string?>();
            if (string.IsNullOrWhiteSpace(id) || (itemType is not null && itemType != "video")) continue;
            var dur = item["duration"]?.GetValue<string?>() ?? string.Empty;
            var isoDur = NormalizeDurationToIso8601(dur);
            fallback.Add(new VideoDto
            {
                Id = id,
                Title = item["title"]?.GetValue<string?>() ?? string.Empty,
                Description = item["description"]?.GetValue<string?>() ?? string.Empty,
                Thumbnail = item["thumbnail"]?.GetValue<string?>() ?? $"https://i.ytimg.com/vi/{id}/hqdefault.jpg",
                ChannelTitle = item["author"]?.GetValue<string?>() ?? item["channelTitle"]?.GetValue<string?>() ?? string.Empty,
                PublishedAt = item["published"]?.GetValue<string?>() ?? string.Empty,
                Duration = isoDur,
                ViewCount = item["viewCount"]?.ToString() ?? "0",
                ContentDetails = new ContentDetailsDto { Duration = isoDur },
                Status = new StatusDto { Embeddable = true },
                Source = "youtube",
                FromApi = "cloudflare-api"
            });
            if (fallback.Count >= maxResults) break;
        }
        return fallback;
    }

    private Task<VideoDto?> GetSingleVideoDetailsAsync(string videoId, CancellationToken ct)
    {
        return GetOrFetchAsync<VideoDto?>($"video:{videoId}", TimeSpan.FromMinutes(10), async innerCt =>
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    context = CreateWebClientContext(),
                    videoId
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                using var resp = await _http.SendAsync(req, innerCt);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
                    var doc = await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
                    var details = doc?["videoDetails"];
                    if (details is not null)
                    {
                        var playability = doc?["playabilityStatus"];
                        var embeddable = playability?["playableInEmbed"]?.GetValue<bool?>() ?? true;
                        var lengthStr = details["lengthSeconds"]?.GetValue<string?>();
                        _ = int.TryParse(lengthStr, out var secs);
                        var isoDur = secs > 0 ? SecondsToIso8601(secs) : string.Empty;
                        var thumbs = details["thumbnail"]?["thumbnails"] as JsonArray;
                        var thumb = thumbs?.LastOrDefault()?["url"]?.GetValue<string?>()
                            ?? $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

                        return new VideoDto
                        {
                            Id = videoId,
                            Title = details["title"]?.GetValue<string?>() ?? string.Empty,
                            Description = details["shortDescription"]?.GetValue<string?>() ?? string.Empty,
                            Thumbnail = thumb,
                            ChannelTitle = details["author"]?.GetValue<string?>() ?? string.Empty,
                            Duration = isoDur,
                            ViewCount = details["viewCount"]?.GetValue<string?>() ?? "0",
                            ContentDetails = new ContentDetailsDto { Duration = isoDur },
                            Status = new StatusDto { Embeddable = embeddable },
                            Source = "youtube",
                            FromApi = "youtubei-net"
                        };
                    }
                }
            }
            catch { /* try worker fallback */ }

            try
            {
                var url = $"{WorkerBaseUrl}/video/{Uri.EscapeDataString(videoId)}?key={WorkerApiKey}";
                using var resp = await _http.GetAsync(url, innerCt);
                if (!resp.IsSuccessStatusCode) return null;
                await using var stream = await resp.Content.ReadAsStreamAsync(innerCt);
                var json = await JsonNode.ParseAsync(stream, cancellationToken: innerCt);
                var data = json?["data"];
                if (data is null) return null;
                var dur = data["duration"]?.ToString() ?? string.Empty;
                return new VideoDto
                {
                    Id = videoId,
                    Title = data["title"]?.GetValue<string?>() ?? string.Empty,
                    Description = data["description"]?.GetValue<string?>() ?? string.Empty,
                    Thumbnail = data["thumbnail"]?.GetValue<string?>() ?? $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg",
                    ChannelTitle = data["author"]?.GetValue<string?>() ?? string.Empty,
                    Duration = NormalizeDurationToIso8601(dur),
                    ViewCount = data["viewCount"]?.ToString() ?? "0",
                    ContentDetails = new ContentDetailsDto { Duration = NormalizeDurationToIso8601(dur) },
                    Status = new StatusDto { Embeddable = true },
                    Source = "youtube",
                    FromApi = "cloudflare-api"
                };
            }
            catch
            {
                return null;
            }
        }, ct);
    }

    private async Task<T> GetOrFetchAsync<T>(string key, TimeSpan ttl, Func<CancellationToken, Task<T>> factory, CancellationToken ct)
    {
        if (_cache.TryGetValue(key, out var existing) && existing.ExpiresAtUtc > DateTimeOffset.UtcNow && existing.Data is T typed)
            return typed;

        var gate = _inFlightLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out existing) && existing.ExpiresAtUtc > DateTimeOffset.UtcNow && existing.Data is T cached)
                return cached;

            var value = await factory(ct);
            if (value is not null)
            {
                if (_cache.Count > 400)
                    PruneExpiredCache();
                _cache[key] = new CacheEntry(value, DateTimeOffset.UtcNow.Add(ttl));
            }
            return value;
        }
        finally
        {
            gate.Release();
            if (_inFlightLocks.Count > 400)
                _inFlightLocks.TryRemove(key, out _);
        }
    }

    private void PruneExpiredCache()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _cache)
        {
            if (kv.Value.ExpiresAtUtc <= now)
                _cache.TryRemove(kv.Key, out _);
        }
    }

    private static object CreateWebClientContext() => new
    {
        client = new
        {
            clientName = "WEB",
            clientVersion = "2.20241101.00.00",
            hl = "vi",
            gl = "VN"
        }
    };

    private static void CollectRenderers(JsonNode? node, string rendererName, Action<JsonNode> onMatch)
    {
        if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue(rendererName, out var target) && target is not null)
                onMatch(target);

            foreach (var kv in obj)
            {
                if (kv.Value is not null)
                    CollectRenderers(kv.Value, rendererName, onMatch);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                if (child is not null)
                    CollectRenderers(child, rendererName, onMatch);
            }
        }
    }

    private static VideoDto? ParseVideoRenderer(JsonNode node, string sourceApi)
    {
        var videoId = node["videoId"]?.GetValue<string?>();
        if (string.IsNullOrWhiteSpace(videoId)) return null;

        var title = ExtractText(node["title"]);
        if (string.IsNullOrWhiteSpace(title)) title = "Untitled";

        var channel = ExtractText(node["ownerText"] ?? node["shortBylineText"] ?? node["longBylineText"]);
        var durationText = ExtractText(node["lengthText"]);
        var publishedText = ExtractText(node["publishedTimeText"]);
        var viewText = ExtractText(node["viewCountText"] ?? node["shortViewCountText"]);

        var thumbs = node["thumbnail"]?["thumbnails"] as JsonArray;
        var thumbUrl = thumbs?.LastOrDefault()?["url"]?.GetValue<string?>()
            ?? $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

        var isoDuration = NormalizeDurationToIso8601(durationText);
        return new VideoDto
        {
            Id = videoId,
            Title = title,
            Description = string.Empty,
            Thumbnail = thumbUrl,
            ChannelTitle = string.IsNullOrWhiteSpace(channel) ? "YouTube" : channel,
            PublishedAt = publishedText,
            Duration = string.IsNullOrWhiteSpace(isoDuration) ? durationText : isoDuration,
            ViewCount = ExtractDigits(viewText),
            ContentDetails = new ContentDetailsDto { Duration = isoDuration },
            Status = new StatusDto { Embeddable = true },
            Source = "youtube",
            FromApi = sourceApi
        };
    }

    private static string ExtractText(JsonNode? node)
    {
        if (node is null) return string.Empty;
        if (node["simpleText"]?.GetValue<string?>() is { } simple)
            return simple;
        if (node["runs"] is JsonArray runs)
        {
            var sb = new StringBuilder();
            foreach (var r in runs)
                sb.Append(r?["text"]?.GetValue<string?>());
            return sb.ToString();
        }
        return string.Empty;
    }

    internal static string ExtractDigits(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "0";
        var lower = text.Trim().ToLowerInvariant();
        double multiplier = 1;
        if (lower.Contains("tỷ") || lower.Contains("ty") || System.Text.RegularExpressions.Regex.IsMatch(lower, @"\d\s*b\b"))
            multiplier = 1_000_000_000;
        else if (lower.Contains("tr") || System.Text.RegularExpressions.Regex.IsMatch(lower, @"\d\s*m\b"))
            multiplier = 1_000_000;
        else if (System.Text.RegularExpressions.Regex.IsMatch(lower, @"\d\s*(k|n|nghìn|nghin)\b"))
            multiplier = 1_000;

        if (multiplier > 1)
        {
            var match = System.Text.RegularExpressions.Regex.Match(lower, @"(\d+(?:[.,]\d+)?)");
            if (match.Success)
            {
                var numStr = match.Groups[1].Value.Replace(',', '.');
                if (double.TryParse(numStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val))
                    return ((long)Math.Round(val * multiplier)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        var sb = new StringBuilder();
        foreach (var ch in text)
            if (char.IsDigit(ch)) sb.Append(ch);
        return sb.Length > 0 ? sb.ToString() : "0";
    }

    internal static string NormalizeDurationToIso8601(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("PT", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        if (int.TryParse(trimmed, out var rawSeconds))
            return SecondsToIso8601(rawSeconds);

        var parts = trimmed.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out var m) &&
            int.TryParse(parts[1], out var s))
        {
            return $"PT{m}M{s}S";
        }
        if (parts.Length == 3 &&
            int.TryParse(parts[0], out var h) &&
            int.TryParse(parts[1], out var m3) &&
            int.TryParse(parts[2], out var s3))
        {
            return $"PT{h}H{m3}M{s3}S";
        }
        return string.Empty;
    }

    private static string SecondsToIso8601(int totalSeconds)
    {
        if (totalSeconds <= 0) return "PT0S";
        var h = totalSeconds / 3600;
        var m = (totalSeconds % 3600) / 60;
        var s = totalSeconds % 60;
        var sb = new StringBuilder("PT");
        if (h > 0) sb.Append(h).Append('H');
        if (m > 0) sb.Append(m).Append('M');
        if (s > 0 || sb.Length == 2) sb.Append(s).Append('S');
        return sb.ToString();
    }

    public void Dispose()
    {
        _http.Dispose();
        _streamHttp.Dispose();
    }

    public sealed class VideoDto
    {
        public string Id { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string Thumbnail { get; init; } = string.Empty;
        public string ChannelTitle { get; init; } = string.Empty;
        public string PublishedAt { get; init; } = string.Empty;
        public string Duration { get; init; } = string.Empty;
        public string ViewCount { get; init; } = "0";
        public ContentDetailsDto ContentDetails { get; init; } = new();
        public StatusDto Status { get; init; } = new();
        public string Source { get; init; } = "youtube";
        public string FromApi { get; init; } = "youtubei-net";
    }

    public sealed class ContentDetailsDto
    {
        public string Duration { get; init; } = string.Empty;
    }

    public sealed class StatusDto
    {
        public bool Embeddable { get; init; } = true;
    }
}
