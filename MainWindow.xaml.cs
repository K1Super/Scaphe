using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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


    private static readonly string[] Weekdays =
    {
        "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"
    };

    private readonly Settings _settings;
    private readonly TrayService _tray;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _glassTimer;
    private readonly ContextMenu _menu;
    private readonly MenuItem _visibilityItem = new() { Header = "隐藏悬浮窗" };
    private readonly MenuItem _topmostItem = new() { Header = "始终置顶", IsCheckable = true };
    private readonly MenuItem _autoStartItem = new() { Header = "开机自动启动", IsCheckable = true };

    private int _lastSecond = -1;
    private DateTime _lastDate = DateTime.MinValue;
    private bool _glassCapturing;
    private bool _dragging;
    private bool _gpuActive;
    private Point _dragOffset;
    private GpuGlass? _gpuGlass;
    private GlassBackdrop.GlassMap? _dragMap;

    public MainWindow()
    {
        InitializeComponent();

        _settings = Settings.Load();
        Topmost = _settings.Topmost;

        _tray = new TrayService();
        _tray.ToggleVisibilityRequested += ToggleVisibility;
        _tray.MenuRequested += ShowMenu;

        _menu = CreateMenu();
        _menu.Opened += (_, _) => UpdateMenuGlass();

        RestorePosition();
        UpdateClock();
        RefreshState();

        _ = Task.Run(RunTimeSyncAsync);

        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _timer.Tick += (_, _) => UpdateClock();

        _glassTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _glassTimer.Tick += (_, _) => UpdateGlass();

        Loaded += (_, _) =>
        {
            _timer.Start();
            _glassTimer.Start();
        };
        LocationChanged += (_, _) => _gpuGlass?.NotifyMoved();
        IsVisibleChanged += (_, _) => RefreshState();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr handle = new WindowInteropHelper(this).Handle;

        // 窗口一创建就从抓屏中排除，启动阶段的底板快照也不会把时钟自己拍进去。
        try
        {
            GpuGlass.ExcludeFromCapture(handle);
        }
        catch (Exception)
        {
            // GPU 初始化会再次尝试；失败时退回 CPU 底板。
        }

        // 首次玻璃底在窗口绘制前同步取好，避免启动时闪出一块深色底板。
        var glass = GlassBackdrop.Capture(handle);
        if (glass is not null)
        {
            Card.Background = glass;
        }

        var gpu = GpuGlass.TryCreate(this);
        if (gpu is not null)
        {
            _gpuGlass = gpu;
            gpu.ImageChanged += (_, _) => ActivateGpuGlass(gpu);
        }
    }

    private void ActivateGpuGlass(GpuGlass gpu)
    {
        if (!ReferenceEquals(_gpuGlass, gpu) || gpu.Image is null)
        {
            return;
        }

        if (!_gpuActive)
        {
            _gpuActive = true;
            // GPU 接管后不再需要 CPU 截图兜底，停掉定时器与快照路径。
            _glassTimer.Stop();
        }

        Card.Background = new ImageBrush(gpu.Image) { Stretch = Stretch.Fill };
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        AnimateOpacity(ClockContent, 1.0, 220);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _timer.Stop();
        _glassTimer.Stop();
        Card.Background = null;
        _gpuGlass?.Dispose();
        _gpuGlass = null;
        SavePosition();
        _tray.Dispose();
        base.OnClosing(e);
    }

    private async void UpdateGlass()
    {
        if (!IsVisible || _menu.IsOpen || _glassCapturing || _dragging || _gpuActive)
        {
            return;
        }

        _glassCapturing = true;
        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            var glass = await Task.Run(() => GlassBackdrop.Capture(handle));
            if (glass is not null && !_dragging)
            {
                Card.Background = glass;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 窗口正在关闭或句柄失效时放弃这一帧玻璃。
        }
        finally
        {
            _glassCapturing = false;
        }
    }

    private void UpdateMenuGlass()
    {
        if (PresentationSource.FromVisual(_menu) is not HwndSource source)
        {
            return;
        }

        var glass = GlassBackdrop.Capture(source.Handle);
        if (glass is null)
        {
            _menu.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
            return;
        }

        _menu.Background = glass;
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

        Activate();
        UpdateGlass();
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
        menu.Items.Add(new Separator());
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
        await TimeService.SyncAsync().ConfigureAwait(false);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            await TimeService.SyncAsync().ConfigureAwait(false);
        }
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
        double left = _settings.Left ?? workArea.Right - Width - EdgeMargin;
        double top = _settings.Top ?? workArea.Top + EdgeMargin;

        var screen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        // 保证窗口至少有可抓取的区域落在屏幕内，避免显示器变更后窗口彻底丢失。
        left = Math.Clamp(left, screen.Left - Width + 72, screen.Right - 72);
        top = Math.Clamp(top, screen.Top, screen.Bottom - 44);

        Left = Math.Round(left);
        Top = Math.Round(top);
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
            UpdateGlass();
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

        if (!_gpuActive)
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            _dragMap = GlassBackdrop.CaptureVirtualScreen(handle);
            if (_dragMap is not null)
            {
                Card.Background = _dragMap.Brush;
                UpdateDragGlass();
            }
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

        var work = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        Left = Math.Clamp(
            Math.Round(screen.X - _dragOffset.X),
            work.Left - Width + 72,
            work.Right - 72);
        Top = Math.Clamp(
            Math.Round(screen.Y - _dragOffset.Y),
            work.Top,
            work.Bottom - 44);

        UpdateDragGlass();
    }

    private void UpdateDragGlass()
    {
        if (_dragMap is null)
        {
            return;
        }

        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (!GlassBackdrop.TryGetWindowRect(handle, out Rect rect))
        {
            return;
        }

        _dragMap.UpdateViewbox(
            (int)Math.Round(rect.X),
            (int)Math.Round(rect.Y),
            (int)Math.Round(rect.Width),
            (int)Math.Round(rect.Height));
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
        _dragMap = null;
        Card.ReleaseMouseCapture();
        SavePosition();
        if (!_gpuActive)
        {
            UpdateGlass();
        }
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
        AnimateOpacity(StatusMark, 1.0, 150);
        CloseButton.IsHitTestVisible = true;
    }

    private void Card_MouseLeave(object sender, MouseEventArgs e)
    {
        AnimateOpacity(CloseButton, 0.0, 160);
        AnimateOpacity(ZoneText, 1.0, 160);
        AnimateOpacity(StatusMark, 0.7, 200);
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
        SetOpacityImmediately(StatusMark, 0.7);
        CloseButton.IsHitTestVisible = false;
    }

    private static void SetOpacityImmediately(UIElement element, double value)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = value;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
