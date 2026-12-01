using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShowCuePlayer.Helpers;

namespace ShowCuePlayer.Views;

public readonly record struct LanShareSnapshot(
    bool IsLocalServer,
    bool AllowLanAccess,
    int LocalPort,
    string ShareUrl,
    IReadOnlyList<string> AvailableLanBaseUrls);

public partial class KaraokeShareWindow : Window
{
    private readonly string _sessionId;
    private readonly string _pinCode;
    private readonly Func<bool, Task<LanShareSnapshot>>? _onToggleLanAsync;

    private bool _isLocalServer;
    private bool _allowLanAccess;
    private int _localPort;
    private string _shareUrl;
    private IReadOnlyList<string> _availableLanBaseUrls;
    private bool _suppressIpChange;
    private bool _togglingLan;

    public KaraokeShareWindow(
        string shareUrl,
        string sessionId,
        string pinCode,
        bool isLocalServer,
        int localPort,
        bool allowLanAccess = true,
        IReadOnlyList<string>? availableLanBaseUrls = null,
        Func<bool, Task<LanShareSnapshot>>? onToggleLanAsync = null)
    {
        InitializeComponent();
        _sessionId = sessionId?.Trim() ?? string.Empty;
        _pinCode = pinCode?.Trim() ?? string.Empty;
        _isLocalServer = isLocalServer;
        _allowLanAccess = allowLanAccess;
        _localPort = localPort;
        _shareUrl = shareUrl?.Trim() ?? string.Empty;
        _availableLanBaseUrls = availableLanBaseUrls ?? Array.Empty<string>();
        _onToggleLanAsync = onToggleLanAsync;

        SessionCodeText.Text = string.IsNullOrWhiteSpace(_sessionId) ? "—" : _sessionId;
        PinCodeText.Text = string.IsNullOrWhiteSpace(_pinCode) ? "Không đặt" : _pinCode;
        ChkEmbedPin.Visibility = string.IsNullOrWhiteSpace(_pinCode)
            ? Visibility.Collapsed
            : Visibility.Visible;

        RefreshDisplay();
    }

