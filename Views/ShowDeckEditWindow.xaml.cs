using FontAwesome.Sharp;
using ShowCuePlayer.Helpers;
using ShowCuePlayer.Models;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ShowCuePlayer.Views;

/// <summary>
/// Dual-mode Obsidian Studio modal for silently previewing and editing a Show Cue
/// (trim In/Out, category tag, accent color, global hotkey, volume/fade, notes)
/// or a Program Slide item (title, TV lower-third caption, per-slide duration override).
/// </summary>
public partial class ShowDeckEditWindow : Window
{
    private readonly ShowStageCueItem? _cue;
    private readonly ShowSlideItem? _slide;
    private readonly Func<ShowStageCueItem, string, string?>? _hotkeyConflictChecker;
    private readonly DispatcherTimer _previewTimer;

    private string _selectedAccentColorHex = string.Empty;
    private double _previewDurationSeconds;
    private bool _isPreviewLoaded;
    private bool _isPreviewPlaying;
    private bool _isDraggingSeekSlider;
    private bool _suppressTrimBoxSync;
    private bool _isPreviewClosed;

    public ShowDeckEditWindow(
        ShowStageCueItem cue,
        Func<ShowStageCueItem, string, string?>? hotkeyConflictChecker = null)
    {
        InitializeComponent();
        _cue = cue ?? throw new ArgumentNullException(nameof(cue));
        _hotkeyConflictChecker = hotkeyConflictChecker;
        _previewTimer = CreatePreviewTimer();
        PopulateCueEditor(cue);
        PreviewKeyDown += Window_PreviewKeyDown;
    }

    public ShowDeckEditWindow(ShowSlideItem slide)
    {
        InitializeComponent();
        _slide = slide ?? throw new ArgumentNullException(nameof(slide));
        _previewTimer = CreatePreviewTimer();
        PopulateSlideEditor(slide);
        PreviewKeyDown += Window_PreviewKeyDown;
    }

