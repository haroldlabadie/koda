using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Koda.App.Services;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _idleIcon;
    private readonly Icon _activeIcon;
    private readonly ToolStripMenuItem _mappingItem;

    public event Action? OpenRequested;
    public event Action? ReconnectRequested;
    public event Action<bool>? MappingToggled;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        _idleIcon = RenderMinimalIcon(recording: false);
        _activeIcon = RenderMinimalIcon(recording: true);

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开 Koda", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("重新连接遥控器", null, (_, _) => ReconnectRequested?.Invoke());
        _mappingItem = new ToolStripMenuItem("启用按键映射") { Checked = true, CheckOnClick = true };
        _mappingItem.CheckedChanged += (_, _) => MappingToggled?.Invoke(_mappingItem.Checked);
        menu.Items.Add(_mappingItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "Koda · G9N9N",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OpenRequested?.Invoke();
        };
    }

    public void UpdateState(bool connected, bool recording, bool mappingEnabled)
    {
        _notifyIcon.Icon = recording ? _activeIcon : _idleIcon;
        _notifyIcon.Text = recording
            ? "Koda · 正在录音"
            : (connected ? "Koda · 已连接 G9N9N" : "Koda · 等待遥控器");
        if (_mappingItem.Checked != mappingEnabled)
            _mappingItem.Checked = mappingEnabled;
    }

    private static Icon RenderMinimalIcon(bool recording)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        using var bg = new SolidBrush(Color.FromArgb(0x18, 0x1B, 0x22));
        using var ring = new Pen(recording ? Color.FromArgb(0xE5, 0x59, 0x3C) : Color.FromArgb(0x52, 0x5A, 0x6A), 2.2f);
        g.FillEllipse(bg, 2, 2, 28, 28);
        g.DrawEllipse(ring, 2, 2, 28, 28);

        if (recording)
        {
            using var core = new SolidBrush(Color.FromArgb(0xF0, 0x6A, 0x4E));
            g.FillEllipse(core, 9, 9, 14, 14);
        }
        else
        {
            using var dot = new SolidBrush(Color.FromArgb(0xE5, 0x59, 0x3C));
            g.FillEllipse(dot, 10, 10, 12, 12);
        }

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
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _activeIcon.Dispose();
    }
}
