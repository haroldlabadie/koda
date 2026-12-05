using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Koda.App.Windows;
using Koda.Core.Interfaces;

namespace Koda.App.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _disconnectedIcon;
    private readonly Icon _connectingIcon;
    private readonly Icon _connectedIcon;
    private readonly Icon _errorIcon;
    private readonly Icon _recordingIcon;
    private readonly TrayMenuWindow _menuWindow;
    private long _lastBalloonTick;

    public event Action? OpenRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? MappingToggled;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        _disconnectedIcon = RenderMinimalIcon(ringColor: Color.FromArgb(0x52, 0x5A, 0x6A), coreColor: Color.FromArgb(0x88, 0x91, 0xA0), coreSize: 10);
        _connectingIcon = RenderMinimalIcon(ringColor: Color.FromArgb(0xD4, 0x97, 0x35), coreColor: Color.FromArgb(0xE0, 0xA8, 0x45), coreSize: 10);
        _connectedIcon = RenderMinimalIcon(ringColor: Color.FromArgb(0x4E, 0x9E, 0x6F), coreColor: Color.FromArgb(0x5A, 0xB8, 0x82), coreSize: 12);
        _errorIcon = RenderMinimalIcon(ringColor: Color.FromArgb(0xD9, 0x55, 0x55), coreColor: Color.FromArgb(0xE0, 0x66, 0x66), coreSize: 12);
        _recordingIcon = RenderMinimalIcon(ringColor: Color.FromArgb(0xE5, 0x59, 0x3C), coreColor: Color.FromArgb(0xF0, 0x6A, 0x4E), coreSize: 14);

        _menuWindow = new TrayMenuWindow();
        _menuWindow.OpenRequested += () => OpenRequested?.Invoke();
        _menuWindow.ReconnectRequested += () => ReconnectRequested?.Invoke();
        _menuWindow.MappingToggled += enabled => MappingToggled?.Invoke(enabled);
        _menuWindow.ExitRequested += () => ExitRequested?.Invoke();

        _notifyIcon = new NotifyIcon
        {
            Icon = _disconnectedIcon,
            Text = "Koda · 等待遥控器",
            Visible = true
        };
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                if (_menuWindow.IsVisible) _menuWindow.Hide();
                OpenRequested?.Invoke();
            }
            else if (e.Button == MouseButtons.Right)
            {
                _menuWindow.ShowAtCursor();
            }
        };
    }

    public void UpdateState(ConnectionState connectionState, bool recording, bool mappingEnabled)
    {
        _notifyIcon.Icon = recording
            ? _recordingIcon
            : connectionState switch
            {
                ConnectionState.Connected => _connectedIcon,
                ConnectionState.Connecting => _connectingIcon,
                ConnectionState.Error => _errorIcon,
                _ => _disconnectedIcon
            };

        _notifyIcon.Text = recording
            ? "Koda · 正在录音"
            : connectionState switch
            {
                ConnectionState.Connected => "Koda · 已连接 G9N9N",
                ConnectionState.Connecting => "Koda · 正在连接 G9N9N",
                ConnectionState.Error => "Koda · 遥控器连接故障",
                _ => "Koda · 未连接遥控器"
            };

        _menuWindow.UpdateState(connectionState, recording, mappingEnabled);
    }

    public void ShowNotice(string message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        long now = Environment.TickCount64;
        if (now - _lastBalloonTick < 3000) return;
        _lastBalloonTick = now;

        try
        {
            _notifyIcon.ShowBalloonTip(
                3500,
                "Koda",
                message.Length > 180 ? message[..180] + "…" : message,
                isError ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
        catch { }
    }

    private static Icon RenderMinimalIcon(Color ringColor, Color coreColor, int coreSize)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        using var bg = new SolidBrush(Color.FromArgb(0x18, 0x1B, 0x22));
        using var ring = new Pen(ringColor, 2.2f);
        g.FillEllipse(bg, 2, 2, 28, 28);
        g.DrawEllipse(ring, 2, 2, 28, 28);

        int offset = (32 - coreSize) / 2;
        using var core = new SolidBrush(coreColor);
        g.FillEllipse(core, offset, offset, coreSize, coreSize);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        _menuWindow.Close();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _disconnectedIcon.Dispose();
        _connectingIcon.Dispose();
        _connectedIcon.Dispose();
        _errorIcon.Dispose();
        _recordingIcon.Dispose();
    }
}
