using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer;

public partial class FloatingBarWindow : Window
{
    private bool _dragging;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    public event Action? PlayPauseClicked;
    public event Action? StopClicked;
    public event Action? PrevClicked;
    public event Action? NextClicked;
    public event Action? ShowMainClicked;
    public event Action? HideRequested;

    public FloatingBarWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowBoundsHelper.SetNoActivateToolWindow(hwnd);
        };
    }

    public void UpdateSong(string title, string presetShort, double speed)
    {
        TxtTitle.Text = string.IsNullOrWhiteSpace(title) ? "未选择曲谱" : title;
        TxtPresetInfo.Text = $"{presetShort} · {speed:0.0}x";
    }

    public void UpdateState(PlaybackState state, int countdownSec = 0)
    {
        switch (state)
        {
            case PlaybackState.CountingDown:
                BtnPlayPause.Content = $"⏳ {countdownSec}s";
                TxtTitle.Foreground = (Brush)FindResource("WarningBrush");
                break;
            case PlaybackState.Playing:
                BtnPlayPause.Content = "⏸ 暂停";
                TxtTitle.Foreground = (Brush)FindResource("SuccessBrush");
                break;
            case PlaybackState.Paused:
                BtnPlayPause.Content = "▶ 继续";
                TxtTitle.Foreground = (Brush)FindResource("TextPrimaryBrush");
                break;
            default:
                BtnPlayPause.Content = "▶ 播放";
                TxtTitle.Foreground = (Brush)FindResource("TextPrimaryBrush");
                break;
        }
    }

    public void UpdateProgress(double currentMs, double totalMs)
    {
        ProgressBar.Maximum = Math.Max(1, totalMs);
        ProgressBar.Value = Math.Clamp(currentMs, 0, ProgressBar.Maximum);
        TxtTime.Text = $"{LibrarySongItem.FormatMs(currentMs)} / {LibrarySongItem.FormatMs(totalMs)}";
    }

    public void UpdateActiveKeys(string keys)
    {
        if (string.IsNullOrWhiteSpace(keys))
        {
            KeysBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtActiveKeys.Text = keys;
            KeysBadge.Visibility = Visibility.Visible;
        }
    }

    private void RootBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && IsInsideButton(dep)) return;
        _dragging = true;
        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartLeft = Left;
        _dragStartTop = Top;
        RootBorder.CaptureMouse();
        e.Handled = true;
    }

    private void RootBorder_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var cur = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _dragStartLeft + (cur.X - _dragStartScreen.X) / dpi.DpiScaleX;
        Top = _dragStartTop + (cur.Y - _dragStartScreen.Y) / dpi.DpiScaleY;
    }

    private void RootBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        RootBorder.ReleaseMouseCapture();
        WindowBoundsHelper.EnsureOnScreen(this);
    }

    private static bool IsInsideButton(DependencyObject obj)
    {
        while (obj != null)
        {
            if (obj is System.Windows.Controls.Button) return true;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return false;
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseClicked?.Invoke();
    private void BtnStop_Click(object sender, RoutedEventArgs e) => StopClicked?.Invoke();
    private void BtnPrev_Click(object sender, RoutedEventArgs e) => PrevClicked?.Invoke();
    private void BtnNext_Click(object sender, RoutedEventArgs e) => NextClicked?.Invoke();
    private void BtnShowMain_Click(object sender, RoutedEventArgs e) => ShowMainClicked?.Invoke();
    private void BtnHide_Click(object sender, RoutedEventArgs e) => HideRequested?.Invoke();
}
