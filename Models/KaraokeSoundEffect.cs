using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json.Serialization;

namespace ShowCuePlayer.Models;

/// <summary>Một nút âm thanh tùy chỉnh trên soundboard Karaoke.</summary>
public sealed partial class KaraokeSoundEffect : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private string _name = "Hiệu ứng";

    [ObservableProperty]
    private string _filePath = string.Empty;

    [ObservableProperty]
    private bool _loop;

    /// <summary>Per-effect gain (0..1), multiplied by the Karaoke master volume.</summary>
    [ObservableProperty]
    private double _volume = 1.0;

    /// <summary>Global hotkey in OBS-style format, for example Ctrl+Shift+F1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotkeyDisplay))]
    private string _hotkeyText = string.Empty;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isPlaying;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isPaused;

    [ObservableProperty]
    [property: JsonIgnore]
    private double _durationSeconds;

    [JsonIgnore]
    public string HotkeyDisplay => string.IsNullOrWhiteSpace(HotkeyText)
        ? string.Empty
        : $"⌨ {HotkeyText}";
}
