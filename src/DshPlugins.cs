using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DshShell;

/// <summary>单个插件在目标内核版本下的兼容结论。</summary>
public sealed record PluginCompatItem(
    string Name,
    string? Version,
    string? Source,
    string? Range,
    string Status,
    string? Note,
    string? Latest,
    string? FixTo);

/// <summary>兼容矩阵统计。</summary>
public sealed record PluginCompatSummary(
    int Total,
    int Builtin,
    int Compatible,
    int Upgradable,
    int Incompatible,
    int Unknown,
    int Missing,
    int LocalFixable,
    int MarketInstalled,
    int LocalInstalled,
    int OtherInstalled);

/// <summary>一次插件兼容性扫描的完整结果。</summary>
public sealed record PluginCompatReport(
    bool Ok,
    string Target,
    string? Installed,
    IReadOnlyList<PluginCompatItem> Items,
    PluginCompatSummary? Summary,
    IReadOnlyList<string> Applied,
    string? Error)
{
    public static PluginCompatReport Fail(string target, string error) =>
        new(false, target, null, Array.Empty<PluginCompatItem>(), null, Array.Empty<string>(), error);

    /// <summary>不兼容 + 市场可升级 + 本地可适配 的条目（需要用户知道的部分）。</summary>
    public IEnumerable<PluginCompatItem> Attention =>
        Items.Where(i => i.Status is "incompatible" or "upgradable");
}

/// <summary>
/// 插件兼容性：内核升级前检查已装插件（市场 npm / 本地 link·file / git·url 其他来源）
/// 在目标内核版本下能否加载，并把本地自制插件的 engines.dsh 自动适配到新内核。
/// 判定交给 <c>plugin-compat.mjs</c>（用内核同款 semver），本类只负责释放脚本、执行、解析。
/// </summary>
public static class DshPlugins
{
    public const string ScriptName = "plugin-compat.mjs";

    /// <summary>node 可执行文件（官方内核装在用户级 npm 全局目录，node.exe 与 dsh.cmd 相邻）。</summary>
    public static string NodeExe => Path.Combine(DshServer.NodeDir, "node.exe");

    public static string ScriptPath => Path.Combine(DshServer.ShellDataDir, ScriptName);

    public static string ProfileDir { get; } = FindProfileDir();

    private static string FindProfileDir()
    {
        var baseDir = Path.Combine(DshServer.DshHome, "profiles");
        var web = Path.Combine(baseDir, "web");
        if (File.Exists(Path.Combine(web, "package.json"))) return web;
        try
        {
            foreach (var dir in Directory.GetDirectories(baseDir))
            {
                if (File.Exists(Path.Combine(dir, "package.json"))) return dir;
            }
        }
        catch
        {
            // 保留 web 兜底
        }
        return web;
    }

