using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Koda.App.Windows;

public partial class VoiceHudWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly DispatcherTimer _clockTimer;
    private DateTime _startedAt;
    private float _smoothedLevel;
    private static readonly double[] BarWeights = [0.45, 0.72, 0.92, 1.0, 0.88, 0.65, 0.42];

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public VoiceHudWindow()
    {
        InitializeComponent();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _clockTimer.Tick += (_, _) =>
        {
            var elapsed = DateTime.Now - _startedAt;
            TimerText.Text = $"{(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        };
        SourceInitialized += (_, _) => ApplyClickThrough();
    }

    private void ApplyClickThrough()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        int style = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    public void ShowListening(string label = "聆听中")
    {
        ModeLabel.Text = label;
        _startedAt = DateTime.Now;
        TimerText.Text = "00:00";
        UpdateLevel(0.12f);
        PositionBottomCenter();
        if (!IsVisible) Show();
        _clockTimer.Start();
    }

    public void HideHud()
    {
        _clockTimer.Stop();
        _smoothedLevel = 0f;
        if (IsVisible) Hide();
    }

    public void UpdateLevel(float level)
    {
        _smoothedLevel = _smoothedLevel * 0.55f + Math.Clamp(level, 0f, 1f) * 0.45f;
        for (int i = 0; i < MeterBars.Children.Count && i < BarWeights.Length; i++)
        {
            if (MeterBars.Children[i] is Border bar)
            {
                double h = 3.0 + Math.Min(1.0, _smoothedLevel * 1.15) * BarWeights[i] * 13.0;
                bar.Height = Math.Clamp(h, 3.0, 16.0);
            }
        }
    }

    private void PositionBottomCenter()
    {
        var work = SystemParameters.WorkArea;
        UpdateLayout();
        double w = ActualWidth > 0 ? ActualWidth : 210;
        double h = ActualHeight > 0 ? ActualHeight : 56;
        Left = work.Left + (work.Width - w) / 2.0;
        Top = work.Bottom - h - 22;
    }
}
