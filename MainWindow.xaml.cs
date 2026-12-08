using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;

namespace Scaphe;

public partial class MainWindow : Window
{
    private const double EdgeMargin = 28;

    private static readonly int TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    private static readonly string[] Weekdays =
    {
        "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"
    };

    private readonly Settings _settings;
    private readonly TrayService _tray;
    private readonly DispatcherTimer _timer;
    private readonly ContextMenu _menu;
    private readonly MenuItem _visibilityItem = new() { Header = "隐藏悬浮窗" };
    private readonly MenuItem _topmostItem = new() { Header = "始终置顶", IsCheckable = true };
    private readonly MenuItem _autoStartItem = new() { Header = "开机自动启动", IsCheckable = true };

    private int _lastSecond = -1;
    private DateTime _lastDate = DateTime.MinValue;
    private bool _dragging;
    private Point _dragOffset;

    public MainWindow()
    {
        InitializeComponent();

        _settings = Settings.Load();
        Topmost = _settings.Topmost;

        _tray = new TrayService();
        _tray.ToggleVisibilityRequested += ToggleVisibility;
        _tray.MenuRequested += ShowMenu;

        _menu = CreateMenu();

        RestorePosition();
        UpdateClock();
        RefreshState();

        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _timer.Tick += (_, _) => UpdateClock();

        Loaded += (_, _) => StartClock();
        IsVisibleChanged += (_, _) =>
        {
            RefreshState();
            if (IsVisible)
            {
                // 显示器拓扑可能在隐藏期间变化，恢复显示时先把窗口拉回可用屏幕。
                ClampToScreen();
                StartClock();
            }
            else
            {
                // 隐藏后窗口不再呈现，停止计时避免空转占用渲染与电源预算。
                _timer.Stop();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        AnimateOpacity(ClockContent, 1.0, 100);

        // 首帧完成后再同步时间，避免网络初始化与窗口呈现争用启动资源。
        _ = Task.Run(RunTimeSyncAsync);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _timer.Stop();
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.RemoveHook(WndProc);
        }

        SavePosition();
        _tray.Dispose();
        base.OnClosing(e);
    }

    /// <summary>从托盘或重复启动唤醒时，把窗口带回前台。</summary>
    public void BringToFront()
    {
        if (!IsVisible)
        {
            Show();
            ResetHoverState();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        ClampToScreen();
        Activate();
    }

    private ContextMenu CreateMenu()
    {
        _visibilityItem.Click += (_, _) =>
            Dispatcher.BeginInvoke(new Action(ToggleVisibility), DispatcherPriority.Background);
        _topmostItem.Click += (_, _) => SetTopmost(_topmostItem.IsChecked);
        _autoStartItem.Click += (_, _) => SetAutoStart(_autoStartItem.IsChecked);

        var exitItem = new MenuItem { Header = "退出" };
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Background);

        var menu = new ContextMenu();
        menu.Items.Add(_visibilityItem);
        menu.Items.Add(_topmostItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(exitItem);
        return menu;
    }

    private void ShowMenu()
    {
        // 延后一帧，等触发菜单的鼠标事件结束后再打开；MousePoint 需要放置目标才能随光标定位。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _menu.PlacementTarget = Card;
            _menu.Placement = PlacementMode.MousePoint;
            _menu.IsOpen = true;
        }), DispatcherPriority.Input);
    }

    private static async Task RunTimeSyncAsync()
    {
        var interval = TimeSpan.FromMinutes(30);
        var retryInterval = TimeSpan.FromMinutes(2);
        TimeSpan delay = TimeSpan.Zero;

        while (true)
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay).ConfigureAwait(false);
            }

            // 开机自启时网络往往尚未就绪，失败后缩短重试间隔，成功后回到常规周期。
            bool synced = await TimeService.SyncAsync().ConfigureAwait(false);
            delay = synced ? interval : retryInterval;
        }
    }

    private void StartClock()
    {
        UpdateClock();
        _timer.Start();
    }

    private void UpdateClock()
    {
        DateTimeOffset now = TimeService.Now;

        if (now.Second != _lastSecond)
        {
            HourRun.Text = now.Hour.ToString("00", CultureInfo.InvariantCulture);
            MinuteRun.Text = now.Minute.ToString("00", CultureInfo.InvariantCulture);
            SecondRun.Text = now.Second.ToString("00", CultureInfo.InvariantCulture);
            _lastSecond = now.Second;
        }

        if (now.Date != _lastDate)
        {
            DateText.Text = string.Concat(
                now.Year.ToString(CultureInfo.InvariantCulture), ".",
                now.Month.ToString("00", CultureInfo.InvariantCulture), ".",
                now.Day.ToString("00", CultureInfo.InvariantCulture));
            WeekdayText.Text = Weekdays[(int)now.DayOfWeek];
            _lastDate = now.Date;
        }

        Scale.Progress = (now.Second + now.Millisecond / 1000.0) / 60.0;
    }

    private void RestorePosition()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = _settings.Left ?? workArea.Right - Width - EdgeMargin;
        Top = _settings.Top ?? workArea.Top + EdgeMargin;
        ClampToScreen();
    }

    private void ClampToScreen()
    {
        (Left, Top) = ClampToBounds(Left, Top);
    }

    private (double Left, double Top) ClampToBounds(double left, double top)
    {
        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        // 保证窗口至少有可抓取的区域落在屏幕内，避免显示器变更后窗口彻底丢失。
        return (
            Math.Round(Math.Clamp(left, screen.Left - Width + 72, screen.Right - 72)),
            Math.Round(Math.Clamp(top, screen.Top, screen.Bottom - 44)));
    }

    private void SavePosition()
    {
        _settings.Left = Left;
        _settings.Top = Top;
        _settings.Save();
    }

    private void RefreshState()
    {
        bool autoStart = AutoStart.IsEnabled;
        _topmostItem.IsChecked = Topmost;
        _autoStartItem.IsChecked = autoStart;
        _visibilityItem.Header = IsVisible ? "隐藏悬浮窗" : "显示悬浮窗";
    }

    private void SetTopmost(bool value)
    {
        Topmost = value;
        _settings.Topmost = value;
        _settings.Save();
        RefreshState();
    }

    private void SetAutoStart(bool enabled)
    {
        try
        {
            AutoStart.SetEnabled(enabled);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or System.Security.SecurityException)
        {
            MessageBox.Show(this, "无法更新开机启动设置：" + ex.Message, "Scaphe",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        RefreshState();
    }

    private void ToggleVisibility()
    {
        if (IsVisible)
        {
            Hide();
            ResetHoverState();
        }
        else
        {
            Show();
            ResetHoverState();
            Activate();
        }
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        _dragOffset = e.GetPosition(this);
        _dragging = true;
        if (!Card.CaptureMouse())
        {
            _dragging = false;
            return;
        }

        e.Handled = true;
    }

    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point screen = PointToScreen(e.GetPosition(this));
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } compositionTarget)
        {
            // PointToScreen 返回设备像素，而窗口位置使用 DIP；高 DPI 下不换算会让光标与窗口错位。
            screen = compositionTarget.TransformFromDevice.Transform(screen);
        }

        (double left, double top) = ClampToBounds(
            screen.X - _dragOffset.X,
            screen.Y - _dragOffset.Y);
        Left = left;
        Top = top;
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            EndDrag();
        }
    }

    private void Card_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            EndDrag();
        }
    }

    private void EndDrag()
    {
        _dragging = false;
        Card.ReleaseMouseCapture();
        SavePosition();
    }

    private void Card_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowMenu();
        e.Handled = true;
    }

    private void Card_MouseEnter(object sender, MouseEventArgs e)
    {
        AnimateOpacity(CloseButton, 1.0, 130);
        AnimateOpacity(ZoneText, 0.0, 130);
        CloseButton.IsHitTestVisible = true;
    }

    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        AnimateOpacity(CloseButton, 0.0, 160);
        AnimateOpacity(ZoneText, 1.0, 160);
        CloseButton.IsHitTestVisible = false;
    }

    private static void AnimateOpacity(UIElement element, double target, int milliseconds)
    {
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>窗口隐藏时不会触发 MouseLeave，恢复显示时需要回到未悬浮状态。</summary>
    private void ResetHoverState()
    {
        SetOpacityImmediately(CloseButton, 0);
        SetOpacityImmediately(ZoneText, 1);
        CloseButton.IsHitTestVisible = false;
    }

    private static void SetOpacityImmediately(UIElement element, double value)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = value;
    }

    /// <summary>资源管理器重启会清空通知区域，收到系统广播后恢复托盘图标。</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (TaskbarCreatedMessage != 0 && msg == TaskbarCreatedMessage)
        {
            _tray.RestoreIcon();
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegisterWindowMessage(string lpString);

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