    /// <summary>把内嵌的扫描脚本释放到 ~/.dsh/desktop-shell（内容变化才写）。</summary>
    public static void EnsureScript()
    {
        try
        {
            Directory.CreateDirectory(DshServer.ShellDataDir);
            using var stream = typeof(DshPlugins).Assembly
                .GetManifestResourceStream("DshShell.plugin-compat.mjs");
            if (stream is null) return;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            if (File.Exists(ScriptPath) &&
                File.ReadAllText(ScriptPath, Encoding.UTF8) == text)
                return;
            File.WriteAllText(ScriptPath, text, new UTF8Encoding(false));
        }
        catch
        {
            // 释放失败时 ScanAsync 会给出明确错误
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = NodeExe,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 node 进程。");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    /// <summary>扫描目标内核版本下的插件兼容性；adapt=true 时顺带改写本地插件的 engines.dsh。</summary>
    public static async Task<PluginCompatReport> ScanAsync(
        string target, bool adapt = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target))
            return PluginCompatReport.Fail("?", "未知目标内核版本。");
        EnsureScript();
        if (!File.Exists(ScriptPath))
            return PluginCompatReport.Fail(target, "扫描脚本缺失：" + ScriptPath);
        if (!File.Exists(NodeExe))
            return PluginCompatReport.Fail(target, "找不到 node：" + NodeExe);
        if (!File.Exists(Path.Combine(ProfileDir, "package.json")))
            return PluginCompatReport.Fail(target, "找不到 profile：" + ProfileDir);

        var verb = adapt ? "adapt" : "scan";
        // 市场最新版本查询要联网，单个包最慢 9s × 多个源，留足窗口
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(150));
        try
        {
            var (code, stdout, stderr) = await RunAsync(
                $"\"{ScriptPath}\" {verb} --profile \"{ProfileDir}\" --target {target} --json",
                timeout.Token).ConfigureAwait(false);
            var report = Parse(target, stdout, stderr, code);
            WriteLog(report, adapt);
            return report;
        }
        catch (OperationCanceledException)
        {
            return PluginCompatReport.Fail(target, "插件兼容性扫描超时（150 秒）。");
        }
        catch (Exception ex)
        {
            return PluginCompatReport.Fail(target, "插件兼容性扫描失败：" + ex.Message);
        }
    }

    private static PluginCompatReport Parse(string target, string stdout, string stderr, int exitCode)
    {
        var json = ExtractJson(stdout);
        if (json is null)
            return PluginCompatReport.Fail(
                target, $"扫描器无有效输出（退出码 {exitCode}）。{(string.IsNullOrWhiteSpace(stderr) ? "" : " " + stderr.Trim())}");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                var err = root.TryGetProperty("error", out var e) ? e.GetString() : "未知错误";
                return PluginCompatReport.Fail(target, err ?? "未知错误");
            }

            var installed = root.TryGetProperty("installed", out var iv) && iv.ValueKind == JsonValueKind.String
                ? iv.GetString()
                : null;
            var items = new List<PluginCompatItem>();
            if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    var fix = it.TryGetProperty("fix", out var f) && f.ValueKind == JsonValueKind.Object &&
                              f.TryGetProperty("to", out var to) && to.ValueKind == JsonValueKind.String
                        ? to.GetString()
                        : null;
                    items.Add(new PluginCompatItem(
                        Str(it, "name") ?? "?",
                        Str(it, "version"),
                        Str(it, "source"),
                        Str(it, "range"),
                        Str(it, "status") ?? "unknown",
                        Str(it, "note"),
                        Str(it, "latest"),
                        fix));
                }
            }

            PluginCompatSummary? summary = null;
            if (root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                summary = new PluginCompatSummary(
                    Num(s, "total"), Num(s, "builtin"), Num(s, "compatible"), Num(s, "upgradable"),
                    Num(s, "incompatible"), Num(s, "unknown"), Num(s, "missing"), Num(s, "localFixable"),
                    Num(s, "marketInstalled"), Num(s, "localInstalled"), Num(s, "otherInstalled"));
            }

            var applied = new List<string>();
            if (root.TryGetProperty("applied", out var ap) && ap.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in ap.EnumerateArray())
                {
                    var name = Str(a, "name") ?? "?";
                    var from = Str(a, "from") ?? "无声明";
                    var to = Str(a, "to") ?? "?";
                    applied.Add($"{name}：{from} → {to}");
                }
            }

            return new PluginCompatReport(true, Str(root, "target") ?? target, installed,
                items, summary, applied, null);
        }
        catch (JsonException ex)
        {
            return PluginCompatReport.Fail(target, "扫描器输出无法解析：" + ex.Message);
        }
    }

    private static string? ExtractJson(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var start = stdout.IndexOf('{');
        if (start < 0) return null;
        var text = stdout[start..];
        try
        {
            using var _ = JsonDocument.Parse(text);
            return text;
        }
        catch
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static void WriteLog(PluginCompatReport report, bool adapt)
    {
        try
        {
            Directory.CreateDirectory(DshServer.ShellDataDir);
            var path = Path.Combine(DshServer.ShellDataDir, "plugin-compat.log");
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {(adapt ? "adapt" : "scan")} target={report.Target} installed={report.Installed ?? "?"} ok={report.Ok}");
            if (report.Error is not null) sb.AppendLine("  错误：" + report.Error);
            if (report.Summary is { } s)
                sb.AppendLine($"  汇总：兼容 {s.Compatible} · 升级后可兼容 {s.Upgradable} · 不兼容 {s.Incompatible} · 未声明 {s.Unknown} · 本地可适配 {s.LocalFixable}（市场 {s.MarketInstalled} / 本地 {s.LocalInstalled} / 其他 {s.OtherInstalled} / 内置 {s.Builtin}）");
            foreach (var it in report.Items.Where(i => i.Status is not ("compatible" or "builtin" or "unknown")))
                sb.AppendLine($"  [{it.Status}] {it.Name}@{it.Version ?? "?"} {it.Range ?? ""} {it.Note ?? ""}");
            foreach (var a in report.Applied) sb.AppendLine("  已适配：" + a);
            File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
            // 日志失败不影响检查
        }
    }

    public static string StatusLabel(string status) => status switch
    {
        "compatible" => "直接兼容",
        "upgradable" => "升级后可兼容",
        "incompatible" => "不兼容",
        "unknown" => "未声明限制",
        "builtin" => "随内核",
        "missing" => "安装缺失",
        _ => status,
    };

    /// <summary>给用户看的兼容矩阵（不超过 maxLines 行）。</summary>
    public static string FormatMatrix(PluginCompatReport report, int maxLines = 18)
    {
        if (!report.Ok)
            return "插件兼容性检查失败：" + report.Error;
        var s = report.Summary;
        var sb = new StringBuilder();
        sb.AppendLine($"目标内核 {report.Target}（当前 {report.Installed ?? "未知"}）");
        if (s is not null)
        {
            sb.AppendLine($"已装插件 {s.Total} 个：市场 {s.MarketInstalled} / 本地 {s.LocalInstalled} / 其他 {s.OtherInstalled} / 随内核 {s.Builtin}");
            sb.AppendLine($"可直接兼容 {s.Compatible} · 升级后可兼容 {s.Upgradable} · 不兼容 {s.Incompatible} · 未声明限制 {s.Unknown} · 本地自动适配 {s.LocalFixable}");
        }

        var lines = 0;
        void Add(string text)
        {
            if (lines >= maxLines) return;
            sb.AppendLine(text);
            lines++;
        }

        var upgradable = report.Items.Where(i => i.Status == "upgradable").ToList();
        if (upgradable.Count > 0)
        {
            Add("");
            Add("升级后可兼容：");
            foreach (var it in upgradable) Add($"  ↑ {it.Name} {it.Version} → {it.Latest}");
        }

        var bad = report.Items.Where(i => i.Status == "incompatible").ToList();
        if (bad.Count > 0)
        {
            Add("");
            Add("不兼容：");
            foreach (var it in bad)
                Add($"  ✘ {it.Name}@{it.Version}{(it.FixTo is { Length: > 0 } ? "（本地插件，自动适配为 " + it.FixTo + "）" : "")}");
        }

        var missing = report.Items.Where(i => i.Status == "missing").ToList();
        if (missing.Count > 0)
        {
            Add("");
            Add("安装缺失：" + string.Join("、", missing.Take(6).Select(i => i.Name)));
        }

        if (report.Applied.Count > 0)
        {
            Add("");
            Add("已自动适配本地插件：");
            foreach (var a in report.Applied.Take(6)) Add("  ✓ " + a);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>一行摘要，用于状态栏。</summary>
    public static string OneLine(PluginCompatReport report)
    {
        if (!report.Ok) return "插件兼容性未知";
        var s = report.Summary;
        if (s is null) return "插件兼容性未知";
        return $"插件兼容 {s.Compatible}·可升级 {s.Upgradable}·不兼容 {s.Incompatible}·本地适配 {s.LocalFixable}";
    }
}
