using ShowCuePlayer.Models;
using System.Text.Json;

namespace ShowCuePlayer.Services;

/// <summary>Contract for saving/loading .7zyx project files.</summary>
public interface IProjectService
{
    ProjectModel Current { get; }
    string? CurrentFilePath { get; }
    string? DefaultAutoSavePath { get; }
    Task<ProjectModel> NewProjectAsync();
    Task<ProjectModel?> OpenAsync(string filePath);
    Task SaveAsync(string? filePath = null);
    Task SaveAsAsync(string filePath);
    void EnsureTargetFilePath(string? fallbackPath = null);
    event EventHandler ProjectChanged;
}

public sealed class ProjectService : IProjectService, IDisposable
{
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public ProjectService() : this(null)
    {
    }

    public ProjectService(string? defaultAutoSavePath)
    {
        DefaultAutoSavePath = string.IsNullOrWhiteSpace(defaultAutoSavePath)
            ? null
            : Path.GetFullPath(defaultAutoSavePath);
    }

    public static string GetDefaultAutoSavePath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, "ShowCuePlayer", "autosave.7zyx");
    }

    public ProjectModel Current { get; private set; } = new();
    public string? CurrentFilePath { get; private set; }
    public string? DefaultAutoSavePath { get; }
    public event EventHandler? ProjectChanged;

    public void EnsureTargetFilePath(string? fallbackPath = null)
    {
        if (!string.IsNullOrWhiteSpace(CurrentFilePath))
            return;

        var candidate = !string.IsNullOrWhiteSpace(fallbackPath)
            ? fallbackPath
            : DefaultAutoSavePath;
        if (string.IsNullOrWhiteSpace(candidate))
            return;

        CurrentFilePath = Path.GetFullPath(candidate);
        Current.FilePath = CurrentFilePath;
    }

    public Task<ProjectModel> NewProjectAsync()
    {
        Current = new ProjectModel { Name = "Untitled Project" };
        CurrentFilePath = DefaultAutoSavePath;
        ProjectChanged?.Invoke(this, EventArgs.Empty);
        return Task.FromResult(Current);
    }

    public async Task<ProjectModel?> OpenAsync(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            var json = await File.ReadAllTextAsync(filePath).ConfigureAwait(false);
            ProjectModel? project;
            try
            {
                project = JsonSerializer.Deserialize<ProjectModel>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
            if (project is null) return null;
            project.Cues ??= new List<CueModel>();
            project.Playlists ??= new List<PlaylistModel>();
            project.Settings ??= new AppSettings();
            project.Settings.Validate();
            project.KaraokeState?.Normalize();
            project.ShowStageCues ??= new List<ShowStageCueItem>();
            foreach (var cue in project.ShowStageCues)
                cue?.Normalize();
            project.SlideItems ??= new List<ShowSlideItem>();
            foreach (var slide in project.SlideItems)
                slide?.Normalize();
            project.SlideSettings ??= new ShowSlideDeckSettings();
            project.SlideSettings.Normalize();
            project.FilePath = filePath;
            Current = project;
            CurrentFilePath = filePath;
        }
        finally
        {
            _saveLock.Release();
        }
        ProjectChanged?.Invoke(this, EventArgs.Empty);
        return Current;
    }

    public async Task SaveAsync(string? filePath = null)
    {
        var path = filePath ?? CurrentFilePath;
        if (string.IsNullOrEmpty(path)) return;
        await SaveAsAsync(path).ConfigureAwait(false);
    }

    public async Task SaveAsAsync(string filePath)
    {
        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Current.DateModified = DateTime.UtcNow;
            Current.FilePath = filePath;
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            var fullPath = Path.GetFullPath(filePath);
            var directory = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidOperationException("Project path has no parent directory.");
            Directory.CreateDirectory(directory);

            var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }

            CurrentFilePath = filePath;
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _saveLock.Dispose();
    }
}