    private DispatcherTimer CreatePreviewTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += PreviewTimer_Tick;
        return timer;
    }

    private void PopulateCueEditor(ShowStageCueItem cue)
    {
        TxtDialogTitle.Text = "XEM TRƯỚC & CHỈNH SỬA SHOW CUE";
        TxtModeBadge.Text = "SILENT PREVIEW";
        HeaderIcon.Icon = cue.IsAudioCue ? IconChar.Music : IconChar.Cut;
        TxtMediaTypeChip.Text = cue.IsAudioCue ? "AUDIO" : "VIDEO";

        CueFieldsPanel.Visibility = Visibility.Visible;
        SlideFieldsPanel.Visibility = Visibility.Collapsed;
        TrimActionsBar.Visibility = Visibility.Visible;
        TransportPanel.Visibility = Visibility.Visible;
        ChkReturnToKaraoke.Visibility = cue.IsVideoCue ? Visibility.Visible : Visibility.Collapsed;

        TxtCueName.Text = cue.Name;
        var categories = new List<string>
        {
            "(Mặc định)",
            "INTRO",
            "TIỆC",
            "QUẢNG CÁO",
            "JINGLE",
            "VOICE-OFF",
            "NHẠC NỀN",
            "KHAI MẠC",
            "CHÚC MỪNG"
        };
        var currentCat = cue.Category?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(currentCat) && !categories.Contains(currentCat, StringComparer.OrdinalIgnoreCase))
            categories.Add(currentCat);
        CmbCueCategory.ItemsSource = categories;
        CmbCueCategory.SelectedItem = string.IsNullOrEmpty(currentCat)
            ? "(Mặc định)"
            : categories.FirstOrDefault(c => c.Equals(currentCat, StringComparison.OrdinalIgnoreCase)) ?? currentCat;
        SelectColorSwatch(cue.AccentColorHex);
        TxtCueHotkey.Text = cue.HotkeyText;
        UpdateHotkeyConflictBanner(cue.HotkeyText);

        _suppressTrimBoxSync = true;
        TxtStartSeconds.Text = cue.StartSeconds > 0
            ? cue.StartSeconds.ToString("0.##", CultureInfo.InvariantCulture)
            : "0";
        TxtEndSeconds.Text = cue.EndSeconds > 0
            ? cue.EndSeconds.ToString("0.##", CultureInfo.InvariantCulture)
            : "0";
        _suppressTrimBoxSync = false;

        SldCueVolume.Value = Math.Clamp(cue.Volume, 0, 1);
        TxtCueVolumePct.Text = $"{Math.Round(SldCueVolume.Value * 100):0}%";
        TxtFadeInMs.Text = Math.Round(cue.FadeInSeconds * 1000).ToString("0", CultureInfo.InvariantCulture);
        TxtFadeOutMs.Text = Math.Round(cue.FadeOutSeconds * 1000).ToString("0", CultureInfo.InvariantCulture);
        ChkCueLoop.IsChecked = cue.Loop;
        ChkReturnToKaraoke.IsChecked = cue.ReturnToKaraokeOnEnd;
        TxtCueNotes.Text = cue.Notes;
        TxtFilePathFooter.Text = cue.FilePath;

        _previewDurationSeconds = cue.DurationSeconds;
        RefreshTrimPreviewSummary();

        if (cue.IsAudioCue)
        {
            AudioPreviewCard.Visibility = Visibility.Visible;
            TxtAudioStageName.Text = string.IsNullOrWhiteSpace(cue.Name) ? "Audio Cue" : cue.Name;
        }

        LoadMediaPreview(cue.FilePath, cue.StartSeconds, isAudioOnly: cue.IsAudioCue, isImageOnly: false);
    }

    private void PopulateSlideEditor(ShowSlideItem slide)
    {
        TxtDialogTitle.Text = "CHỈNH SỬA SLIDE & CHÚ THÍCH TV";
        TxtModeBadge.Text = slide.IsVideoSlide ? "VIDEO SLIDE" : "IMAGE SLIDE";
        HeaderIcon.Icon = slide.IsVideoSlide ? IconChar.Film : IconChar.Image;
        TxtMediaTypeChip.Text = slide.IsVideoSlide ? "VIDEO SLIDE" : "ẢNH 16:9";

        CueFieldsPanel.Visibility = Visibility.Collapsed;
        SlideFieldsPanel.Visibility = Visibility.Visible;
        TrimActionsBar.Visibility = Visibility.Collapsed;

        SlideKindIcon.Icon = slide.IsVideoSlide ? IconChar.Video : IconChar.Image;
        TxtSlideKindSummary.Text = slide.IsVideoSlide
            ? $"Slide #{slide.SlideNumber} · Video Clip (tự chuyển khi phát xong)"
            : $"Slide #{slide.SlideNumber} · Ảnh trình chiếu sân khấu";
        SlideDurationOverridePanel.Visibility = slide.IsVideoSlide ? Visibility.Collapsed : Visibility.Visible;

        TxtSlideTitle.Text = slide.Title;
        TxtSlideCaption.Text = slide.Caption;
        TxtSlideDurationOverride.Text = slide.DurationOverrideSeconds > 0
            ? slide.DurationOverrideSeconds.ToString("0.#", CultureInfo.InvariantCulture)
            : "0";
        TxtFilePathFooter.Text = slide.FilePath;
        UpdateLiveCaptionPreview(slide.Caption);

        if (slide.IsVideoSlide)
        {
            TransportPanel.Visibility = Visibility.Visible;
            BtnPreviewMute.IsChecked = true;
            TxtTrimPreviewSummary.Text = "Video Slide · Chạy hết clip";
            LoadMediaPreview(slide.FilePath, 0, isAudioOnly: false, isImageOnly: false);
        }
        else
        {
            TransportPanel.Visibility = Visibility.Collapsed;
            LoadMediaPreview(slide.FilePath, 0, isAudioOnly: false, isImageOnly: true);
        }
    }

    private void LoadMediaPreview(string filePath, double initialSeconds, bool isAudioOnly, bool isImageOnly)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            AudioPreviewCard.Visibility = Visibility.Collapsed;
            MissingFileNotice.Visibility = Visibility.Visible;
            return;
        }

        if (isImageOnly)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(filePath, UriKind.Absolute);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 960;
                bitmap.EndInit();
                bitmap.Freeze();
                PreviewImage.Source = bitmap;
                PreviewImage.Visibility = Visibility.Visible;
            }
            catch
            {
                MissingFileNotice.Visibility = Visibility.Visible;
            }
            return;
        }

        try
        {
            PreviewPlayer.Visibility = isAudioOnly ? Visibility.Collapsed : Visibility.Visible;
            PreviewPlayer.Volume = SldCueVolume?.Value ?? 0.85;
            PreviewPlayer.IsMuted = BtnPreviewMute.IsChecked == true;
            PreviewPlayer.Source = new Uri(filePath, UriKind.Absolute);
            PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, initialSeconds));
            // Pause after pre-rolling frame 0 so the first frame shows cleanly when silent preview opens.
            PreviewPlayer.Play();
            PreviewPlayer.Pause();
            _isPreviewPlaying = false;
            UpdatePlayButtonVisual();
        }
        catch
        {
            PreviewPlayer.Visibility = Visibility.Collapsed;
            AudioPreviewCard.Visibility = Visibility.Collapsed;
            MissingFileNotice.Visibility = Visibility.Visible;
        }
    }

    private void PreviewPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_isPreviewClosed) return;
        _isPreviewLoaded = true;
        if (PreviewPlayer.NaturalDuration.HasTimeSpan)
            _previewDurationSeconds = PreviewPlayer.NaturalDuration.TimeSpan.TotalSeconds;

        var startSec = ParseNonNegativeDouble(TxtStartSeconds.Text);
        if (startSec > 0 && (_previewDurationSeconds <= 0 || startSec < _previewDurationSeconds))
            PreviewPlayer.Position = TimeSpan.FromSeconds(startSec);

        RefreshTrimPreviewSummary();
        UpdateTimeReadout();
    }

    private void PreviewPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        StopPreviewPlayback(seekToTrimIn: true);
    }

    private void PreviewPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _isPreviewLoaded = false;
        _previewTimer.Stop();
        PreviewPlayer.Visibility = Visibility.Collapsed;
        AudioPreviewCard.Visibility = Visibility.Collapsed;
        MissingFileNotice.Visibility = Visibility.Visible;
    }

    private void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        if (_isPreviewClosed || !_isPreviewLoaded || _isDraggingSeekSlider) return;

        var pos = PreviewPlayer.Position.TotalSeconds;
        var outSec = _cue is not null ? ParseNonNegativeDouble(TxtEndSeconds.Text) : 0;
        if (outSec > 0 && pos >= outSec && _isPreviewPlaying)
        {
            StopPreviewPlayback(seekToTrimIn: true);
            return;
        }

        UpdateTimeReadout();
    }

    private void UpdateTimeReadout()
    {
        var total = _previewDurationSeconds > 0
            ? _previewDurationSeconds
            : (_cue?.DurationSeconds ?? 0);
        var pos = _isPreviewLoaded ? PreviewPlayer.Position.TotalSeconds : ParseNonNegativeDouble(TxtStartSeconds.Text);
        if (total > 0)
            pos = Math.Clamp(pos, 0, total);

        var formatted = $"{ShowStageCueItem.FormatCompactTime(pos)} / {ShowStageCueItem.FormatCompactTime(total)}";
        TxtPreviewTime.Text = formatted;
        TxtAudioStageTime.Text = formatted;

        if (!_isDraggingSeekSlider)
        {
            PreviewSeekSlider.Value = total > 0 ? Math.Clamp(pos / total * 100.0, 0, 100) : 0;
        }
    }

    private void BtnPreviewPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_isPreviewPlaying)
        {
            PreviewPlayer.Pause();
            _isPreviewPlaying = false;
            _previewTimer.Stop();
        }
        else
        {
            var startSec = _cue is not null ? ParseNonNegativeDouble(TxtStartSeconds.Text) : 0;
            var endSec = _cue is not null ? ParseNonNegativeDouble(TxtEndSeconds.Text) : 0;
            var pos = PreviewPlayer.Position.TotalSeconds;
            if ((startSec > 0 && pos < startSec) || (endSec > startSec && pos >= endSec))
                PreviewPlayer.Position = TimeSpan.FromSeconds(startSec);

            PreviewPlayer.Play();
            _isPreviewPlaying = true;
            _previewTimer.Start();
        }
        UpdatePlayButtonVisual();
    }

    private void BtnPreviewStop_Click(object sender, RoutedEventArgs e)
    {
        StopPreviewPlayback(seekToTrimIn: true);
    }

    private void StopPreviewPlayback(bool seekToTrimIn)
    {
        _previewTimer.Stop();
        _isPreviewPlaying = false;
        try
        {
            PreviewPlayer.Pause();
            if (seekToTrimIn)
            {
                var startSec = _cue is not null ? ParseNonNegativeDouble(TxtStartSeconds.Text) : 0;
                PreviewPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, startSec));
            }
        }
        catch
        {
            // ignore preview element teardown
        }
        UpdatePlayButtonVisual();
        UpdateTimeReadout();
    }

    private void UpdatePlayButtonVisual()
    {
        PreviewPlayIcon.Icon = _isPreviewPlaying ? IconChar.Pause : IconChar.Play;
        PreviewPlayText.Text = _isPreviewPlaying ? "Tạm dừng" : "Phát thử";
    }

    private void BtnPreviewMute_Changed(object sender, RoutedEventArgs e)
    {
        if (PreviewPlayer is null || PreviewMuteIcon is null) return;
        var muted = BtnPreviewMute.IsChecked == true;
        PreviewPlayer.IsMuted = muted;
        PreviewMuteIcon.Icon = muted ? IconChar.VolumeMute : IconChar.VolumeUp;
    }

    private void PreviewSeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingSeekSlider = true;
    }

    private void PreviewSeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSeekSlider) return;
        _isDraggingSeekSlider = false;
        SeekPreviewFromSlider();
    }

    private void PreviewSeekSlider_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingSeekSlider) return;
        _isDraggingSeekSlider = false;
        SeekPreviewFromSlider();
    }

    private void PreviewSeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isDraggingSeekSlider) return;
        SeekPreviewFromSlider();
    }

    private void SeekPreviewFromSlider()
    {
        var total = _previewDurationSeconds > 0 ? _previewDurationSeconds : (_cue?.DurationSeconds ?? 0);
        if (total <= 0) return;

        var target = Math.Clamp(PreviewSeekSlider.Value / 100.0 * total, 0, total);
        try
        {
            PreviewPlayer.Position = TimeSpan.FromSeconds(target);
        }
        catch
        {
            // ignore
        }
        var formatted = $"{ShowStageCueItem.FormatCompactTime(target)} / {ShowStageCueItem.FormatCompactTime(total)}";
        TxtPreviewTime.Text = formatted;
        TxtAudioStageTime.Text = formatted;
    }

    private void BtnSetCueIn_Click(object sender, RoutedEventArgs e)
    {
        var pos = Math.Max(0, Math.Round(PreviewPlayer.Position.TotalSeconds, 1));
        var currentOut = ParseNonNegativeDouble(TxtEndSeconds.Text);
        if (currentOut > 0 && pos >= currentOut)
            TxtEndSeconds.Text = "0";

        _suppressTrimBoxSync = true;
        TxtStartSeconds.Text = pos.ToString("0.#", CultureInfo.InvariantCulture);
        _suppressTrimBoxSync = false;
        RefreshTrimPreviewSummary();
    }

    private void BtnSetCueOut_Click(object sender, RoutedEventArgs e)
    {
        var pos = Math.Max(0, Math.Round(PreviewPlayer.Position.TotalSeconds, 1));
        var currentIn = ParseNonNegativeDouble(TxtStartSeconds.Text);
        if (pos <= currentIn + 0.1) return;

        _suppressTrimBoxSync = true;
        TxtEndSeconds.Text = pos.ToString("0.#", CultureInfo.InvariantCulture);
        _suppressTrimBoxSync = false;
        RefreshTrimPreviewSummary();
    }

    private void BtnResetTrim_Click(object sender, RoutedEventArgs e)
    {
        _suppressTrimBoxSync = true;
        TxtStartSeconds.Text = "0";
        TxtEndSeconds.Text = "0";
        _suppressTrimBoxSync = false;
        RefreshTrimPreviewSummary();
    }

    private void TrimNumericBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTrimBoxSync) return;
        RefreshTrimPreviewSummary();
    }

    private void RefreshTrimPreviewSummary()
    {
        if (_cue is null || TxtTrimPreviewSummary is null) return;
        var startSec = ParseNonNegativeDouble(TxtStartSeconds.Text);
        var endSec = ParseNonNegativeDouble(TxtEndSeconds.Text);
        var total = _previewDurationSeconds > 0 ? _previewDurationSeconds : _cue.DurationSeconds;

        if (startSec <= 0.05 && endSec <= startSec + 0.05)
        {
            TxtTrimPreviewSummary.Text = total > 0
                ? $"Phát toàn bộ ({ShowStageCueItem.FormatCompactTime(total)})"
                : "Phát toàn bộ file";
            return;
        }

        var effectiveEnd = endSec > startSec + 0.05 ? endSec : total;
        var span = effectiveEnd > startSec ? effectiveEnd - startSec : 0;
        var endLabel = effectiveEnd > 0 ? ShowStageCueItem.FormatCompactTime(effectiveEnd) : "hết";
        TxtTrimPreviewSummary.Text = span > 0
            ? $"Cắt: {ShowStageCueItem.FormatCompactTime(startSec)} -> {endLabel} ({ShowStageCueItem.FormatCompactTime(span)})"
            : $"Từ: {ShowStageCueItem.FormatCompactTime(startSec)} -> {endLabel}";
    }

    private void SldCueVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtCueVolumePct is not null)
            TxtCueVolumePct.Text = $"{Math.Round(e.NewValue * 100):0}%";
        if (PreviewPlayer is not null)
            PreviewPlayer.Volume = Math.Clamp(e.NewValue, 0, 1);
    }

    private void SelectColorSwatch(string? hex)
    {
        var normalized = hex?.Trim() ?? string.Empty;
        _selectedAccentColorHex = normalized;

        if (string.Equals(normalized, "#3B82F6", StringComparison.OrdinalIgnoreCase)) SwatchBlue.IsChecked = true;
        else if (string.Equals(normalized, "#10B981", StringComparison.OrdinalIgnoreCase)) SwatchEmerald.IsChecked = true;
        else if (string.Equals(normalized, "#F59E0B", StringComparison.OrdinalIgnoreCase)) SwatchAmber.IsChecked = true;
        else if (string.Equals(normalized, "#8B5CF6", StringComparison.OrdinalIgnoreCase)) SwatchViolet.IsChecked = true;
        else if (string.Equals(normalized, "#EF4444", StringComparison.OrdinalIgnoreCase)) SwatchRose.IsChecked = true;
        else SwatchNone.IsChecked = true;
    }

    private void Swatch_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.RadioButton { Tag: string hex })
            _selectedAccentColorHex = hex;
    }

    private void TxtCueHotkey_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.Back or Key.Delete)
        {
            TxtCueHotkey.Text = string.Empty;
            UpdateHotkeyConflictBanner(string.Empty);
            return;
        }

        if (key == Key.Escape)
            return;

        var formatted = HotkeyUtil.Format(key, Keyboard.Modifiers);
        if (string.IsNullOrWhiteSpace(formatted))
            return;

        TxtCueHotkey.Text = formatted;
        UpdateHotkeyConflictBanner(formatted);
    }

    private void BtnClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        TxtCueHotkey.Text = string.Empty;
        UpdateHotkeyConflictBanner(string.Empty);
    }

    private void UpdateHotkeyConflictBanner(string hotkey)
    {
        if (_cue is null || _hotkeyConflictChecker is null || string.IsNullOrWhiteSpace(hotkey))
        {
            TxtHotkeyConflict.Visibility = Visibility.Collapsed;
            TxtHotkeyConflict.Text = string.Empty;
            return;
        }

        var conflict = _hotkeyConflictChecker(_cue, hotkey);
        if (string.IsNullOrWhiteSpace(conflict))
        {
            TxtHotkeyConflict.Visibility = Visibility.Collapsed;
            TxtHotkeyConflict.Text = string.Empty;
        }
        else
        {
            TxtHotkeyConflict.Text = conflict;
            TxtHotkeyConflict.Visibility = Visibility.Visible;
        }
    }

    private void TxtSlideCaption_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateLiveCaptionPreview(TxtSlideCaption.Text);
    }

    private void UpdateLiveCaptionPreview(string? caption)
    {
        if (PreviewCaptionBadge is null || PreviewCaptionText is null) return;
        var text = caption?.Trim() ?? string.Empty;
        PreviewCaptionText.Text = text;
        PreviewCaptionBadge.Visibility = string.IsNullOrEmpty(text)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (_cue is not null)
        {
            var hotkey = TxtCueHotkey.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(hotkey) && _hotkeyConflictChecker is not null)
            {
                var conflict = _hotkeyConflictChecker(_cue, hotkey);
                if (!string.IsNullOrWhiteSpace(conflict))
                {
                    UpdateHotkeyConflictBanner(hotkey);
                    return;
                }
            }

            if (!string.IsNullOrWhiteSpace(TxtCueName.Text))
                _cue.Name = TxtCueName.Text.Trim();

            var selectedCat = CmbCueCategory.SelectedItem as string ?? string.Empty;
            _cue.Category = selectedCat == "(Mặc định)" ? string.Empty : selectedCat.Trim();
            _cue.AccentColorHex = _selectedAccentColorHex;
            _cue.HotkeyText = hotkey;
            _cue.StartSeconds = ParseNonNegativeDouble(TxtStartSeconds.Text);
            var endSec = ParseNonNegativeDouble(TxtEndSeconds.Text);
            _cue.EndSeconds = endSec > _cue.StartSeconds + 0.05 ? endSec : 0;
            _cue.Volume = Math.Clamp(SldCueVolume.Value, 0, 1);

            if (int.TryParse(TxtFadeInMs.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fadeIn))
                _cue.FadeInSeconds = Math.Clamp(fadeIn, 0, 10000) / 1000.0;
            if (int.TryParse(TxtFadeOutMs.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fadeOut))
                _cue.FadeOutSeconds = Math.Clamp(fadeOut, 0, 10000) / 1000.0;

            _cue.Loop = ChkCueLoop.IsChecked == true;
            if (_cue.IsVideoCue)
                _cue.ReturnToKaraokeOnEnd = ChkReturnToKaraoke.IsChecked == true;

            _cue.Notes = TxtCueNotes.Text?.Trim() ?? string.Empty;
            if (_previewDurationSeconds > 0 && _cue.DurationSeconds <= 0)
                _cue.DurationSeconds = _previewDurationSeconds;
            _cue.Normalize();
        }
        else if (_slide is not null)
        {
            if (!string.IsNullOrWhiteSpace(TxtSlideTitle.Text))
                _slide.Title = TxtSlideTitle.Text.Trim();
            _slide.Caption = TxtSlideCaption.Text?.Trim() ?? string.Empty;
            if (!_slide.IsVideoSlide)
            {
                var customSec = ParseNonNegativeDouble(TxtSlideDurationOverride.Text);
                _slide.DurationOverrideSeconds = customSec >= 1.0 ? Math.Clamp(customSec, 1.0, 300.0) : 0;
            }
            _slide.Normalize();
        }

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !TxtCueHotkey.IsFocused)
        {
            e.Handled = true;
            BtnCancel_Click(sender, e);
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isPreviewClosed = true;
        _previewTimer.Stop();
        try
        {
            PreviewPlayer.Stop();
            PreviewPlayer.Close();
            PreviewPlayer.Source = null;
        }
        catch
        {
            // ignore teardown errors
        }
    }

    private static double ParseNonNegativeDouble(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var normalized = raw.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val >= 0
            ? val
            : 0;
    }
}
