using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MidiAutoPlayer.Core;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer;

public partial class FloatingBarWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private IntPtr _hwnd;
    private bool _dragging;
    private bool _isLocked;
    private bool _isClickThroughApplied;
    private double _baseOpacity = 0.92;
    private Point _dragStartScreen;
    private double _dragStartLeft;
    private double _dragStartTop;
    private readonly DispatcherTimer _unlockHoverTimer;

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
        _unlockHoverTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _unlockHoverTimer.Tick += UnlockHoverTimer_Tick;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            WindowBoundsHelper.SetNoActivateToolWindow(_hwnd);
            ApplyWin32ClickThrough(_isLocked);
        };
        Closed += (_, _) => _unlockHoverTimer.Stop();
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

        if (_isLocked)
        {
            ApplyWin32ClickThrough(true);
            _unlockHoverTimer.Start();
        }
        else
        {
            _unlockHoverTimer.Stop();
            ApplyWin32ClickThrough(false);
        }

        if (notify) LockStateChanged?.Invoke(_isLocked);
    }

    public void SetBaseOpacity(double opacity)
    {
        _baseOpacity = Math.Clamp(opacity, 0.25, 1.0);
        RootBorder.Opacity = _baseOpacity;
    }

    private void UnlockHoverTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isLocked || !IsVisible || _hwnd == IntPtr.Zero) return;
        if (!GetCursorPos(out var pt)) return;

        // Only disable WS_EX_TRANSPARENT while cursor is directly over the small 🔒 unlock button
        bool overLock = IsPointOverLockButton(pt.X, pt.Y);
        ApplyWin32ClickThrough(!overLock);
    }

    private void ApplyWin32ClickThrough(bool enable)
    {
        if (_hwnd == IntPtr.Zero || _isClickThroughApplied == enable) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int next = enable ? (ex | WS_EX_TRANSPARENT) : (ex & ~WS_EX_TRANSPARENT);
        SetWindowLong(_hwnd, GWL_EXSTYLE, next);
        _isClickThroughApplied = enable;
    }

    private bool IsPointOverLockButton(int screenX, int screenY)
    {
        if (BtnLock == null || !BtnLock.IsVisible || BtnLock.ActualWidth <= 0 || BtnLock.ActualHeight <= 0)
            return false;

        try
        {
            var topLeft = BtnLock.PointToScreen(new Point(0, 0));
            var bottomRight = BtnLock.PointToScreen(new Point(BtnLock.ActualWidth, BtnLock.ActualHeight));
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

    private static bool IsInsideButton(DependencyObject? obj)
    {
        while (obj != null)
        {
            if (obj is System.Windows.Controls.Button) return true;
            obj = obj is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(obj)
                : LogicalTreeHelper.GetParent(obj);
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
