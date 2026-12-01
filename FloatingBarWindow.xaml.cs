using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer;

public partial class FloatingBarWindow : Window
{
    private const int WM_NCHITTEST = 0x0084;
    private static readonly IntPtr HTTRANSPARENT = new(-1);
    private static readonly IntPtr HTCLIENT = new(1);

    private bool _dragging;
    private bool _isLocked;
    private double _baseOpacity = 0.92;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;

    public event Action? PlayPauseClicked;
    public event Action? StopClicked;
    public event Action? PrevClicked;
    public event Action? NextClicked;
    public event Action? HideRequested;
    public event Action<bool>? LockStateChanged;

    public bool IsLocked => _isLocked;

    public FloatingBarWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowBoundsHelper.SetNoActivateToolWindow(hwnd);
            if (HwndSource.FromHwnd(hwnd) is HwndSource src)
            {
                src.AddHook(WndProc);
            }
        };
    }

    public void SetLocked(bool locked, bool notify = false)
    {
        _isLocked = locked;
        if (_isLocked && _dragging)
        {
            _dragging = false;
            RootBorder.ReleaseMouseCapture();
        }

        BtnLock.Content = _isLocked ? "🔒" : "🔓";
        BtnLock.ToolTip = _isLocked ? "已锁定（鼠标可穿透，再次点击解锁）" : "锁定悬浮条（锁定后仅查看，鼠标可穿透）";
        BtnLock.Style = (Style)FindResource(_isLocked ? "PrimaryButton" : "GhostButton");

        TxtDragHandle.Visibility = _isLocked ? Visibility.Collapsed : Visibility.Visible;
        BtnHide.Visibility = _isLocked ? Visibility.Collapsed : Visibility.Visible;
        PanelControls.IsHitTestVisible = !_isLocked;
        PanelControls.Opacity = _isLocked ? 0.65 : 1.0;
        RootBorder.Opacity = _baseOpacity;

        if (notify) LockStateChanged?.Invoke(_isLocked);
    }

    public void SetBaseOpacity(double opacity)
    {
        _baseOpacity = Math.Clamp(opacity, 0.25, 1.0);
        RootBorder.Opacity = _baseOpacity;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST && _isLocked)
        {
            long lp = lParam.ToInt64();
            int screenX = (short)(lp & 0xFFFF);
            int screenY = (short)((lp >> 16) & 0xFFFF);

            if (IsPointOverLockButton(screenX, screenY))
            {
                handled = true;
                return HTCLIENT;
            }

            handled = true;
            return HTTRANSPARENT;
        }
        return IntPtr.Zero;
    }

    private bool IsPointOverLockButton(int screenX, int screenY)
    {
        if (BtnLock == null || !BtnLock.IsVisible || BtnLock.ActualWidth <= 0 || BtnLock.ActualHeight <= 0)
            return false;

        try
        {
            var topLeft = BtnLock.PointToScreen(new Point(0, 0));
            var bottomRight = BtnLock.PointToScreen(new Point(BtnLock.ActualWidth, BtnLock.ActualHeight));
            // Give 2px generous hit padding around the lock icon for easy unlocking
            return screenX >= topLeft.X - 2 && screenX <= bottomRight.X + 2
                && screenY >= topLeft.Y - 2 && screenY <= bottomRight.Y + 2;
        }
        catch
        {
            return false;
        }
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
        if (_isLocked) return;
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
        if (!_dragging || _isLocked) return;
        var cur = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        Left = _dragStartLeft + (cur.X - _dragStartScreen.X) / dpi.DpiScaleX;
        Top = _dragStartTop + (cur.Y - _dragStartScreen.Y) / dpi.DpiScaleY;
    }

    private void RootBorder_MouseLeftButtonUp(object sender, MouseEventArgs e)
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

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e) { if (!_isLocked) PlayPauseClicked?.Invoke(); }
    private void BtnStop_Click(object sender, RoutedEventArgs e) { if (!_isLocked) StopClicked?.Invoke(); }
    private void BtnPrev_Click(object sender, RoutedEventArgs e) { if (!_isLocked) PrevClicked?.Invoke(); }
    private void BtnNext_Click(object sender, RoutedEventArgs e) { if (!_isLocked) NextClicked?.Invoke(); }
    private void BtnLock_Click(object sender, RoutedEventArgs e) => SetLocked(!_isLocked, notify: true);
    private void BtnHide_Click(object sender, RoutedEventArgs e) { if (!_isLocked) HideRequested?.Invoke(); }
}
