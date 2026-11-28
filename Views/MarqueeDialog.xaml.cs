using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ShowCuePlayer.Views;

public partial class MarqueeDialog : Window
{
    private readonly ObservableCollection<string> _presets = new();

    public string ResultText { get; private set; } = string.Empty;
    public bool PlaceAtTop { get; private set; }
    public bool ClearRequested { get; private set; }
    public bool PresetsModified { get; private set; }
    public List<string> UpdatedPresets => _presets.ToList();

    public MarqueeDialog(
        string? currentText = null,
        bool currentlyAtTop = false,
        IEnumerable<string>? presets = null)
    {
        InitializeComponent();
        MarqueeInputBox.Text = currentText ?? string.Empty;
        PosTopRadio.IsChecked = currentlyAtTop;
        PosBottomRadio.IsChecked = !currentlyAtTop;
        BtnStopMarquee.Visibility = string.IsNullOrWhiteSpace(currentText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (presets is not null)
        {
            foreach (var item in presets.Where(p => !string.IsNullOrWhiteSpace(p)))
                _presets.Add(item.Trim());
        }

        PresetsItemsControl.ItemsSource = _presets;
        Loaded += (_, _) =>
        {
            MarqueeInputBox.Focus();
            MarqueeInputBox.SelectAll();
        };
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }

    private void BtnPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text })
        {
            MarqueeInputBox.Text = text;
            MarqueeInputBox.CaretIndex = text.Length;
            MarqueeInputBox.Focus();
        }
    }

    private void BtnSavePreset_Click(object sender, RoutedEventArgs e)
    {
        var text = MarqueeInputBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!_presets.Any(p => string.Equals(p, text, StringComparison.Ordinal)))
        {
            _presets.Insert(0, text);
            while (_presets.Count > 20)
                _presets.RemoveAt(_presets.Count - 1);
            PresetsModified = true;
        }
    }

    private void BtnDeletePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string text } && _presets.Remove(text))
            PresetsModified = true;
    }

    private void BtnStopMarquee_Click(object sender, RoutedEventArgs e)
    {
        ClearRequested = true;
        ResultText = string.Empty;
        PlaceAtTop = PosTopRadio.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        var text = MarqueeInputBox.Text?.Trim() ?? string.Empty;
        ClearRequested = string.IsNullOrWhiteSpace(text);
        ResultText = text;
        PlaceAtTop = PosTopRadio.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
