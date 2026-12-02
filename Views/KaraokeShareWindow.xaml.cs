using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShowCuePlayer.Helpers;
using ShowCuePlayer.ViewModels;

namespace ShowCuePlayer.Views;

public readonly record struct LanShareSnapshot(
    bool IsLocalServer,
    bool AllowLanAccess,
    int LocalPort,
    string ShareUrl,
    IReadOnlyList<string> AvailableLanBaseUrls);

public readonly record struct TunnelShareSnapshot(
    bool IsRunning,
    bool IsStarting,
    string? PublicUrl,
    string StatusText);

public sealed class KaraokeShareOptions
{
    public string? OperatorKey { get; init; }
    public bool IsTunnelRunning { get; init; }
    public bool IsTunnelStarting { get; init; }
    public string? TunnelPublicUrl { get; init; }
    public string? TunnelStatusText { get; init; }
    public bool AutoStartTunnel { get; init; }
    public Func<bool, Task<TunnelShareSnapshot>>? OnToggleTunnelAsync { get; init; }
    public Func<bool, Task>? OnToggleAutoStartTunnelAsync { get; init; }
    public Func<string>? OnRegenerateOperatorKey { get; init; }
}

public sealed class ShareEndpointOption
{
    public required string Label { get; init; }
    public required string BaseUrl { get; init; }
    public bool IsTunnel { get; init; }
}

public partial class KaraokeShareWindow : Window
{
    private readonly string _sessionId;
    private readonly string _pinCode;
    private readonly Func<bool, Task<LanShareSnapshot>>? _onToggleLanAsync;
    private readonly Func<bool, Task<TunnelShareSnapshot>>? _onToggleTunnelAsync;
    private readonly Func<bool, Task>? _onToggleAutoStartTunnelAsync;
    private readonly Func<string>? _onRegenerateOperatorKey;

    private bool _isLocalServer;
    private bool _allowLanAccess;
    private int _localPort;
    private string _shareUrl;
    private string _operatorKey;
    private bool _isTunnelRunning;
    private bool _isTunnelStarting;
    private string? _tunnelPublicUrl;
    private string _tunnelStatusText;
    private bool _isFullPermission;
    private IReadOnlyList<string> _availableLanBaseUrls;
    private bool _suppressIpChange;
    private bool _suppressAutoStartToggle;
    private bool _togglingLan;
    private bool _togglingTunnel;

    public string CurrentShareUrl => _shareUrl;
    public bool IsFullPermissionSelected => _isFullPermission;

    public KaraokeShareWindow(
        string shareUrl,
        string sessionId,
        string pinCode,
        bool isLocalServer,
        int localPort,
        bool allowLanAccess = true,
        IReadOnlyList<string>? availableLanBaseUrls = null,
        Func<bool, Task<LanShareSnapshot>>? onToggleLanAsync = null,
        KaraokeShareOptions? shareOptions = null)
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

        _operatorKey = shareOptions?.OperatorKey?.Trim() ?? string.Empty;
        _isTunnelRunning = shareOptions?.IsTunnelRunning ?? false;
        _isTunnelStarting = shareOptions?.IsTunnelStarting ?? false;
        _tunnelPublicUrl = shareOptions?.TunnelPublicUrl?.Trim();
        _tunnelStatusText = shareOptions?.TunnelStatusText ?? "Tunnel đang tắt · chỉ dùng cùng Wi-Fi LAN";
        _onToggleTunnelAsync = shareOptions?.OnToggleTunnelAsync;
        _onToggleAutoStartTunnelAsync = shareOptions?.OnToggleAutoStartTunnelAsync;
        _onRegenerateOperatorKey = shareOptions?.OnRegenerateOperatorKey;

        _suppressAutoStartToggle = true;
        ChkAutoStartTunnel.IsChecked = shareOptions?.AutoStartTunnel ?? false;
        _suppressAutoStartToggle = false;

        if (_onToggleTunnelAsync is null)
            TunnelStatusCard.Visibility = Visibility.Collapsed;

        SessionCodeText.Text = string.IsNullOrWhiteSpace(_sessionId) ? "—" : _sessionId;
        PinCodeText.Text = string.IsNullOrWhiteSpace(_pinCode) ? "Không đặt" : _pinCode;
        ChkEmbedPin.Visibility = string.IsNullOrWhiteSpace(_pinCode)
            ? Visibility.Collapsed
            : Visibility.Visible;

