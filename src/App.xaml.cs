using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace DshShell;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\DSH-Official-Desktop-Shell";
    private const string ShowEventName = @"Local\DSH-Official-Desktop-Shell-Show";

    private Mutex? _single;
    private EventWaitHandle? _showEvent;
    private Thread? _watcher;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 同一时间只允许一个桌面壳（避免多个 dsh 服务抢端口）
        _single = new Mutex(true, MutexName, out var created);
        if (!created)
        {
            // 已经有壳在跑（可能正躲在托盘里）：通知它把窗口显示出来，然后本次退出。
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
                {
                    existing.Set();
                    existing.Dispose();
                }
                else
                {
                    // 找不到事件（旧版本）时至少提醒用户
                    System.Windows.MessageBox.Show(
                        "DeepSeek Harness 桌面端已在运行。\n\n" +
                        "它可能正在后台（系统托盘）运行：请查看任务栏右下角的托盘图标，\n" +
                        "左键单击托盘图标即可打开主界面。",
                        "DSH", System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Information);
                }
            }
            catch
            {
                // 忽略
            }

            _single.Dispose();
            _single = null;
            Dispatcher.BeginInvoke(new Action(Shutdown), DispatcherPriority.Normal);
            return;
        }

        // 常驻托盘：窗口关闭不等于程序退出，只有托盘菜单「退出」才结束进程。
        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;

        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            _watcher = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        if (!_showEvent.WaitOne()) continue;
                    }
                    catch
                    {
                        return; // 句柄已释放
                    }

                    try
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (MainWindow is MainWindow w) w.ShowFromTray();
                        }), DispatcherPriority.Normal);
                    }
                    catch
                    {
                        // 退出过程中忽略
                    }
                }
            })
            { IsBackground = true, Name = "DSH-ShowWatcher" };
            _watcher.Start();
        }
        catch
        {
            // 通知机制不可用不影响主流程
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _showEvent?.Set(); } catch { /* 唤醒等待线程好让它退出 */ }
        try { _showEvent?.Dispose(); } catch { /* 忽略 */ }
        try { _single?.ReleaseMutex(); } catch { /* 忽略 */ }
        _single?.Dispose();
        base.OnExit(e);
    }
}
