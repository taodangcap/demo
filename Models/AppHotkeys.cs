namespace ShowCuePlayer.Models;

public static class HotkeyActions
{
    public const string StopTab = "StopTab";
    public const string StopAll = "StopAll";
    public const string SaveProject = "SaveProject";
    public const string OpenProject = "OpenProject";
    public const string ApplyKaraoke = "ApplyKaraoke";
    public const string ToggleKaraokeOnOff = "ToggleKaraokeOnOff";
    public const string EventMcTalkover = "EventMcTalkover";
    public const string EventBackdrop = "EventBackdrop";
    public const string EventBlackout = "EventBlackout";

    public static IReadOnlyList<(string Id, string Category, string Name)> Catalog { get; } = new[]
    {
        (EventMcTalkover, "Sự kiện", "Bật/tắt 🎤 MC NÓI (hạ êm nhạc nền)"),
        (EventBackdrop, "Sự kiện", "Bật/tắt 🖼 Ảnh nền sự kiện (Backdrop)"),
        (EventBlackout, "Sự kiện", "Bật/tắt ⬛ Tắt đen màn hình (Blackout)"),
        (ToggleKaraokeOnOff, "Karaoke", "Chiếu / ẩn màn hình TV Karaoke"),
        (ApplyKaraoke, "Karaoke", "Tải lại & đồng bộ Karaoke"),
        (StopTab, "An toàn", "Dừng bài Karaoke đang phát"),
        (StopAll, "An toàn", "Dừng bài hát & hiệu ứng"),
        (SaveProject, "Dự án", "Lưu file .7zyx"),
        (OpenProject, "Dự án", "Mở file .7zyx"),
    };

    public static IReadOnlySet<string> SupportedIds { get; } = Catalog
        .Select(action => action.Id)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static Dictionary<string, string> CreateDefaults() => new(StringComparer.OrdinalIgnoreCase)
    {
        [EventMcTalkover] = "F9",
        [EventBackdrop] = "F10",
        [EventBlackout] = "F11",
        [StopTab] = "Escape",
        [StopAll] = "Shift+Escape",
        [SaveProject] = "Ctrl+S",
        [OpenProject] = "Ctrl+O",
        [ApplyKaraoke] = "Ctrl+Return",
        [ToggleKaraokeOnOff] = "Ctrl+K",
    };
}
