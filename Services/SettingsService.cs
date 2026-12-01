using System.Text.Json;
using ShowCuePlayer.Models;

namespace ShowCuePlayer.Services;

/// <summary>Contract for settings persistence.</summary>
public interface ISettingsService
{
    AppSettings Current { get; }
    Task LoadAsync();
    Task SaveAsync();
    Task ReplaceSettingsAsync(AppSettings next);
    Task SaveDebouncedAsync(int delayMs = 400);
    Task FlushPendingSaveAsync();
    Task ExportToFileAsync(string filePath);
    Task<bool> ImportFromFileAsync(string filePath);
    event EventHandler SettingsChanged;
}

public sealed class SettingsService : ISettingsService, IDisposable
{
    private readonly Database.Repositories.ISettingsRepository _repo;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly object _debounceGate = new();
    private CancellationTokenSource? _debounceCts;
    private bool _disposed;
    public AppSettings Current { get; private set; } = new();
    public event EventHandler? SettingsChanged;

    public SettingsService(Database.Repositories.ISettingsRepository repo) => _repo = repo;

    public async Task LoadAsync()
    {
        Current = await _repo.LoadAsync();
        Current.EnsureHotkeys();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task SaveAsync()
    {
        if (_disposed) return;
        CancelPendingDebounce();
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await _repo.SaveAsync(Current).ConfigureAwait(false);
        }
        finally
        {
            _saveLock.Release();
        }
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task FlushPendingSaveAsync()
    {
        bool hadPending;
        lock (_debounceGate)
        {
            hadPending = _debounceCts is not null;
        }
        if (!hadPending || _disposed) return;
        await SaveAsync().ConfigureAwait(false);
    }

    public async Task ReplaceSettingsAsync(AppSettings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Current = next.Clone();
        await SaveAsync().ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions BackupJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public async Task ExportToFileAsync(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        Current.Validate();
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(Current, BackupJsonOptions);
        await File.WriteAllTextAsync(filePath, json);
    }

    public async Task<bool> ImportFromFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;
        var json = await File.ReadAllTextAsync(filePath);
        var imported = JsonSerializer.Deserialize<AppSettings>(json, BackupJsonOptions);
        if (imported is null)
            return false;
        imported.Validate();
        Current = imported;
        await SaveAsync();
        return true;
    }

    public Task SaveDebouncedAsync(int delayMs = 400)
    {
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_debounceGate)
        {
            if (_disposed) return Task.CompletedTask;
            _debounceCts?.Cancel();
            cts = new CancellationTokenSource();
            _debounceCts = cts;
            token = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token);
                if (!token.IsCancellationRequested && !_disposed)
                    await SaveAsync();
            }
            catch (OperationCanceledException)
            {
                // Expected when new change supersedes previous debounce
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error in debounced save: {ex.Message}");
            }
            finally
            {
                lock (_debounceGate)
                {
                    if (ReferenceEquals(_debounceCts, cts))
                        _debounceCts = null;
                }
                cts.Dispose();
            }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    private void CancelPendingDebounce()
    {
        CancellationTokenSource? prev;
        lock (_debounceGate)
        {
            prev = _debounceCts;
            _debounceCts = null;
        }
        if (prev is null) return;
        try
        {
            prev.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Task already completed and disposed this CTS
        }
    }

    public void Dispose()
    {
        lock (_debounceGate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        CancelPendingDebounce();
        _saveLock.Dispose();
    }
}
