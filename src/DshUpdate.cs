using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DshShell;

/// <summary>一次版本检查的结果（含已装插件对目标内核版本的兼容矩阵）。</summary>
public sealed record UpdateCheck(
    string? Latest,
    string Current,
    IReadOnlyList<string> Notes,
    PluginCompatReport? Plugins = null);

/// <summary>
/// 更新检测：只查、不装。是否更新完全由用户决定。
/// 检测对象 = 官方 dsh 内核（npm 上 @deepseek-ai/dsh）+ 本桌面壳自身。
/// </summary>
public static class DshUpdate
{
    public const string PackageName = "@deepseek-ai/dsh";

    /// <summary>桌面壳自身版本。</summary>
    public const string ShellVersion = "0.1.3";

    public static readonly string[] Registries =
    {
        "https://registry.npmmirror.com",
        "https://registry.npmjs.org",
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static readonly Regex VersionRegex =
        new(@"(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z.\-]+))?", RegexOptions.Compiled);

    /// <summary>桌面壳各版本目录的父目录。</summary>
    public static string AppRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "DSH-Official", "app");

    /// <summary>桌面壳运行日志目录（放在用户目录，避免受系统目录写保护影响）。</summary>
    public static string LogDir => DshServer.ShellDataDir;

    /// <summary>读取当前已安装的 dsh 版本（直接问官方 CLI，最可信）。</summary>
    public static async Task<string?> GetInstalledVersionAsync(CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /s /c \"\"{DshServer.DshCmdPath}\" --version\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            psi.Environment["PATH"] = DshServer.NodeDir + ";" + psi.Environment["PATH"];
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            var m = VersionRegex.Match(stdout);
            return m.Success ? m.Value : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>查询 registry 上的最新版本。</summary>
    public static async Task<(string? Version, string? Registry)> GetLatestVersionAsync(
        CancellationToken ct = default)
    {
        foreach (var registry in Registries)
        {
            try
            {
                var url = $"{registry}/{PackageName.Replace("/", "%2F")}";
                using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct)
                    .ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("dist-tags", out var tags) &&
                    tags.TryGetProperty("latest", out var latest) &&
                    latest.GetString() is { Length: > 0 } value)
                {
                    return (value, registry);
                }
            }
            catch
            {
                // 试下一个源
            }
        }
        return (null, null);
    }

    /// <summary>本机 app 目录里是否存在比当前更新的桌面壳版本。</summary>
    public static (string Version, string ExePath)? FindNewerShell()
    {
        if (!Directory.Exists(AppRoot)) return null;
        (string Version, string ExePath)? best = null;
        foreach (var dir in Directory.GetDirectories(AppRoot))
        {
            var name = Path.GetFileName(dir);
            if (!VersionRegex.IsMatch(name)) continue;
            if (Compare(name, ShellVersion) <= 0) continue;
            var exe = Path.Combine(dir, "DSH-Shell.exe");
            if (!File.Exists(exe)) continue;
            if (best is null || Compare(name, best.Value.Version) > 0)
                best = (name, exe);
        }
        return best;
    }

    /// <summary>检查内核更新 + 桌面壳更新，返回需要告知用户的内容。</summary>
    public static async Task<UpdateCheck> CheckAsync(CancellationToken ct = default)
    {
        var notes = new List<string>();
        var installed = await GetInstalledVersionAsync(ct).ConfigureAwait(false) ?? "未知";
        var (latest, registry) = await GetLatestVersionAsync(ct).ConfigureAwait(false);

        if (latest is null)
            notes.Add("无法连接 npm 源（已尝试 npmmirror 与 npmjs），本次未能检查 dsh 内核更新。");
        else if (Compare(latest, installed) > 0)
            notes.Add($"官方 dsh 内核有新版本：已安装 {installed} → 最新 {latest}（源：{registry}）");
        else
            notes.Add($"官方 dsh 内核已是最新：{installed}");

        // 有新内核版本时，同时给出「已装插件在新内核下能加载多少」的兼容矩阵：
        // 这是升级前最关键的决策信息（本地插件会在升级时自动适配声明）。
        PluginCompatReport? plugins = null;
        if (latest is not null && Compare(latest, installed) > 0)
        {
            plugins = await DshPlugins.ScanAsync(latest, adapt: false, ct).ConfigureAwait(false);
            if (plugins.Ok && plugins.Summary is { } ps)
            {
                notes.Add(
                    $"插件兼容性（目标 {latest}）：可直接兼容 {ps.Compatible}，升级后可兼容 {ps.Upgradable}，" +
                    $"不兼容 {ps.Incompatible}，未声明限制 {ps.Unknown}" +
                    (ps.LocalFixable > 0 ? $"，本地可自动适配 {ps.LocalFixable}" : ""));
                foreach (var item in plugins.Attention.Take(6))
                {
                    var tail = item.Status == "upgradable" && item.Latest is { Length: > 0 }
                        ? $" → 市场 {item.Latest}"
                        : item.FixTo is { Length: > 0 } ? $"（自动适配为 {item.FixTo}）" : "";
                    notes.Add($"  · {item.Name}@{item.Version ?? "?"}：{DshPlugins.StatusLabel(item.Status)}{tail}");
                }
            }
            else
            {
                notes.Add("插件兼容性检查未完成：" + (plugins.Error ?? "未知原因"));
            }
        }
        else if (latest is not null)
        {
            // 无内核更新时，也检查当前内核下插件是否完好（本地插件被改坏时能及早发现）
            plugins = await DshPlugins.ScanAsync(latest, adapt: false, ct).ConfigureAwait(false);
        }

        var shell = FindNewerShell();
        if (shell is not null)
            notes.Add($"桌面壳有新版本：当前 {ShellVersion} → 可用 {shell.Value.Version}");

        return new UpdateCheck(latest, installed, notes, plugins);
    }

    /// <summary>要求更新 dsh 内核时执行：npm 全局安装最新版。只在用户点击后调用。</summary>
    public static async Task<(bool Ok, string Message)> UpdateDshAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var (latest, registry) = await GetLatestVersionAsync(ct).ConfigureAwait(false);
        if (latest is null)
            return (false, "无法连接 npm 源，更新未执行。");
        var source = registry ?? Registries[0];

        // 升级前先把本地自制插件的 engines.dsh 适配到新内核：
        // 否则内核一升级，本地插件就会因引擎检查而被拒载（今天 dsh-kicad 就是这样挂的）。
        progress?.Report("正在扫描插件兼容性并适配本地插件…");
        var compat = await DshPlugins.ScanAsync(latest, adapt: true, ct).ConfigureAwait(false);
        var adapted = compat.Applied.Count > 0
            ? "已自动适配本地插件：" + string.Join("；", compat.Applied)
            : compat.Ok ? "本地插件无需适配。" : "插件兼容性检查未完成：" + (compat.Error ?? "未知原因");

        progress?.Report($"正在安装 @deepseek-ai/dsh@{latest} …");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments =
                    $"/d /s /c \"\"{Path.Combine(DshServer.NodeDir, "npm.cmd")}\" install -g " +
                    $"{PackageName}@{latest} --registry={source} --no-fund --no-audit\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.Environment["PATH"] = DshServer.NodeDir + ";" + psi.Environment["PATH"];

            using var p = Process.Start(psi);
            if (p is null) return (false, "无法启动 npm。");

            var tail = new Queue<string>();
            async Task Pump(StreamReader reader)
            {
                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
                {
                    lock (tail)
                    {
                        tail.Enqueue(line);
                        while (tail.Count > 12) tail.Dequeue();
                    }
                }
            }

            await Task.WhenAll(Pump(p.StandardOutput), Pump(p.StandardError)).ConfigureAwait(false);
            await p.WaitForExitAsync(ct).ConfigureAwait(false);

            if (p.ExitCode != 0)
            {
                string detail;
                lock (tail) detail = string.Join(Environment.NewLine, tail);
                return (false, $"npm 退出码 {p.ExitCode}，更新可能失败：{Environment.NewLine}{detail}");
            }

            var now = await GetInstalledVersionAsync(ct).ConfigureAwait(false);
            return (true, $"更新完成，当前 dsh 版本：{now ?? latest}\n\n{adapted}");
        }
        catch (Exception ex)
        {
            return (false, "更新过程出错：" + ex.Message);
        }
    }

    /// <summary>语义化版本比较（忽略构建元数据）。</summary>
    public static int Compare(string a, string b)
    {
        var (ma, preA) = Parse(a);
        var (mb, preB) = Parse(b);
        for (var i = 0; i < 3; i++)
        {
            var c = ma[i].CompareTo(mb[i]);
            if (c != 0) return c;
        }
        if (preA is null && preB is null) return 0;
        if (preA is null) return 1;   // 正式版 > 预发布版
        if (preB is null) return -1;
        return string.CompareOrdinal(preA, preB);
    }

    private static (int[] Numbers, string? Pre) Parse(string version)
    {
        var m = VersionRegex.Match(version ?? string.Empty);
        if (!m.Success) return (new[] { 0, 0, 0 }, null);
        return (new[]
        {
            int.Parse(m.Groups[1].Value),
            int.Parse(m.Groups[2].Value),
            int.Parse(m.Groups[3].Value),
        }, m.Groups[4].Success ? m.Groups[4].Value : null);
    }
}
