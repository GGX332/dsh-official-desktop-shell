using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DshShell;

/// <summary>
/// 负责拉起并托管官方 dsh（npm 全局包 @deepseek-ai/dsh）的 web 服务进程。
/// 不自带任何 dsh 逻辑，只用官方 CLI。
/// </summary>
public sealed class DshServer
{
    private static readonly Regex UrlRegex =
        new(@"https?://127\.0\.0\.1:\d+/\S*", RegexOptions.Compiled);

    private readonly string _logPath;
    private readonly object _logLock = new();
    private Process? _proc;
    private string? _url;

    public DshServer(int port, string logPath)
    {
        Port = port;
        _logPath = logPath;
    }

    public int Port { get; }
    public string? Url => _url;
    public bool IsRunning => _proc is { HasExited: false };

    /// <summary>用户级 npm 全局目录（node / dsh.cmd 所在处）。</summary>
    public static string NodeDir =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "nodejs");

    public static string DshCmdPath => Path.Combine(NodeDir, "dsh.cmd");

    /// <summary>官方 dsh 默认 home（配置与会话都在这里）。</summary>
    public static string DshHome =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");

    /// <summary>桌面壳自身的运行数据目录（日志、WebView2 缓存等）。</summary>
    public static string ShellDataDir =>
        Path.Combine(DshHome, "desktop-shell");

    /// <summary>默认工作区。</summary>
    public static string DefaultWorkspace =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DSH-Workspace");

    /// <summary>日志兜底路径：主日志目录不可写时退到 %TEMP%。</summary>
    public static string FallbackLogPath =>
        Path.Combine(Path.GetTempPath(), "dsh-desktop-shell.log");

    private void Log(string line)
    {
        var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}";
        lock (_logLock)
        {
            try
            {
                File.AppendAllText(_logPath, text, new UTF8Encoding(false));
                return;
            }
            catch
            {
                // 落到兜底路径
            }
            try
            {
                File.AppendAllText(FallbackLogPath, text, new UTF8Encoding(false));
            }
            catch
            {
                // 彻底写不进去也不影响主流程
            }
        }
    }

    /// <summary>启动 dsh web 并等待它打印出服务地址。</summary>
    public async Task<string> StartAsync(string workspace, CancellationToken ct)
    {
        if (!File.Exists(DshCmdPath))
            throw new FileNotFoundException(
                $"找不到官方 dsh 命令：{DshCmdPath}\r\n请先安装：npm install -g @deepseek-ai/dsh", DshCmdPath);

        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(DshHome);
        Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);

        Log($"--- 启动 dsh web，端口 {Port}，工作区 {workspace} ---");

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /s /c \"\"{DshCmdPath}\" web --host 127.0.0.1 --port {Port} --no-open\"",
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["PATH"] = NodeDir + ";" + psi.Environment["PATH"];
        psi.Environment["DSH_HOME"] = DshHome;
        psi.Environment["DSH_WORKSPACE"] = workspace;

        _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Handle(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var text = line.Trim();
            Log("[dsh] " + text);
            if (_url is null)
            {
                var m = UrlRegex.Match(text);
                if (m.Success)
                {
                    _url = m.Value;
                    ready.TrySetResult(m.Value);
                }
            }
        }

        _proc.OutputDataReceived += (_, e) => Handle(e.Data);
        _proc.ErrorDataReceived += (_, e) => Handle(e.Data);
        _proc.Exited += (_, _) =>
        {
            Log($"dsh 进程退出，code={SafeExitCode()}");
            ready.TrySetException(new InvalidOperationException(
                $"dsh 进程提前退出（退出码 {SafeExitCode()}）。请查看日志：{_logPath}"));
        };

        if (!_proc.Start())
            throw new InvalidOperationException("无法启动 dsh 进程。");

        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        await using var reg = linked.Token.Register(() =>
            ready.TrySetException(new TimeoutException(
                $"等待 dsh 服务就绪超过 3 分钟。请查看日志：{_logPath}"))).ConfigureAwait(false);

        var url = await ready.Task.ConfigureAwait(false);
        Log($"dsh 已就绪：{url}");
        return url;
    }

    private int SafeExitCode()
    {
        try { return _proc?.ExitCode ?? -1; }
        catch { return -1; }
    }

    /// <summary>结束 dsh 进程树（含它拉起的 shell 子进程）。</summary>
    public void Stop()
    {
        var proc = _proc;
        _proc = null;
        if (proc is null) return;
        try
        {
            if (proc.HasExited) return;
            Log("正在结束 dsh 进程树…");
            using var killer = Process.Start(new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                Arguments = $"/PID {proc.Id} /T /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            killer?.WaitForExit(10_000);
        }
        catch (Exception ex)
        {
            Log("结束进程失败：" + ex.Message);
        }
    }
}