        RefreshDisplay();
    }

    internal void SetPermissionModeForTest(bool isFull)
    {
        _isFullPermission = isFull;
        UpdatePermissionButtonsVisuals();
        RebuildUrlAndQr();
    }

    private void RefreshDisplay()
    {
        bool hasTunnelUrl = _isTunnelRunning && !string.IsNullOrWhiteSpace(_tunnelPublicUrl);
        bool lockedToLoopback = _isLocalServer && !_allowLanAccess && !hasTunnelUrl;

        LanLockedPanel.Visibility = lockedToLoopback ? Visibility.Visible : Visibility.Collapsed;
        QrContentPanel.Visibility = lockedToLoopback ? Visibility.Collapsed : Visibility.Visible;
        BtnCopyUrl.IsEnabled = !lockedToLoopback && !string.IsNullOrWhiteSpace(_shareUrl);
        BtnOpenBrowser.IsEnabled = !lockedToLoopback && !string.IsNullOrWhiteSpace(_shareUrl);
        BtnAllowFirewall.Visibility = _isLocalServer && _allowLanAccess ? Visibility.Visible : Visibility.Collapsed;

        if (_onToggleLanAsync is not null && _isLocalServer && _allowLanAccess)
        {
            BtnToggleLanQuick.Visibility = Visibility.Visible;
            BtnToggleLanQuick.Content = "🔒 Khóa LAN";
            BtnToggleLanQuick.ToolTip = "Khóa lại cổng LAN nội bộ (chỉ giữ máy chủ / Tunnel)";
        }
        else if (_onToggleLanAsync is not null && _isLocalServer && !_allowLanAccess && hasTunnelUrl)
        {
            BtnToggleLanQuick.Visibility = Visibility.Visible;
            BtnToggleLanQuick.Content = "🔓 Bật LAN";
            BtnToggleLanQuick.ToolTip = "Mở thêm cổng LAN Wi-Fi nội bộ";
        }
        else
        {
            BtnToggleLanQuick.Visibility = Visibility.Collapsed;
        }

        UpdateTunnelCardVisuals();
        UpdatePermissionButtonsVisuals();

        if (lockedToLoopback)
        {
            ServerStatusText.Text = $"Chế độ chỉ máy chủ · Port {_localPort} (LAN & Tunnel đang tắt)";
            ServerStatusBadge.Background = new SolidColorBrush(Color.FromRgb(0x29, 0x24, 0x16));
            ServerStatusBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x57, 0x23));
            ServerStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD5, 0x4F));
            BtnEnableLanNow.Visibility = _onToggleLanAsync is not null ? Visibility.Visible : Visibility.Collapsed;
            BtnEnableTunnelNow.Visibility = _onToggleTunnelAsync is not null ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (_isLocalServer)
        {
            if (hasTunnelUrl && _allowLanAccess)
                ServerStatusText.Text = $"Đang mở LAN :{_localPort} + Tunnel Internet (Khác mạng & 4G vào được)";
            else if (hasTunnelUrl)
                ServerStatusText.Text = $"Đang mở qua Tunnel Internet (LAN khóa · điện thoại ngoài mạng vào qua HTTPS)";
            else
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

        PopulateEndpointSelector();
        RebuildUrlAndQr();
    }

    private void UpdateTunnelCardVisuals()
    {
        if (TunnelStatusCard.Visibility != Visibility.Visible)
            return;

        if (_togglingTunnel || _isTunnelStarting)
        {
            TunnelStatusText.Text = string.IsNullOrWhiteSpace(_tunnelStatusText)
                ? "Đang kết nối Tunnel Internet…"
                : _tunnelStatusText;
            TunnelStatusCard.Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x21, 0x2E));
            TunnelStatusCard.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6));
            BtnToggleTunnel.Content = "⏳ Đang mở…";
            BtnToggleTunnel.IsEnabled = false;
            BtnEnableTunnelNow.IsEnabled = false;
            return;
        }

        BtnToggleTunnel.IsEnabled = true;
        BtnEnableTunnelNow.IsEnabled = true;

        if (_isTunnelRunning && !string.IsNullOrWhiteSpace(_tunnelPublicUrl))
        {
            TunnelStatusText.Text = _tunnelPublicUrl;
            TunnelStatusCard.Background = new SolidColorBrush(Color.FromRgb(0x10, 0x2A, 0x22));
            TunnelStatusCard.BorderBrush = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
            BtnToggleTunnel.Content = "⏹ Tắt Tunnel";
            BtnToggleTunnel.Style = (Style)FindResource("FlatButtonStyle");
        }
        else
        {
            TunnelStatusText.Text = string.IsNullOrWhiteSpace(_tunnelStatusText)
                ? "Đang tắt · chỉ cùng Wi-Fi LAN vào được"
                : _tunnelStatusText;
            TunnelStatusCard.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x1D, 0x2A));
            TunnelStatusCard.BorderBrush = new SolidColorBrush(Color.FromRgb(0x29, 0x48, 0x6B));
            BtnToggleTunnel.Content = "🌐 Bật Tunnel";
            BtnToggleTunnel.Style = (Style)FindResource("AccentButtonStyle");
        }
    }

    private void UpdatePermissionButtonsVisuals()
    {
        bool canFull = !string.IsNullOrWhiteSpace(_operatorKey) || !_isLocalServer;
        if (!canFull)
            _isFullPermission = false;

        BtnModeFull.IsEnabled = canFull;
        BtnModeGuest.Style = (Style)FindResource(_isFullPermission ? "FlatButtonStyle" : "AccentButtonStyle");
        BtnModeFull.Style = (Style)FindResource(_isFullPermission ? "AccentButtonStyle" : "FlatButtonStyle");
        BtnRegenerateFullKey.Visibility =
            _isFullPermission && _onRegenerateOperatorKey is not null
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void PopulateEndpointSelector()
    {
        _suppressIpChange = true;
        try
        {
            var previousBase = (LanIpCombo.SelectedItem as ShareEndpointOption)?.BaseUrl;
            LanIpCombo.Items.Clear();

            if (_isLocalServer)
            {
                if (_isTunnelRunning && !string.IsNullOrWhiteSpace(_tunnelPublicUrl))
                {
                    LanIpCombo.Items.Add(new ShareEndpointOption
                    {
                        Label = $"🌐 Tunnel Internet (Khác mạng / 4G) · {_tunnelPublicUrl}",
                        BaseUrl = _tunnelPublicUrl!,
                        IsTunnel = true
                    });
                }

                if (_allowLanAccess)
                {
                    foreach (var baseUrl in _availableLanBaseUrls)
                    {
                        LanIpCombo.Items.Add(new ShareEndpointOption
                        {
                            Label = $"📶 Wi-Fi LAN · {baseUrl}",
                            BaseUrl = baseUrl,
                            IsTunnel = false
                        });
                    }
                }
            }

            if (LanIpCombo.Items.Count > 0)
            {
                var options = LanIpCombo.Items.Cast<ShareEndpointOption>().ToList();
                var preferred = options.FirstOrDefault(o =>
                                    !string.IsNullOrWhiteSpace(previousBase) &&
                                    string.Equals(o.BaseUrl, previousBase, StringComparison.OrdinalIgnoreCase))
                                ?? options.FirstOrDefault(o =>
                                    _shareUrl.StartsWith(o.BaseUrl, StringComparison.OrdinalIgnoreCase))
                                ?? options[0];
                LanIpCombo.SelectedItem = preferred;
                LanIpSelectorRow.Visibility = LanIpCombo.Items.Count > 1 || (preferred?.IsTunnel == true)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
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
        var selectedOption = LanIpCombo.SelectedItem as ShareEndpointOption;
        string baseOrigin = string.Empty;

        if (_isLocalServer)
        {
            baseOrigin = selectedOption?.BaseUrl
                ?? (_isTunnelRunning && !string.IsNullOrWhiteSpace(_tunnelPublicUrl)
                    ? _tunnelPublicUrl!
                    : _availableLanBaseUrls.FirstOrDefault() ?? string.Empty);
        }
        else if (Uri.TryCreate(_shareUrl, UriKind.Absolute, out var existingUri))
        {
            baseOrigin = existingUri.GetLeftPart(UriPartial.Authority);
        }

        bool embedPin = ChkEmbedPin.IsChecked == true;
        string targetUrl = !string.IsNullOrWhiteSpace(baseOrigin) && !string.IsNullOrWhiteSpace(_sessionId)
            ? MainViewModel.BuildShareUrl(
                baseOrigin,
                _sessionId,
                _pinCode,
                embedPin,
                _isFullPermission,
                _operatorKey)
            : _shareUrl;

        _shareUrl = targetUrl;
        ShareUrlBox.Text = _shareUrl;
        BtnCopyUrl.IsEnabled = !string.IsNullOrWhiteSpace(_shareUrl);
        BtnOpenBrowser.IsEnabled = !string.IsNullOrWhiteSpace(_shareUrl);

        ShareUrlCaption.Text = _isFullPermission
            ? "ĐƯỜNG DẪN QUYỀN FULL (CHỈ DÀNH CHO MC / CHỦ PHÒNG)"
            : "ĐƯỜNG DẪN QUYỀN KHÁCH (AN TOÀN — CHỈ CHỌN BÀI)";
        ShareUrlCaption.Foreground = _isFullPermission
            ? new SolidColorBrush(Color.FromRgb(0x6E, 0xE7, 0xB7))
            : new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD));

        if (_shareUrl.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            _shareUrl.Contains("localhost", StringComparison.OrdinalIgnoreCase))
        {
            HintText.Text = "⚠ Không tìm thấy IP LAN. Hãy bật 🌐 Tunnel Internet ở trên để điện thoại khác mạng / 4G vẫn vào được.";
            HintText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x00));
        }
        else if (selectedOption?.IsTunnel == true || (_isTunnelRunning && !string.IsNullOrWhiteSpace(_tunnelPublicUrl) && _shareUrl.StartsWith(_tunnelPublicUrl, StringComparison.OrdinalIgnoreCase)))
        {
            HintText.Text = _isFullPermission
                ? "👑 Link FULL qua Tunnel Internet: dùng được trên mọi mạng 4G/Wi-Fi. Không gửi link này cho khách để tránh bị bấm Next/Tua/Xóa bài."
                : "👤 Link KHÁCH qua Tunnel Internet: gửi bạn bè ở mạng khác/4G quét QR là chọn bài vào hàng chờ ngay.";
            HintText.Foreground = new SolidColorBrush(Color.FromRgb(0x7C, 0xF2, 0xB2));
        }
        else
        {
            HintText.Text = _isFullPermission
                ? "👑 Link FULL qua Wi-Fi LAN: điện thoại quét QR sẽ điều khiển toàn bộ phòng hát (Phát/Tạm dừng/Next/Âm lượng/Hàng chờ)."
                : "👤 Link KHÁCH qua Wi-Fi LAN: an toàn cho khách, chỉ tìm & thêm bài vào hàng chờ. Nếu mạng khác không vào được, bật 🌐 Tunnel ở trên.";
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

    private void BtnModeGuest_Click(object sender, RoutedEventArgs e)
    {
        if (!_isFullPermission) return;
        _isFullPermission = false;
        UpdatePermissionButtonsVisuals();
        RebuildUrlAndQr();
    }

    private void BtnModeFull_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullPermission) return;
        _isFullPermission = true;
        UpdatePermissionButtonsVisuals();
        RebuildUrlAndQr();
    }

    private void BtnRegenerateFullKey_Click(object sender, RoutedEventArgs e)
    {
        if (_onRegenerateOperatorKey is null) return;
        _operatorKey = _onRegenerateOperatorKey() ?? string.Empty;
        UpdatePermissionButtonsVisuals();
        RebuildUrlAndQr();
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
                : "Đang khóa lại cổng LAN…";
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

    private async void BtnToggleTunnel_Click(object sender, RoutedEventArgs e)
    {
        if (_onToggleTunnelAsync is null || _togglingTunnel) return;
        _togglingTunnel = true;
        var nextEnable = !_isTunnelRunning;
        _tunnelStatusText = nextEnable
            ? "Đang bật Tunnel Internet (lần đầu tải cloudflared ~20s)…"
            : "Đang tắt Tunnel Internet…";
        UpdateTunnelCardVisuals();
        try
        {
            var snapshot = await _onToggleTunnelAsync(nextEnable);
            _isTunnelRunning = snapshot.IsRunning;
            _isTunnelStarting = snapshot.IsStarting;
            _tunnelPublicUrl = snapshot.PublicUrl;
            _tunnelStatusText = snapshot.StatusText;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không thể chuyển trạng thái Tunnel: {ex.Message}",
                "Tunnel Internet", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _togglingTunnel = false;
            RefreshDisplay();
            if (_isTunnelRunning && !string.IsNullOrWhiteSpace(_tunnelPublicUrl))
            {
                var tunnelOption = LanIpCombo.Items.OfType<ShareEndpointOption>().FirstOrDefault(o => o.IsTunnel);
                if (tunnelOption is not null)
                    LanIpCombo.SelectedItem = tunnelOption;
            }
        }
    }

    private async void ChkAutoStartTunnel_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressAutoStartToggle || _onToggleAutoStartTunnelAsync is null) return;
        try
        {
            await _onToggleAutoStartTunnelAsync(ChkAutoStartTunnel.IsChecked == true);
        }
        catch { /* ignore persistence transient errors */ }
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
