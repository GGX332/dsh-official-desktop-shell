using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace DshShell;

/// <summary>
/// 托盘常驻：点窗口关闭按钮时不退出，而是隐藏到通知区域（后台继续跑 dsh 服务）；
/// 左键单击/双击托盘图标 → 重新显示窗口；右键托盘 → 「显示主窗口 / 退出」。
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private readonly Window _window;
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _showItem;
    private readonly WinForms.ToolStripMenuItem _hideItem;
    private readonly WinForms.ToolStripMenuItem _quitItem;
    private readonly Action<string>? _log;
    private bool _disposed;

    /// <summary>用户通过托盘菜单选择「退出」时置位，随后窗口真正关闭。</summary>
    public bool QuitRequested { get; private set; }

    public TrayIconManager(Window window, Action<string>? log = null)
    {
        _window = window;
        _log = log;

        _showItem = new WinForms.ToolStripMenuItem("显示主窗口(&O)");
        _showItem.Click += (_, _) => RunOnUi(() => ShowWindow("托盘菜单「显示主窗口」"));

        _hideItem = new WinForms.ToolStripMenuItem("隐藏到托盘(&H)");
        _hideItem.Click += (_, _) => RunOnUi(HideToTray);

        _quitItem = new WinForms.ToolStripMenuItem("退出 DeepSeek Harness(&X)");
        _quitItem.Click += (_, _) => RunOnUi(RequestQuit);

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_showItem);
        menu.Items.Add(_hideItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_quitItem);

        _icon = new WinForms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "DeepSeek Harness（后台运行中）\n双击打开主界面，右键可退出",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => RunOnUi(() => ShowWindow("托盘双击"));
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) RunOnUi(() => ShowWindow("托盘单击"));
        };
        _log?.Invoke("托盘图标已就绪（左键打开主界面，右键菜单可退出）");
    }

    /// <summary>把窗口显示到前台（从托盘恢复）。</summary>
    public void ShowWindow(string reason = "未指明")
    {
        try
        {
            var w = _window;
            _log?.Invoke($"显示主窗口（来源：{reason}）");
            if (!w.IsVisible) w.Show();
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.ShowInTaskbar = true;
            w.Activate();
            w.Topmost = true;
            w.Topmost = false;
            w.Focus();
        }
        catch
        {
            // 窗口正在销毁等边界情况，忽略
        }
    }

    /// <summary>隐藏窗口到托盘（服务继续在后台运行）。</summary>
    public void HideToTray()
    {
        try
        {
            _window.Hide();
            _window.ShowInTaskbar = false;
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>托盘菜单「退出」：真正结束桌面壳（同时会停止 dsh 服务）。</summary>
    public void RequestQuit()
    {
        QuitRequested = true;
        try { _icon.Visible = false; } catch { /* 忽略 */ }
        try
        {
            var app = System.Windows.Application.Current;
            if (app is null) return;
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            // 先走正常关闭流程（MainWindow.OnClosing 会摘掉 WebView2 并停掉服务），
            // 再兜底强制退出，避免 WebView2 与子进程互锁时关不掉。
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                try { _window.Close(); } catch { /* 忽略 */ }
                try { app.Shutdown(); } catch { /* 忽略 */ }
            }), DispatcherPriority.Normal);
        }
        catch
        {
            // 忽略
        }
    }

    private void RunOnUi(Action action)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null) return;
            if (dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>托盘图标：优先用嵌入的 dsh.ico，其次取 exe 自带图标。</summary>
    private static Icon LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/dsh.ico", UriKind.Absolute);
            using var stream = System.Windows.Application.GetResourceStream(uri)?.Stream;
            if (stream is not null)
                return new Icon(stream); // Icon 会自行复制位图数据，可安全关闭流
        }
        catch
        {
            // 落到 exe 图标
        }

        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                var extracted = Icon.ExtractAssociatedIcon(exe);
                if (extracted is not null) return extracted;
            }
        }
        catch
        {
            // 落到系统图标
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _icon.Visible = false; } catch { /* 忽略 */ }
        try { _icon.ContextMenuStrip?.Dispose(); } catch { /* 忽略 */ }
        try { _icon.Dispose(); } catch { /* 忽略 */ }
    }
}
