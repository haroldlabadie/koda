using System.Drawing;
using System.Windows.Forms;
using Koda.App.Windows;
using Koda.Core.Interfaces;

namespace Koda.App.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _fixedIcon;
    private readonly TrayMenuWindow _menuWindow;
    private long _lastBalloonTick;

    internal Icon? CurrentIcon => _notifyIcon.Icon;

    public event Action? OpenRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? MappingToggled;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        _fixedIcon = LoadFixedAppIcon();

        _menuWindow = new TrayMenuWindow();
        _menuWindow.OpenRequested += () => OpenRequested?.Invoke();
        _menuWindow.ReconnectRequested += () => ReconnectRequested?.Invoke();
        _menuWindow.MappingToggled += enabled => MappingToggled?.Invoke(enabled);
        _menuWindow.ExitRequested += () => ExitRequested?.Invoke();

        _notifyIcon = new NotifyIcon
        {
            Icon = _fixedIcon,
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

    internal static Icon LoadFixedAppIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/koda.ico"));
            if (resource?.Stream != null)
            {
                using var stream = resource.Stream;
                try
                {
                    return new Icon(stream, SystemInformation.SmallIconSize);
                }
                catch
                {
                    if (stream.CanSeek) stream.Position = 0;
                    return new Icon(stream);
                }
            }
        }
        catch { }

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var extracted = Icon.ExtractAssociatedIcon(exePath);
                if (extracted != null) return extracted;
            }
        }
        catch { }

        return (Icon)SystemIcons.Application.Clone();
    }

    public void Dispose()
    {
        _menuWindow.Close();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _fixedIcon.Dispose();
    }
}
