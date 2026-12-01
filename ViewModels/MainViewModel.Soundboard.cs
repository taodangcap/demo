using Microsoft.Extensions.DependencyInjection;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using System.Collections.ObjectModel;

namespace ShowCuePlayer.ViewModels;

public sealed partial class MainViewModel
{
    private CancellationTokenSource? _soundboardDurationCts;

    /// <summary>Live observable collection of Soundboard pads synchronized with Settings.</summary>
    public ObservableCollection<KaraokeSoundEffect> SoundEffects { get; } = new();

    public bool HasSoundEffects => SoundEffects.Count > 0;
    public string SoundEffectCountText => $"{SoundEffects.Count}";

    public event Action<string>? SoundEffectHotkeyPressed;

    /// <summary>Synchronizes the observable SoundEffects board with Settings without churning unchanged references.</summary>
    public void SyncSoundEffectsFromSettings()
    {
        var effects = Settings.Current.KaraokeSoundEffects;
        bool sameOrder = SoundEffects.Count == effects.Count;
        if (sameOrder)
        {
            for (int i = 0; i < effects.Count; i++)
            {
                if (!ReferenceEquals(SoundEffects[i], effects[i]))
                {
                    sameOrder = false;
                    break;
                }
            }
        }

        if (!sameOrder)
        {
            SoundEffects.Clear();
            foreach (var effect in effects)
                SoundEffects.Add(effect);
        }

        OnPropertyChanged(nameof(HasSoundEffects));
        OnPropertyChanged(nameof(SoundEffectCountText));
        _ = PopulateMissingSoundEffectDurationsAsync();
    }

    /// <summary>Updates live playback progress (0..1) and position/duration readouts on a pad.</summary>
    public void UpdateSoundEffectLiveProgress(KaraokeSoundEffect effect, double positionSeconds, double durationSeconds)
    {
        var effectiveDuration = Math.Max(effect.DurationSeconds, durationSeconds);
        effect.UpdatePlaybackProgress(positionSeconds, effectiveDuration);
    }

    /// <summary>Resets playback state and progress bar fill cleanly when a pad stops or ends.</summary>
    public void ResetSoundEffectProgress(KaraokeSoundEffect effect)
    {
        effect.IsPlaying = false;
        effect.IsPaused = false;
        effect.PositionSeconds = 0;
        effect.PlaybackProgress = 0;
    }

    /// <summary>Probes missing durations asynchronously so newly added or saved pads show their duration before first click.</summary>
    public async Task PopulateMissingSoundEffectDurationsAsync()
    {
        var candidates = Settings.Current.KaraokeSoundEffects
            .Where(e => e.DurationSeconds <= 0 && !string.IsNullOrWhiteSpace(e.FilePath) && File.Exists(e.FilePath))
            .ToArray();
        if (candidates.Length == 0) return;

        var prev = _soundboardDurationCts;
        var cts = new CancellationTokenSource();
        _soundboardDurationCts = cts;
        prev?.Cancel();
        prev?.Dispose();

        var metadata = _services.GetService<IMetadataService>() ?? new MetadataService();
        try
        {
            foreach (var effect in candidates)
            {
                if (cts.Token.IsCancellationRequested) return;
                var meta = await metadata.ReadAsync(effect.FilePath).ConfigureAwait(false);
                if (cts.Token.IsCancellationRequested || meta.DurationSeconds <= 0) continue;

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        if (effect.DurationSeconds <= 0)
                            effect.DurationSeconds = meta.DurationSeconds;
                    });
                }
                else if (effect.DurationSeconds <= 0)
                {
                    effect.DurationSeconds = meta.DurationSeconds;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { /* metadata probe is best-effort */ }
    }

    /// <summary>Validates a requested global hotkey against app hotkeys, cues, and other soundboard pads.</summary>
    public string? GetSoundEffectHotkeyConflict(KaraokeSoundEffect effect, string requested)
    {
        if (!Helpers.HotkeyUtil.TryParse(requested, out var key, out var modifiers))
            return "Tổ hợp phím không hợp lệ.";

        var configured = Settings.Current.Hotkeys.FirstOrDefault(pair =>
            !string.IsNullOrWhiteSpace(pair.Value)
            && string.Equals(pair.Value, requested, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(configured.Key))
        {
            var actionName = HotkeyActions.Catalog
                .FirstOrDefault(item => string.Equals(item.Id, configured.Key, StringComparison.OrdinalIgnoreCase)).Name;
            return $"Phím '{requested}' đã được dùng cho: {actionName ?? configured.Key}.";
        }

        Guid.TryParse(effect.Id, out var effectId);
        var registration = HotkeyService.GetAll().FirstOrDefault(item =>
            item.CueId != effectId
            && item.Key == key
            && item.Modifiers == modifiers);
        if (registration is not null)
        {
            var otherEffect = Settings.Current.KaraokeSoundEffects.FirstOrDefault(item =>
                Guid.TryParse(item.Id, out var id) && id == registration.CueId);
            return otherEffect is not null
                ? $"Phím '{requested}' đã gán cho hiệu ứng: {otherEffect.Name}."
                : $"Phím '{requested}' đã gán cho một cue khác.";
        }

        return null;
    }

    private static List<KaraokeSoundEffect> CloneKaraokeSoundEffects(
        IEnumerable<KaraokeSoundEffect> effects)
        => effects.Select(effect => new KaraokeSoundEffect
        {
            Id = effect.Id,
            Name = effect.Name,
            FilePath = effect.FilePath,
            Loop = effect.Loop,
            Volume = effect.Volume,
            HotkeyText = effect.HotkeyText
        }).ToList();
}
