using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace ShowCuePlayer.Services;

public interface IKaraokeTunnelService : IDisposable
{
    bool IsRunning { get; }
    bool IsStarting { get; }
    string? PublicUrl { get; }
    string StatusText { get; }
    string? LastError { get; }
    event EventHandler? StateChanged;
    Task<string?> StartAsync(int localPort, CancellationToken ct = default);
    Task StopAsync();
}

/// <summary>
/// Manages an embedded Cloudflare Quick Tunnel (cloudflared) process pointing at loopback
/// so phones on 4G/5G or separate Wi-Fi networks can reach Karaoke without router port forwarding.
/// </summary>
public sealed partial class KaraokeTunnelService : IKaraokeTunnelService
{
    private const string CloudflaredDownloadUrl =
        "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";

    [GeneratedRegex(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuickTunnelUrlRegex();

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly object _stateLock = new();

    private Process? _process;
    private CancellationTokenSource? _runCts;
    private string? _publicUrl;
    private bool _isStarting;
    private string _statusText = "Tunnel đang tắt";
    private string? _lastError;
    private bool _disposed;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _process is { HasExited: false } && !string.IsNullOrWhiteSpace(_publicUrl);
        }
    }

    public bool IsStarting
    {
        get { lock (_stateLock) return _isStarting; }
    }

    public string? PublicUrl
    {
        get { lock (_stateLock) return _publicUrl; }
    }

    public string StatusText
    {
        get { lock (_stateLock) return _statusText; }
    }

    public string? LastError
    {
        get { lock (_stateLock) return _lastError; }
    }

    public event EventHandler? StateChanged;

