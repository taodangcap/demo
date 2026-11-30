using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;
using ShowCuePlayer.Helpers;

namespace ShowCuePlayer.Views;

/// <summary>
/// Cửa sổ đăng nhập YouTube dùng chung hồ sơ WebView2 với PROGRAM.
/// Đăng nhập 1 lần (YouTube Premium hoặc tài khoản Google thường) giúp phát mượt, không quảng cáo.
/// </summary>
public sealed class YouTubeLoginWindow : Window
{
    private readonly WebView2 _webView;
    private readonly TextBlock _statusText;

    public YouTubeLoginWindow()
    {
        Title = "Đăng nhập YouTube — 7zyx Media";
        Width = 960;
        Height = 700;
        MinWidth = 680;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(18, 22, 28));

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(26, 31, 38)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(52, 60, 67)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10, 14, 10)
        };
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statusText = new TextBlock
        {
            Text = "Đăng nhập tài khoản YouTube / YouTube Premium bên dưới. Sau khi xong chỉ cần đóng cửa sổ này.",
            Foreground = new SolidColorBrush(Color.FromRgb(210, 218, 226)),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(_statusText, 0);

        var doneBtn = new Button
        {
            Content = "Hoàn tất",
            Padding = new Thickness(14, 5, 14, 5),
            Margin = new Thickness(12, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(25, 118, 210)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        doneBtn.Click += (_, _) => Close();
        Grid.SetColumn(doneBtn, 1);

        headerGrid.Children.Add(_statusText);
        headerGrid.Children.Add(doneBtn);
        header.Child = headerGrid;
        Grid.SetRow(header, 0);

        _webView = new WebView2
        {
            DefaultBackgroundColor = System.Drawing.Color.FromArgb(18, 22, 28)
        };
        Grid.SetRow(_webView, 1);

        root.Children.Add(header);
        root.Children.Add(_webView);
        Content = root;

        Loaded += OnLoadedAsync;
        Closed += (_, _) =>
        {
            try { _webView.Dispose(); } catch { /* ignore */ }
        };
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        try
        {
            var env = await WebView2Performance.GetOutputEnvironmentAsync();
            await _webView.EnsureCoreWebView2Async(env);
            if (_webView.CoreWebView2 is { } core)
            {
                core.Settings.AreDefaultContextMenusEnabled = true;
                core.Settings.IsPasswordAutosaveEnabled = true;
                core.Settings.IsGeneralAutofillEnabled = true;
                core.Navigate("https://www.youtube.com");
            }
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Không mở được trình đăng nhập YouTube: {ex.Message}";
        }
    }
}
