using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace DshShell;

public partial class MainWindow : Window
{
    private readonly string _configPath =
        Path.Combine(DshServer.ShellDataDir, "dsh-desktop.json");

    private DshServer? _server;
    private string _workspace = DshServer.DefaultWorkspace;
    private int _port;
    private string _logPath = "";
    private UpdateCheck? _lastCheck;
    private bool _busy;
    private bool _closing;
    private bool _minimizeToTray = true;
    private TrayIconManager? _tray;

    public MainWindow()
    {
        InitializeComponent();
        _logPath = TryInitLog();
        LoadConfig();
        InitTray();
        Activated += OnFirstActivated;
        Closing += OnClosing;
    }

    /// <summary>创建系统托盘图标：点关闭按钮后由它继续守着后台服务。</summary>
    private void InitTray()
    {
        try
        {
            _tray = new TrayIconManager(this, Log);
            // 诊断用：窗口可见性变化留痕，便于排查「谁又把窗口显示出来了」
            IsVisibleChanged += (_, _) =>
                Log($"窗口可见性变化：IsVisible={IsVisible}，WindowState={WindowState}");
        }
        catch (Exception ex)
        {
            Log("创建托盘图标失败，将保持原来的「关闭即退出」行为：" + ex.Message);
            _tray = null;
            _minimizeToTray = false;
        }
    }

    private void Log(string message)
    {
        try
        {
            File.AppendAllText(_logPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}",
                new UTF8Encoding(false));
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }

    /// <summary>确定可写的日志路径（主目录 → %TEMP% → 桌面），彻底失败也不抛。</summary>
    private static string TryInitLog()
    {
        var candidates = new[]
        {
            Path.Combine(DshUpdate.LogDir, "shell.log"),
            DshServer.FallbackLogPath,
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "DSH-Desktop-shell.log"),
        };