    public static string GetToolsDirectory()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ShowCuePlayer",
            "Tools");

    public static string? ResolveCloudflaredExecutablePath()
    {
        var baseDir = AppContext.BaseDirectory;
        foreach (var candidate in new[]
        {
            Path.Combine(baseDir, "Tools", "cloudflared.exe"),
            Path.Combine(baseDir, "cloudflared.exe"),
            Path.Combine(GetToolsDirectory(), "cloudflared.exe")
        })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var candidate = Path.Combine(dir, "cloudflared.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public static string? TryExtractQuickTunnelUrl(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var match = QuickTunnelUrlRegex().Match(line);
        return match.Success ? match.Value.TrimEnd('/') : null;
    }

    public async Task<string?> StartAsync(int localPort, CancellationToken ct = default)
    {
        if (localPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(localPort));

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return null;

            if (IsRunning && !string.IsNullOrWhiteSpace(PublicUrl))
                return PublicUrl;

            StopProcessInternal();
            UpdateState(publicUrl: null, isStarting: true, statusText: "Đang chuẩn bị Tunnel Internet…", lastError: null);

            var exePath = await EnsureCloudflaredInstalledAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(exePath))
            {
                UpdateState(
                    publicUrl: null,
                    isStarting: false,
                    statusText: "Không tải được cloudflared.exe",
                    lastError: _lastError ?? "Không tìm thấy hoặc không tải được cloudflared.exe");
                return null;
            }

            // Try HTTP/2 first (bypasses strict UDP QUIC blocks on hotel/event routers), then fallback to default QUIC/auto.
            foreach (var extraArgs in new[] { "--protocol http2", string.Empty })
            {
                var url = await TryStartWithProtocolAsync(exePath, localPort, extraArgs, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(url))
                    return url;

                if (ct.IsCancellationRequested || _disposed)
                    break;
            }

            StopProcessInternal();
            UpdateState(
                publicUrl: null,
                isStarting: false,
                statusText: "Không mở được Tunnel Cloudflare",
                lastError: _lastError ?? "Tunnel quá thời gian chờ kết nối ra Internet");
            return null;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            StopProcessInternal();
            UpdateState(publicUrl: null, isStarting: false, statusText: "Tunnel đang tắt", lastError: null);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<string?> EnsureCloudflaredInstalledAsync(CancellationToken ct)
    {
        var existing = ResolveCloudflaredExecutablePath();
        if (!string.IsNullOrWhiteSpace(existing))
            return existing;

        await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            existing = ResolveCloudflaredExecutablePath();
            if (!string.IsNullOrWhiteSpace(existing))
                return existing;

            var toolsDir = GetToolsDirectory();
            Directory.CreateDirectory(toolsDir);
            var targetPath = Path.Combine(toolsDir, "cloudflared.exe");
            var tempPath = targetPath + ".downloading";

            UpdateState(null, true, "Đang tải công cụ Tunnel lần đầu…", null);

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("7zyxMedia/1.4");
            using var resp = await http.GetAsync(CloudflaredDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int lastPercent = -1;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (totalBytes > 0)
                    {
                        var percent = (int)Math.Clamp(received * 100 / totalBytes, 0, 100);
                        if (percent >= lastPercent + 10 || percent == 100)
                        {
                            lastPercent = percent;
                            UpdateState(null, true, $"Đang tải Tunnel ({percent}%)…", null);
                        }
                    }
                }
            }

            if (!IsValidWindowsExecutable(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore */ }
                UpdateState(null, true, "Tệp cloudflared không hợp lệ", "Tệp tải về không phải tệp thực thi Windows hợp lệ.");
                return null;
            }

            File.Move(tempPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            UpdateState(null, true, "Lỗi tải công cụ Tunnel", ex.Message);
            return null;
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    private static bool IsValidWindowsExecutable(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 1_000_000)
                return false;
            Span<byte> magic = stackalloc byte[2];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return fs.Read(magic) == 2 && magic[0] == 'M' && magic[1] == 'Z';
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> TryStartWithProtocolAsync(
        string exePath,
        int localPort,
        string extraArgs,
        CancellationToken ct)
    {
        StopProcessInternal();
        UpdateState(null, true, "Đang kết nối Tunnel ra Internet…", null);

        var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var urlTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var args = string.IsNullOrWhiteSpace(extraArgs)
            ? $"tunnel --url http://127.0.0.1:{localPort} --no-autoupdate"
            : $"tunnel --url http://127.0.0.1:{localPort} --no-autoupdate {extraArgs}";

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Process? proc = null;
        try
        {
            proc = Process.Start(psi);
            if (proc is null)
            {
                _lastError = "Không khởi động được tiến trình cloudflared";
                runCts.Dispose();
                return null;
            }

            lock (_stateLock)
            {
                _process = proc;
                _runCts = runCts;
            }

            void HandleOutputLine(string? line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;

                var foundUrl = TryExtractQuickTunnelUrl(line);
                if (!string.IsNullOrWhiteSpace(foundUrl))
                {
                    urlTcs.TrySetResult(foundUrl);
                    return;
                }

                if (line.Contains("ERR", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed", StringComparison.OrdinalIgnoreCase))
                {
                    lock (_stateLock)
                        _lastError = line.Trim();
                }
            }

            proc.OutputDataReceived += (_, e) => HandleOutputLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleOutputLine(e.Data);
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) =>
            {
                urlTcs.TrySetResult(null);
                bool wasActive;
                lock (_stateLock)
                {
                    wasActive = ReferenceEquals(_process, proc) && !string.IsNullOrWhiteSpace(_publicUrl);
                    if (ReferenceEquals(_process, proc))
                    {
                        _process = null;
                        _publicUrl = null;
                        _isStarting = false;
                        _statusText = wasActive ? "Tunnel đã ngắt kết nối" : _statusText;
                    }
                }
                if (wasActive)
                    StateChanged?.Invoke(this, EventArgs.Empty);
            };

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(22));
            var delayTask = Task.Delay(Timeout.InfiniteTimeSpan, timeoutCts.Token);
            var finished = await Task.WhenAny(urlTcs.Task, delayTask).ConfigureAwait(false);
            if (ReferenceEquals(finished, urlTcs.Task))
            {
                var found = await urlTcs.Task.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    UpdateState(found, false, $"Tunnel sẵn sàng ({found})", null);
                    return found;
                }
            }
        }
        catch (OperationCanceledException)
        {
            StopProcessInternal();
            return null;
        }
        catch (Exception ex)
        {
            lock (_stateLock)
                _lastError = ex.Message;
        }

        StopProcessInternal();
        return null;
    }

    private void StopProcessInternal()
    {
        Process? proc;
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            proc = _process;
            _process = null;
            cts = _runCts;
            _runCts = null;
        }

        try { cts?.Cancel(); } catch { /* ignore */ }
        try { cts?.Dispose(); } catch { /* ignore */ }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { /* ignore */ }
            try { proc.Dispose(); } catch { /* ignore */ }
        }
    }

    private void UpdateState(string? publicUrl, bool isStarting, string statusText, string? lastError)
    {
        lock (_stateLock)
        {
            _publicUrl = publicUrl;
            _isStarting = isStarting;
            _statusText = statusText;
            _lastError = lastError;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopProcessInternal();
        _lifecycleGate.Dispose();
        _downloadGate.Dispose();
    }
}
