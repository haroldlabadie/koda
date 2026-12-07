using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Koda.Core.Interfaces;
using Brush = System.Windows.Media.Brush;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Koda.App.Windows;

public partial class TrayMenuWindow : Window
{
    private ConnectionState _connectionState = ConnectionState.Disconnected;
    private bool _recording;
    private bool _mappingEnabled = true;

    public event Action? OpenRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? MappingToggled;
    public event Action? ExitRequested;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    public TrayMenuWindow()
    {
        InitializeComponent();
        RefreshVisuals();
    }

    public void UpdateState(ConnectionState connectionState, bool recording, bool mappingEnabled)
    {
        _connectionState = connectionState;
        _recording = recording;
        _mappingEnabled = mappingEnabled;
        RefreshVisuals();
    }

    public void UpdateState(bool connected, bool recording, bool mappingEnabled) =>
        UpdateState(connected ? ConnectionState.Connected : ConnectionState.Disconnected, recording, mappingEnabled);

    public void ShowAtCursor()
    {
        RefreshVisuals();
        UpdateLayout();

        GetCursorPos(out var pt);
        double dpiX = 1.0, dpiY = 1.0;
        IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
        {
            dpiX = dx / 96.0;
            dpiY = dy / 96.0;
        }
        else if (PresentationSource.FromVisual(this)?.CompositionTarget is { } selfTarget)
        {
            dpiX = selfTarget.TransformToDevice.M11;
            dpiY = selfTarget.TransformToDevice.M22;
        }
        else if (System.Windows.Application.Current?.MainWindow is { } mw &&
                 PresentationSource.FromVisual(mw)?.CompositionTarget is { } target)
        {
            dpiX = target.TransformToDevice.M11;
            dpiY = target.TransformToDevice.M22;
        }

        var screenWorkPx = Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y)).WorkingArea;
        var work = new Rect(
            screenWorkPx.Left / dpiX,
            screenWorkPx.Top / dpiY,
            screenWorkPx.Width / dpiX,
            screenWorkPx.Height / dpiY);

        double cursorX = pt.X / dpiX;
        double cursorY = pt.Y / dpiY;

        double menuW = ActualWidth > 0 ? ActualWidth : 236;
        double menuH = ActualHeight > 0 ? ActualHeight : 238;

        double left = cursorX - menuW + 14;
        double top = cursorY - menuH + 6;
        if (left < work.Left + 4) left = work.Left + 4;
        if (left + menuW > work.Right - 4) left = work.Right - menuW - 4;
        if (top < work.Top + 4) top = cursorY + 4;
        if (top + menuH > work.Bottom - 4) top = work.Bottom - menuH - 4;

        // Snap popup origin to physical pixel grid to keep text and 1px borders razor sharp
        Left = Math.Round(left * dpiX) / dpiX;
        Top = Math.Round(top * dpiY) / dpiY;
        Show();
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
    }

    private void RefreshVisuals()
    {
        if (_recording)
        {
            StatusDot.Fill = Res("AccentBrush");
            StatusLabel.Text = "正在录音 · 16 kHz";
        }
        else
        {
            StatusDot.Fill = _connectionState switch
            {
                ConnectionState.Connected => Res("OkBrush"),
                ConnectionState.Connecting => Res("WarnBrush"),
                ConnectionState.Error => Res("ErrBrush"),
                _ => Res("InkMuted")
            };
            StatusLabel.Text = _connectionState switch
            {
                ConnectionState.Connected => "已连接 G9N9N",
                ConnectionState.Connecting => "正在连接 G9N9N…",
                ConnectionState.Error => "遥控器连接故障",
                _ => "未连接 G9N9N"
            };
        }

        if (_mappingEnabled)
        {
            MappingBadge.Background = Res("AccentDimBrush");
            MappingBadgeText.Foreground = Res("AccentChipInk");
            MappingBadgeText.Text = "已开启";
        }
        else
        {
            MappingBadge.Background = Res("BgElevated");
            MappingBadgeText.Foreground = Res("InkMuted");
            MappingBadgeText.Text = "已暂停";
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e)
    {
        Hide();
        OpenRequested?.Invoke();
    }

    private void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        Hide();
        ReconnectRequested?.Invoke();
    }

    private void OnToggleMappingClick(object sender, RoutedEventArgs e)
    {
        _mappingEnabled = !_mappingEnabled;
        RefreshVisuals();
        Hide();
        MappingToggled?.Invoke(_mappingEnabled);
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        Hide();
        ExitRequested?.Invoke();
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        if (IsVisible) Hide();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
    }

    private Brush Res(string key) =>
        TryFindResource(key) as Brush ?? System.Windows.Media.Brushes.Transparent;
}
