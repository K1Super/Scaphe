using System.Threading;
using System.Windows;

namespace Scaphe;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\Scaphe.SingleInstance";
    private const string ShowEventName = @"Local\Scaphe.ShowWindow";
    private const string QuitEventName = @"Local\Scaphe.Quit";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showSignal;
    private EventWaitHandle? _quitSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 安装器覆盖文件前需要让常驻实例走完整关闭流程，避免强制终止导致托盘与设置状态残留。
        if (Array.Exists(e.Args, arg => string.Equals(arg, "--quit", StringComparison.OrdinalIgnoreCase)))
        {
            RequestQuit();
            Shutdown();
            return;
        }

        _instanceMutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            SignalExistingInstance();
            Shutdown();
            return;
        }

        base.OnStartup(e);

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        var listener = new Thread(() => ListenForSignals(window))
        {
            IsBackground = true,
            Name = "AppSignals"
        };
        listener.Start();
    }

    /// <summary>通知已运行实例正常关闭；没有实例时立即返回。</summary>
    private static void RequestQuit()
    {
        try
        {
            if (!Mutex.TryOpenExisting(MutexName, out Mutex? existing) || existing is null)
            {
                return;
            }

            using (existing)
            {
                for (int attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        using EventWaitHandle signal = EventWaitHandle.OpenExisting(QuitEventName);
                        signal.Set();
                        return;
                    }
                    catch (WaitHandleCannotBeOpenedException)
                    {
                        // 已有实例可能仍在创建信号，短暂重试后放弃。
                        Thread.Sleep(50);
                    }
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 跨会话访问被拒绝时由安装器自行处理，启动流程不阻塞。
        }
    }

    /// <summary>重复启动时唤醒已有窗口，而不是静默退出。</summary>
    private static void SignalExistingInstance()
    {
        try
        {
            using EventWaitHandle signal = EventWaitHandle.OpenExisting(ShowEventName);
            signal.Set();
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            // 已有实例尚未创建信号，或跨权限访问被拒绝时，本次启动直接退出。
        }
    }

    private void ListenForSignals(MainWindow window)
    {
        try
        {
            WaitHandle[] signals = { _showSignal!, _quitSignal! };
            while (true)
            {
                int index = WaitHandle.WaitAny(signals);
                if (index == 0)
                {
                    Dispatcher.BeginInvoke(new Action(window.BringToFront));
                }
                else if (index == 1)
                {
                    Dispatcher.BeginInvoke(new Action(window.Close));
                    return;
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // 应用退出释放信号后监听线程自然结束。
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showSignal?.Dispose();
        _quitSignal?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