    private void RefreshDisplay()
    {
        bool lockedToLoopback = _isLocalServer && !_allowLanAccess;
        LanLockedPanel.Visibility = lockedToLoopback ? Visibility.Visible : Visibility.Collapsed;
        QrContentPanel.Visibility = lockedToLoopback ? Visibility.Collapsed : Visibility.Visible;
        BtnCopyUrl.IsEnabled = !lockedToLoopback && !string.IsNullOrWhiteSpace(_shareUrl);
        BtnOpenBrowser.IsEnabled = !lockedToLoopback && !string.IsNullOrWhiteSpace(_shareUrl);
        BtnAllowFirewall.Visibility = _isLocalServer ? Visibility.Visible : Visibility.Collapsed;

        if (_onToggleLanAsync is not null && _isLocalServer && _allowLanAccess)
        {
            BtnToggleLanQuick.Visibility = Visibility.Visible;
            BtnToggleLanQuick.Content = "🔒 Khóa lại";
            BtnToggleLanQuick.ToolTip = "Khóa lại chế độ chỉ máy chủ (127.0.0.1)";
        }
        else
        {
            BtnToggleLanQuick.Visibility = Visibility.Collapsed;
        }

        if (lockedToLoopback)
        {
            ServerStatusText.Text = $"Chế độ chỉ máy chủ · Port {_localPort} (LAN đã khóa)";
            ServerStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x29, 0x24, 0x16));
            ServerStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x57, 0x23));
            ServerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));
            BtnEnableLanNow.Visibility = _onToggleLanAsync is not null ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (_isLocalServer)
        {
            ServerStatusText.Text = $"Đang mở LAN · Port {_localPort} (cùng Wi-Fi quét là vào)";
            ServerStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x12, 0x31, 0x24));
            ServerStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x66, 0x47));
            ServerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x7C, 0xF2, 0xB2));
        }
        else
        {
            ServerStatusText.Text = "Đang dùng máy chủ HTTPS (huy.sale) · tối ưu chống chặn nhúng";
            ServerStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x29, 0x24, 0x16));
            ServerStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x57, 0x23));
            ServerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));
        }

        PopulateLanIpSelector();
        RebuildUrlAndQr();
    }

    private void PopulateLanIpSelector()
    {
        _suppressIpChange = true;
        try
        {
            LanIpCombo.Items.Clear();
            if (_isLocalServer && _availableLanBaseUrls.Count > 1)
            {
                foreach (var baseUrl in _availableLanBaseUrls)
                    LanIpCombo.Items.Add(baseUrl);

                var currentHost = _availableLanBaseUrls.FirstOrDefault(u =>
                    _shareUrl.StartsWith(u, StringComparison.OrdinalIgnoreCase)) ?? _availableLanBaseUrls[0];
                LanIpCombo.SelectedItem = currentHost;
                LanIpSelectorRow.Visibility = Visibility.Visible;
            }
            else
            {
                LanIpSelectorRow.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressIpChange = false;
        }
    }

    private void RebuildUrlAndQr()
    {
        string targetUrl = _shareUrl;
        if (_isLocalServer)
        {
            var selectedBase = LanIpCombo.SelectedItem as string
                ?? _availableLanBaseUrls.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(selectedBase) && !string.IsNullOrWhiteSpace(_sessionId))
            {
                targetUrl = $"{selectedBase.TrimEnd('/')}/remote?session={Uri.EscapeDataString(_sessionId)}";
            }
        }

        // Always normalize pwd/pin query param based on current ChkEmbedPin state across all modes
        if (!string.IsNullOrWhiteSpace(targetUrl) && Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri))
        {
            var parts = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !p.StartsWith("pwd=", StringComparison.OrdinalIgnoreCase) &&
                            !p.StartsWith("pin=", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (ChkEmbedPin.IsChecked == true && !string.IsNullOrWhiteSpace(_pinCode))
                parts.Add($"pwd={Uri.EscapeDataString(_pinCode)}");
            var ub = new UriBuilder(uri) { Query = string.Join("&", parts) };
            targetUrl = ub.Uri.ToString().TrimEnd('?');
        }

        _shareUrl = targetUrl;
        ShareUrlBox.Text = _shareUrl;
        BtnCopyUrl.IsEnabled = !string.IsNullOrWhiteSpace(_shareUrl);
        BtnOpenBrowser.IsEnabled = !string.IsNullOrWhiteSpace(_shareUrl);

        if (_shareUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            _shareUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase))
        {
            HintText.Text = "⚠ Không tìm thấy địa chỉ IP mạng LAN (Wi-Fi/Ethernet). Hãy kiểm tra kết nối mạng của máy tính rồi mở lại cửa sổ này.";
            HintText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x00));
        }
        else
        {
            HintText.Text = "Mở camera điện thoại quét mã QR trên (cùng Wi-Fi/Router với máy tính). Nếu điện thoại không tải được, bấm nút 🛡 Mở Firewall bên dưới.";
            HintText.Foreground = new SolidColorBrush(Color.FromRgb(0x97, 0xA1, 0xAB));
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(_shareUrl))
                QrImage.Source = QrCodeGenerator.RenderBitmap(_shareUrl, pixelsPerModule: 8, quietZoneModules: 4);
        }
        catch (Exception ex)
        {
            HintText.Text = $"Không tạo được mã QR: {ex.Message}";
        }
    }

    private async void BtnToggleLan_Click(object sender, RoutedEventArgs e)
    {
        if (_onToggleLanAsync is null || _togglingLan) return;
        _togglingLan = true;
        BtnEnableLanNow.IsEnabled = false;
        BtnToggleLanQuick.IsEnabled = false;
        try
        {
            var nextAllowLan = !_allowLanAccess;
            ServerStatusText.Text = nextAllowLan
                ? "Đang bật máy chủ LAN trên mạng Wi-Fi…"
                : "Đang khóa lại chế độ chỉ máy chủ…";
            var snapshot = await _onToggleLanAsync(nextAllowLan);
            _isLocalServer = snapshot.IsLocalServer;
            _allowLanAccess = snapshot.AllowLanAccess;
            _localPort = snapshot.LocalPort;
            _shareUrl = snapshot.ShareUrl;
            _availableLanBaseUrls = snapshot.AvailableLanBaseUrls;
            RefreshDisplay();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không thể chuyển chế độ LAN: {ex.Message}",
                "Kết nối LAN", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshDisplay();
        }
        finally
        {
            _togglingLan = false;
            BtnEnableLanNow.IsEnabled = true;
            BtnToggleLanQuick.IsEnabled = true;
        }
    }

    private void LanIpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressIpChange) return;
        RebuildUrlAndQr();
    }

    private void ChkEmbedPin_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        RebuildUrlAndQr();
    }

    private async void BtnAllowFirewall_Click(object sender, RoutedEventArgs e)
    {
        var port = _localPort > 0 ? _localPort : 19191;
        BtnAllowFirewall.IsEnabled = false;
        try
        {
            var args = $"advfirewall firewall delete rule name=\"7zyx Media Karaoke LAN\" & " +
                       $"netsh advfirewall firewall add rule name=\"7zyx Media Karaoke LAN\" dir=in action=allow protocol=TCP localport={port} profile=any";
            var psi = new ProcessStartInfo("cmd.exe", $"/c netsh {args}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                MessageBox.Show(this, "Không thể khởi chạy lệnh cấu hình Windows Firewall.",
                    "Windows Firewall", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                MessageBox.Show(this,
                    $"Lệnh mở Firewall đang chạy quá thời gian chờ. Hãy kiểm tra lại hộp thoại UAC hoặc thử lại.",
                    "Windows Firewall", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (proc.ExitCode == 0)
            {
                MessageBox.Show(this,
                    $"Đã mở cổng TCP {port} trên Windows Firewall thành công!\nBạn hãy quét lại mã QR trên điện thoại.",
                    "Windows Firewall", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(this,
                    $"Không xác nhận được cấu hình Firewall (mã thoát {proc.ExitCode}). Hãy chắc chắn bạn đã bấm Yes trên hộp thoại quyền quản trị (UAC).",
                    "Windows Firewall", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User canceled UAC prompt
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Lỗi mở Firewall: {ex.Message}",
                "Windows Firewall", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnAllowFirewall.IsEnabled = true;
        }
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
            Close();
            e.Handled = true;
        }
    }

    private async void BtnCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_shareUrl)) return;
        try
        {
            System.Windows.Clipboard.SetText(_shareUrl);
            BtnCopyUrl.Content = "✓ Đã copy!";
            await Task.Delay(2000);
            if (IsLoaded)
                BtnCopyUrl.Content = "📋 Copy";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không copy được đường dẫn: {ex.Message}",
                "Clipboard", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnOpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(_shareUrl, UriKind.Absolute, out _)) return;
        try
        {
            Process.Start(new ProcessStartInfo(_shareUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không mở được trình duyệt: {ex.Message}",
                "Mở trình duyệt", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
