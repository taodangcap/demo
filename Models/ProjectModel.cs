using System.Text.Json.Nodes;

namespace ShowCuePlayer.Models;

/// <summary>
/// Persisted web Karaoke queue, playback history, search history and saved playlists inside .7zyx.
/// </summary>
public sealed class KaraokeSessionSnapshot
{
    public JsonNode? CurrentSong { get; set; }
    public List<JsonNode> Queue { get; set; } = new();
    public List<JsonNode> WatchHistory { get; set; } = new();
    public List<string> SearchHistory { get; set; } = new();
    public List<JsonNode> SavedPlaylists { get; set; } = new();
    public List<JsonNode> Favorites { get; set; } = new();
    public string QueueMode { get; set; } = "fifo";
    public bool AutoPlayNext { get; set; } = true;
    public bool ShowStandbyQr { get; set; } = true;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public KaraokeSessionSnapshot Clone()
    {
        return new KaraokeSessionSnapshot
        {
            CurrentSong = CurrentSong?.DeepClone(),
            Queue = CloneNodes(Queue),
            WatchHistory = CloneNodes(WatchHistory),
            SearchHistory = (SearchHistory ?? new List<string>())
                .Where(static item => !string.IsNullOrWhiteSpace(item))
                .Select(static item => item.Trim())
                .Distinct(StringComparer.Ordinal)
                .Take(30)
                .ToList(),
            SavedPlaylists = CloneNodes(SavedPlaylists),
            Favorites = CloneNodes(Favorites),
            QueueMode = string.Equals(QueueMode, "round_robin", StringComparison.OrdinalIgnoreCase)
                ? "round_robin"
                : "fifo",
            AutoPlayNext = AutoPlayNext,
            ShowStandbyQr = ShowStandbyQr,
            UpdatedAtUtc = UpdatedAtUtc
        };
    }

    public void Normalize()
    {
        Queue = CloneNodes(Queue);
        WatchHistory = CloneNodes(WatchHistory);
        SearchHistory = (SearchHistory ?? new List<string>())
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .Select(static item => item.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(30)
            .ToList();
        SavedPlaylists = CloneNodes(SavedPlaylists);
        Favorites = CloneNodes(Favorites);
        QueueMode = string.Equals(QueueMode, "round_robin", StringComparison.OrdinalIgnoreCase)
            ? "round_robin"
            : "fifo";
    }

    private static List<JsonNode> CloneNodes(IEnumerable<JsonNode>? nodes)
    {
        var result = new List<JsonNode>();
        if (nodes is null) return result;
        foreach (var node in nodes)
        {
            var copy = node?.DeepClone();
            if (copy is not null)
                result.Add(copy);
        }
        return result;
    }
}

/// <summary>
/// Root project file model. Serialized to/from .7zyx (JSON).
/// Contains everything needed to fully restore a session.
/// </summary>
public class ProjectModel
{
    public string Version { get; set; } = "1.1.0";
    public string Name { get; set; } = "Untitled Project";
    public DateTime DateCreated { get; set; } = DateTime.UtcNow;
    public DateTime DateModified { get; set; } = DateTime.UtcNow;
    public List<CueModel> Cues { get; set; } = new List<CueModel>();
    public List<PlaylistModel> Playlists { get; set; } = new List<PlaylistModel>();
    public AppSettings Settings { get; set; } = new();
    /// <summary>True when full AppSettings were explicitly captured into this .7zyx file.</summary>
    public bool HasSavedSettings { get; set; }
    /// <summary>
    /// Null với project cũ chưa từng lưu Soundboard; danh sách rỗng nghĩa là
    /// project mới chủ động lưu một Soundboard không có hiệu ứng.
    /// </summary>
    public List<KaraokeSoundEffect>? KaraokeSoundEffects { get; set; }
    /// <summary>Backup of web-side shared sound effects (/api/effects).</summary>
    public JsonNode? WebSoundEffects { get; set; }
    /// <summary>Full Karaoke queue, watch history, search history and custom playlists.</summary>
    public KaraokeSessionSnapshot? KaraokeState { get; set; }
    /// <summary>Plan 4 Video/Audio Show Cues and Intro/Sponsor clips.</summary>
    public List<ShowStageCueItem> ShowStageCues { get; set; } = new();
    /// <summary>Auto-advance sequentially through Video Cues when one finishes.</summary>
    public bool VideoCueAutoNext { get; set; }
    /// <summary>Program Slideshow deck image/video items.</summary>
    public List<ShowSlideItem> SlideItems { get; set; } = new();
    /// <summary>Program Slideshow deck timing/loop configuration.</summary>
    public ShowSlideDeckSettings SlideSettings { get; set; } = new();
    public string? ActivePlaylistId { get; set; }
    public string FilePath { get; set; } = string.Empty;
}