        foreach (var path in candidates)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] --- 桌面壳启动，日志位置确定 ---{Environment.NewLine}",
                    new UTF8Encoding(false));
                return path;
            }
            catch
            {
                // 试下一个候选路径
            }
        }
        return candidates[0];
    }

    private async void OnFirstActivated(object? sender, EventArgs e)
    {
        Activated -= OnFirstActivated;
        await StartEverythingAsync();
    }

    // ---------- 配置 ----------

    private void LoadConfig()
    {
        _port = 17880;
        try
        {
            if (File.Exists(_configPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_configPath));
                if (doc.RootElement.TryGetProperty("webPort", out var p) && p.TryGetInt32(out var port))
                    _port = port;
                if (doc.RootElement.TryGetProperty("workspace", out var w) &&
                    w.GetString() is { Length: > 0 } ws)
                    _workspace = ws;
                // 关闭按钮行为：true（默认）=最小化到托盘后台运行；false=关闭即退出
                if (doc.RootElement.TryGetProperty("minimizeToTray", out var m) &&
                    (m.ValueKind == JsonValueKind.True || m.ValueKind == JsonValueKind.False))
                    _minimizeToTray = m.GetBoolean();
            }
            else
            {
                File.WriteAllText(_configPath, JsonSerializer.Serialize(new
                {
                    webPort = 17880,
                    workspace = _workspace,
                    minimizeToTray = true,
                    note = "webPort=桌面端拉起的 dsh web 端口；workspace=dsh 的默认工作区；" +
                           "minimizeToTray=点关闭时是否最小化到托盘继续后台运行",
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch
        {
            // 配置坏了就用默认值
        }
        Directory.CreateDirectory(_workspace);
    }

    private static bool PortFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private int PickPort()
    {
        for (var candidate = _port; candidate < _port + 40; candidate++)
            if (PortFree(candidate)) return candidate;
        return _port;
    }

    // ---------- 启动 ----------

    private async Task StartEverythingAsync()
    {
        try
        {
            await CheckShellSelfUpdateAsync();
            await LaunchServerAsync();
            _ = CheckForUpdatesOnStartupAsync();
        }
        catch (Exception ex)
        {
            try
            {
                await File.AppendAllTextAsync(_logPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 启动失败：{ex}{Environment.NewLine}");
            }
            catch { /* 忽略 */ }
            ShowFailure(ex);
        }
    }

    private void SetStatus(string status, bool showOverlay = true)
    {
        OverlayStatus.Text = status;
        if (showOverlay)
        {
            Overlay.Visibility = Visibility.Visible;
            View.Visibility = Visibility.Collapsed;
        }
    }

    private async Task LaunchServerAsync()
    {
        var port = PickPort();
        SetStatus($"正在准备启动官方 dsh 服务…\n\n" +
                  $"  端口      : {port}{(port != _port ? $"（{_port} 被占用，已自动换端口）" : "")}\n" +
                  $"  工作区    : {_workspace}\n" +
                  $"  配置目录  : {DshServer.DshHome}\n" +
                  $"  日志      : {_logPath}\n\n首次启动可能需要几十秒，请稍候…");

        _server?.Stop();
        _server = new DshServer(port, _logPath);

        var url = await _server.StartAsync(_workspace, CancellationToken.None);
        await ShowWebAsync(url);
        StatusRight.Text = $"dsh {_lastCheck?.Current ?? DshUpdate.ShellVersion} · 端口 {port}";
    }

    private async Task ShowWebAsync(string url)
    {
        StatusLeft.Text = "服务已就绪：127.0.0.1:" + _server!.Port;

        if (View.CoreWebView2 is null)
        {
            var userData = Path.Combine(DshServer.ShellDataDir, "webview2");
            Directory.CreateDirectory(userData);
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await View.EnsureCoreWebView2Async(env);

            var core = View.CoreWebView2;
            if (core is null)
                throw new InvalidOperationException("WebView2 初始化失败，请确认已安装 Microsoft Edge WebView2 运行时。");

            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                OpenExternal(args.Uri);
            };
            core.NavigationCompleted += (_, args) =>
            {
                var port = _server?.Port;
                StatusLeft.Text = args.IsSuccess
                    ? $"已连接：127.0.0.1:{port}"
                    : $"界面加载失败（{args.WebErrorStatus}），可点“视图 → 刷新界面”重试";
            };
        }

        Overlay.Visibility = Visibility.Collapsed;
        View.Visibility = Visibility.Visible;
        if (View.Source?.ToString() != url)
            View.Source = new Uri(url);
    }

    private void ShowFailure(Exception ex)
    {
        Overlay.Visibility = Visibility.Visible;
        View.Visibility = Visibility.Collapsed;
        OverlayActions.Visibility = Visibility.Visible;
        OverlayStatus.Text =
            $"启动失败：\n{ex.Message}\n\n排查建议：\n" +
            "  1) 确认已安装官方内核：npm install -g @deepseek-ai/dsh\n" +
            $"  2) 查看日志：{_logPath}\n" +
            "  3) 点“重试启动”再试一次";
        StatusLeft.Text = "启动失败";
    }

    // ---------- 更新 ----------

    private async Task CheckShellSelfUpdateAsync()
    {
        var newer = DshUpdate.FindNewerShell();
        if (newer is null) return;
        var answer = MessageBox.Show(
            $"桌面壳有新版本 {newer.Value.Version}（当前 {DshUpdate.ShellVersion}）。\n\n现在切换到新版本吗？",
            "DSH 桌面壳更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = newer.Value.ExePath,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(newer.Value.ExePath)!,
            });
            _closing = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动新版本失败：" + ex.Message, "DSH",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>手动检查：无论有无新版都给出结论。</summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_busy) return;
        SetBusy(true, manual ? "正在检查更新…" : "");
        try
        {
            _lastCheck = await DshUpdate.CheckAsync();
            var kernel = _lastCheck.Latest;
            var hasKernel = kernel is not null && DshUpdate.Compare(kernel, _lastCheck.Current) > 0;
            var plugins = _lastCheck.Plugins;
            var matrix = plugins is { Ok: true } ? DshPlugins.FormatMatrix(plugins) : null;

            if (manual)
            {
                var text = string.Join("\n", _lastCheck.Notes);
                if (matrix is not null) text += "\n\n" + matrix;
                MessageBox.Show(text, "检查更新", MessageBoxButton.OK, MessageBoxImage.Information);
            }

            if (hasKernel)
            {
                StatusLeft.Text = $"发现 dsh 新版本 {kernel}（当前 {_lastCheck.Current}）" +
                                  (plugins is { Ok: true } ? " · " + DshPlugins.OneLine(plugins) : "");
                var attention = plugins is { Ok: true } ? plugins.Attention.Count() : 0;
                var body =
                    $"检测到官方 dsh 内核有新版本。\n\n  当前：{_lastCheck.Current}\n  最新：{kernel}\n\n" +
                    (matrix is not null ? matrix + "\n\n" : "") +
                    "现在更新吗？\n" +
                    "· 升级前会把本地插件的引擎声明自动适配到新内核（保留原声明备份）\n" +
                    "· 升级会先停止本地服务，安装完成后自动重启" +
                    (attention > 0 ? $"\n· 有 {attention} 个插件需要处理：升级后可兼容的请在插件市场更新，作者未适配的需等待" : "");
                var answer = MessageBox.Show(
                    body,
                    "发现新版本",
                    MessageBoxButton.YesNo,
                    attention > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes)
                    await RunKernelUpdateAsync();
                else
                    StatusLeft.Text = $"已跳过本次更新（当前 {_lastCheck.Current}，可用 {kernel}）";
            }
            else if (kernel is not null)
            {
                StatusLeft.Text = $"已是最新版本：{_lastCheck.Current}（dsh 内核）" +
                                  (plugins is { Ok: true } ? " · " + DshPlugins.OneLine(plugins) : "");
                if (plugins is { Ok: true } && plugins.Summary is { } s && s.Incompatible > 0)
                {
                    StatusLeft.Text += $" · 有 {s.Incompatible} 个插件声明不兼容当前内核";
                }
            }
            else
            {
                StatusLeft.Text = "更新检查失败：无法连接 npm 源";
            }
        }
        catch (Exception ex)
        {
            StatusLeft.Text = "更新检查失败：" + ex.Message;
            if (manual)
                MessageBox.Show("检查更新失败：" + ex.Message, "检查更新",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>每次启动都自动检查（静默执行，结果写到状态栏；有新版才弹窗询问）。</summary>
    private async Task CheckForUpdatesOnStartupAsync()
    {
        StatusLeft.Text = "正在检查更新…";
        await Task.Delay(1200);
        await CheckForUpdatesAsync(manual: false);
    }

    private async Task RunKernelUpdateAsync()
    {
        _server?.Stop();
        SetStatus("正在更新官方 dsh 内核…\n\n已停止本地服务，正在通过 npm 安装最新版本，请勿关闭窗口。");
        OverlayActions.Visibility = Visibility.Collapsed;

        var progress = new Progress<string>(text => SetStatus(text));
        var (ok, message) = await DshUpdate.UpdateDshAsync(progress);
        MessageBox.Show(message, ok ? "更新完成" : "更新失败",
            MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);

        await LaunchServerAsync();
        StatusRight.Text = $"dsh {_lastCheck?.Current ?? "?"} · 端口 {_server?.Port}";
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        if (status is { Length: > 0 }) StatusLeft.Text = status;
        View.IsEnabled = !busy;
    }

    // ---------- 菜单动作 ----------

    private void OnReload(object sender, RoutedEventArgs e)
    {
        if (View.CoreWebView2 is null) return;
        View.Reload();
    }

    private void OnDevTools(object sender, RoutedEventArgs e) =>
        View.CoreWebView2?.OpenDevToolsWindow();

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(manual: true);

    private void OnOpenWorkspace(object sender, RoutedEventArgs e) =>
        OpenExternal(_workspace);

    private void OnOpenHome(object sender, RoutedEventArgs e) =>
        OpenExternal(DshServer.DshHome);

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_logPath))
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{_logPath}\"") { UseShellExecute = true });
        else
            MessageBox.Show("日志尚未生成：" + _logPath, "DSH");
    }

    private void OnAbout(object sender, RoutedEventArgs e)
    {
        var runtime = "未知";
        try { runtime = CoreWebView2Environment.GetAvailableBrowserVersionString() ?? "未知"; }
        catch { /* 无 WebView2 运行时 */ }

        MessageBox.Show(
            $"DeepSeek Harness 桌面端（官方 dsh 内核）\n\n" +
            $"  桌面壳版本 : {DshUpdate.ShellVersion}\n" +
            $"  dsh 内核   : {_lastCheck?.Current ?? "未知"}\n" +
            $"  服务地址   : http://127.0.0.1:{_server?.Port}\n" +
            $"  工作区     : {_workspace}\n" +
            $"  DSH_HOME   : {DshServer.DshHome}\n" +
            $"  WebView2   : {runtime}\n" +
            $"  日志       : {_logPath}\n\n" +
            "内核来自 npm 官方包 @deepseek-ai/dsh；本窗口只是它的原生容器。",
            "关于 DSH 桌面端", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        OverlayActions.Visibility = Visibility.Collapsed;
        _ = StartEverythingAsync();
    }

    /// <summary>文件菜单「退出」：真正结束桌面壳（并停止 dsh 服务）。</summary>
    private void OnQuit(object sender, RoutedEventArgs e) => QuitApp();

    /// <summary>文件菜单「隐藏到托盘」：窗口收起，服务继续后台运行。</summary>
    private void OnHideToTray(object sender, RoutedEventArgs e)
    {
        HideToTray();
        Log("已隐藏到托盘，dsh 服务继续后台运行（托盘右键 → 退出 可结束）");
    }

    /// <summary>统一退出入口：托盘右键「退出」和菜单「退出」都走这里。</summary>
    private void QuitApp()
    {
        _closing = true;
        try { _tray?.RequestQuit(); } catch { /* 忽略 */ }
    }

    /// <summary>隐藏窗口到托盘（不停止任何服务）。</summary>
    private void HideToTray()
    {
        try
        {
            _tray?.HideToTray();
            ShowInTaskbar = false;
        }
        catch { /* 忽略 */ }
    }

    /// <summary>从托盘/再次启动图标恢复窗口，并在服务意外退出时自动重启。</summary>
    public void ShowFromTray()
    {
        Log("收到「显示主窗口」请求（托盘或再次启动桌面端）");
        try
        {
            if (_tray is not null) _tray.ShowWindow("外部显示请求");
            else
            {
                Show();
                WindowState = WindowState.Normal;
                ShowInTaskbar = true;
                Activate();
            }
        }
        catch { /* 忽略 */ }

        if (_closing) return;
        if (_server is null || !_server.IsRunning || !IsPortAlive())
        {
            Log("检测到 dsh 服务未在运行，重新拉起…");
            StatusLeft.Text = "服务未在运行，正在重新启动…";
            _ = StartEverythingAsync();
        }
    }

    private bool IsPortAlive()
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var task = client.ConnectAsync(IPAddress.Loopback, _server?.Port ?? _port);
            return task.Wait(TimeSpan.FromMilliseconds(600)) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static void OpenExternal(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开失败：" + ex.Message, "DSH");
        }
    }

    // ---------- 收尾 ----------

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing)
        {
            Cleanup();
            return;
        }

        // 点右上角关闭按钮 = 收进托盘后台继续运行（服务不停），
        // 只有托盘右键「退出」或菜单「退出」才真正结束进程。
        if (_minimizeToTray && _tray is not null)
        {
            e.Cancel = true;
            HideToTray();
            Log("窗口关闭按钮 → 已最小化到托盘，dsh 服务继续后台运行");
            return;
        }

        _closing = true;
        Cleanup();
    }

    /// <summary>退出前的收尾：摘掉 WebView2（否则它会和 dsh 子进程互锁）并结束服务进程树。</summary>
    private void Cleanup()
    {
        try
        {
            if (View.CoreWebView2 is not null)
            {
                View.Dispose();
                View.Visibility = Visibility.Collapsed;
            }
        }
        catch { /* 忽略 */ }

        try { _server?.Stop(); } catch { /* 忽略 */ }

        try
        {
            _tray?.Dispose();
            _tray = null;
        }
        catch { /* 忽略 */ }
    }
}
