using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Koda.App.Services;
using Koda.Core.Config;
using Koda.Core.Interfaces;
using Koda.Core.Localization;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Koda.App.Windows;

public partial class TrayMenuWindow : Window
{
    private ConnectionState _connectionState = ConnectionState.Disconnected;
    private bool _recording;
    private bool _mappingEnabled = true;
    private bool _allowClose;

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

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public TrayMenuWindow()
    {
        InitializeComponent();
        KodaStrings.LanguageChanged += OnLanguageChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            KodaStrings.LanguageChanged -= OnLanguageChanged;
            ThemeManager.ThemeChanged -= OnThemeChanged;
        };
        RefreshVisuals();
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void OnLanguageChanged(AppLanguage _) => Dispatcher.BeginInvoke(RefreshVisuals);

    private void OnThemeChanged(AppThemeMode _) => Dispatcher.BeginInvoke(RefreshVisuals);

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
        double targetDpiX = 1.0, targetDpiY = 1.0;
        IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
        {
            targetDpiX = dx / 96.0;
            targetDpiY = dy / 96.0;
        }
        else if (PresentationSource.FromVisual(this)?.CompositionTarget is { } selfTarget)
        {
            targetDpiX = selfTarget.TransformToDevice.M11;
            targetDpiY = selfTarget.TransformToDevice.M22;
        }
        else if (System.Windows.Application.Current?.MainWindow is { } mw &&
                 PresentationSource.FromVisual(mw)?.CompositionTarget is { } target)
        {
            targetDpiX = target.TransformToDevice.M11;
            targetDpiY = target.TransformToDevice.M22;
        }

        RECT workPx;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref mi))
        {
            workPx = mi.rcWork;
        }
        else
        {
            var wa = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y)).WorkingArea;
            workPx = new RECT { Left = wa.Left, Top = wa.Top, Right = wa.Right, Bottom = wa.Bottom };
        }

        // Measure desired DIP size before showing so first popup does not rely on hardcoded guesses
        double dipW = ActualWidth;
        double dipH = ActualHeight;
        if (dipW <= 0 || dipH <= 0)
        {
            Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            dipW = DesiredSize.Width > 0 ? DesiredSize.Width : 236;
            dipH = DesiredSize.Height > 0 ? DesiredSize.Height : 238;
        }

        int estWPx = (int)Math.Ceiling(dipW * targetDpiX);
        int estHPx = (int)Math.Ceiling(dipH * targetDpiY);
        var (xPx, yPx) = ComputeClampedPhysicalOrigin(pt, workPx, estWPx, estHPx, targetDpiX, targetDpiY);

        // Place directly in physical screen pixels via SetWindowPos so mixed-DPI monitors never drift.
        // Set initial WPF Left/Top using current DPI as a near-target hint, then snap with SetWindowPos.
        double curDpiX = targetDpiX, curDpiY = targetDpiY;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } curTarget)
        {
            curDpiX = curTarget.TransformToDevice.M11;
            curDpiY = curTarget.TransformToDevice.M22;
        }
        Left = xPx / curDpiX;
        Top = yPx / curDpiY;

        Show();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(hwnd, IntPtr.Zero, xPx, yPx, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            UpdateLayout();

            if (GetWindowRect(hwnd, out var actualRect))
            {
                int actualWPx = Math.Max(1, actualRect.Right - actualRect.Left);
                int actualHPx = Math.Max(1, actualRect.Bottom - actualRect.Top);
                var (finalX, finalY) = ComputeClampedPhysicalOrigin(pt, workPx, actualWPx, actualHPx, targetDpiX, targetDpiY);
                if (finalX != actualRect.Left || finalY != actualRect.Top)
                {
                    SetWindowPos(hwnd, IntPtr.Zero, finalX, finalY, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }
        }

        Activate();
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
    }

    private static (int X, int Y) ComputeClampedPhysicalOrigin(
        POINT cursorPx,
        RECT workPx,
        int menuWPx,
        int menuHPx,
        double dpiX,
        double dpiY)
    {
        int offsetX = (int)Math.Round(14 * dpiX);
        int offsetY = (int)Math.Round(6 * dpiY);
        int edgeX = (int)Math.Round(4 * dpiX);
        int edgeY = (int)Math.Round(4 * dpiY);

        int x = cursorPx.X - menuWPx + offsetX;
        int y = cursorPx.Y - menuHPx + offsetY;

        if (x < workPx.Left + edgeX) x = workPx.Left + edgeX;
        if (x + menuWPx > workPx.Right - edgeX) x = workPx.Right - menuWPx - edgeX;
        if (x < workPx.Left + edgeX) x = workPx.Left + edgeX;

        if (y < workPx.Top + edgeY) y = cursorPx.Y + edgeY;
        if (y + menuHPx > workPx.Bottom - edgeY) y = workPx.Bottom - menuHPx - edgeY;
        if (y < workPx.Top + edgeY) y = workPx.Top + edgeY;

        return (x, y);
    }

    private void RefreshVisuals()
    {
        MenuOpenText.Text = KodaStrings.T("打开主界面", "Open Koda");
        MenuOpenHint.Text = KodaStrings.T("左键", "Click");
        MenuReconnectText.Text = KodaStrings.T("重新连接遥控器", "Reconnect Remote");
        MenuMappingText.Text = KodaStrings.T("启用按键映射", "Button Mapping");
        MenuExitText.Text = KodaStrings.T("退出 Koda", "Exit Koda");

        if (_recording)
        {
            StatusDot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            StatusLabel.Text = KodaStrings.T("正在录音", "Recording");
        }
        else
        {
            string dotKey = _connectionState switch
            {
                ConnectionState.Connected => "OkBrush",
                ConnectionState.Connecting => "WarnBrush",
                ConnectionState.Error => "ErrBrush",
                _ => "InkMuted"
            };
            StatusDot.SetResourceReference(Shape.FillProperty, dotKey);
            StatusLabel.Text = _connectionState switch
            {
                ConnectionState.Connected => KodaStrings.T("已连接遥控器", "Remote Connected"),
                ConnectionState.Connecting => KodaStrings.T("正在连接遥控器…", "Connecting…"),
                ConnectionState.Error => KodaStrings.T("遥控器连接故障", "Connection Error"),
                _ => KodaStrings.T("未连接遥控器", "Disconnected")
            };
        }

        if (_mappingEnabled)
        {
            MappingBadge.SetResourceReference(Border.BackgroundProperty, "AccentDimBrush");
            MappingBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "AccentChipInk");
            MappingBadgeText.Text = KodaStrings.T("已开启", "On");
        }
        else
        {
            MappingBadge.SetResourceReference(Border.BackgroundProperty, "BgElevated");
            MappingBadgeText.SetResourceReference(TextBlock.ForegroundProperty, "InkMuted");
            MappingBadgeText.Text = KodaStrings.T("已暂停", "Paused");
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
}
