using System.Drawing;
using System.Windows.Forms;
using Koda.App.Windows;
using Koda.Core.Config;
using Koda.Core.Interfaces;
using Koda.Core.Localization;

namespace Koda.App.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _fixedIcon;
    private readonly TrayMenuWindow _menuWindow;
    private ConnectionState _lastConnState = ConnectionState.Disconnected;
    private bool _lastRecording;
    private bool _lastMappingEnabled = true;
    private long _lastBalloonTick;
    private int _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal Icon? CurrentIcon => IsDisposed ? null : _notifyIcon.Icon;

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
            Text = KodaStrings.T("Koda · 等待遥控器", "Koda · Waiting for remote"),
            Visible = true
        };
        KodaStrings.LanguageChanged += OnLanguageChanged;
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (IsDisposed) return;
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

    private void OnLanguageChanged(AppLanguage _)
    {
        if (IsDisposed) return;
        try
        {
            _menuWindow.Dispatcher.BeginInvoke(() =>
            {
                if (!IsDisposed)
                    UpdateState(_lastConnState, _lastRecording, _lastMappingEnabled);
            });
        }
        catch { }
    }

    public void UpdateState(ConnectionState connectionState, bool recording, bool mappingEnabled)
    {
        if (IsDisposed) return;
        _lastConnState = connectionState;
        _lastRecording = recording;
        _lastMappingEnabled = mappingEnabled;

        try
        {
            _notifyIcon.Text = recording
                ? KodaStrings.T("Koda · 正在录音", "Koda · Recording")
                : connectionState switch
                {
                    ConnectionState.Connected => KodaStrings.T("Koda · 已连接遥控器", "Koda · Connected"),
                    ConnectionState.Connecting => KodaStrings.T("Koda · 正在连接遥控器", "Koda · Connecting"),
                    ConnectionState.Error => KodaStrings.T("Koda · 遥控器连接故障", "Koda · Connection error"),
                    _ => KodaStrings.T("Koda · 未连接遥控器", "Koda · Disconnected")
                };
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (!IsDisposed)
            _menuWindow.UpdateState(connectionState, recording, mappingEnabled);
    }

    public void ShowNotice(string message, bool isError = false)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(message)) return;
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        KodaStrings.LanguageChanged -= OnLanguageChanged;
        try { _menuWindow.ForceClose(); } catch { }
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }
        try { _fixedIcon.Dispose(); } catch { }
    }
}
