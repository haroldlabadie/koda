using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Koda.App.Windows;

public partial class TrayMenuWindow : Window
{
    private bool _connected;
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

    public void UpdateState(bool connected, bool recording, bool mappingEnabled)
    {
        _connected = connected;
        _recording = recording;
        _mappingEnabled = mappingEnabled;
        RefreshVisuals();
    }

    public void ShowAtCursor()
    {
        RefreshVisuals();
        UpdateLayout();

        // Measure before showing so positioning stays within monitor work area
        double dpiX = 1.0, dpiY = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            dpiX = source.CompositionTarget.TransformToDevice.M11;
            dpiY = source.CompositionTarget.TransformToDevice.M22;
        }
        else if (System.Windows.Application.Current?.MainWindow is { } mw &&
                 PresentationSource.FromVisual(mw)?.CompositionTarget is { } target)
        {
            dpiX = target.TransformToDevice.M11;
            dpiY = target.TransformToDevice.M22;
        }

        GetCursorPos(out var pt);
        double cursorX = pt.X / dpiX;
        double cursorY = pt.Y / dpiY;

        double menuW = ActualWidth > 0 ? ActualWidth : 228;
        double menuH = ActualHeight > 0 ? ActualHeight : 230;
        var work = SystemParameters.WorkArea;

        double left = cursorX - menuW + 14;
        double top = cursorY - menuH + 6;
        if (left < work.Left + 4) left = work.Left + 4;
        if (left + menuW > work.Right - 4) left = work.Right - menuW - 4;
        if (top < work.Top + 4) top = cursorY + 4;
        if (top + menuH > work.Bottom - 4) top = work.Bottom - menuH - 4;

        Left = left;
        Top = top;
        Show();
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
    }

    private void RefreshVisuals()
    {
        StatusDot.Fill = _recording ? Res("AccentBrush") : (_connected ? Res("OkBrush") : Res("InkMuted"));
        StatusLabel.Text = _recording ? "正在录音 · 16 kHz" : (_connected ? "已连接 G9N9N" : "等待遥控器连接");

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
