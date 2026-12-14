# DSH Official Desktop Shell

> 给 DeepSeek Harness 一个「双击就能用」的 Windows 桌面外壳：自带内核更新检查，并在升级前先把所有插件的兼容性算清楚。

[![Windows](https://img.shields.io/badge/Windows-10%2F11-0078D4?logo=windows)](#)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)](#)
[![WebView2](https://img.shields.io/badge/WebView2-Evergreen-4B8BBE)](#)
[![License](https://img.shields.io/badge/License-MIT-green)](#)

---

## 为什么有这个壳

`@deepseek-ai/dsh` 官方只提供命令行与浏览器界面。日常使用要开终端、盯端口、记工作区，插件升级更像拆弹：内核一更新，`engines.dsh` 对不上的本地插件会被直接拒载，而且**没有任何地方提前告诉你哪几个插件会挂**。

这个桌面壳把三件事做进了一个 exe：

1. **一个原生窗口**承载 dsh web（WebView2），单实例、托盘常驻、关窗不退出。
2. **自动检查更新**：官方内核 + 桌面壳自身。
3. **升级前插件兼容审查**：扫出市场、本地、git 等所有来源的已装插件，逐一对目标内核版本判定能否加载；本地自制插件的声明会被**自动适配**，市场插件会告诉你升到哪个版本能活。

## 核心能力

### 1. 原生桌面体验

- WebView2 承载 dsh web，无浏览器地址栏，单窗口。
- 单实例互斥：重复启动不会起第二个 dsh 服务抢端口，而是唤醒已有窗口。
- 托盘常驻：关闭窗口只是隐藏，服务继续跑；托盘右键可真正退出。
- 状态栏实时显示 `dsh <版本> · 端口 <port>`，启动/更新进度直接打在窗口内。

### 2. 双层更新检查

- **内核**：查询 `registry.npmmirror.com` 与 `registry.npmjs.org` 的 `dist-tags.latest`，与本地 `dsh --version` 比较；只查不装，装不装由你点。
- **桌面壳自身**：扫描 `app\` 下所有版本目录，发现更高版本时询问是否切换。

### 3. 插件兼容矩阵（本壳的重点）

升级内核前，先回答三个问题：

- 已经装了哪些插件？市场 npm / 本地 `link:` `file:` / git·URL 其他来源，分别几个。
- 目标内核版本下，**能直接加载的有几个**、**升级到市场新版本后能加载的有几个**、**真会挂的有几个**。
- 会挂的本地插件，能不能自动修掉。

判定不靠猜：直接复用内核同款 `semver`（取 profile 内 `node_modules/semver`），用 `includePrerelease` 语义判定，与 dsh 启动时的引擎检查一致——`0.2.2-rc.5` 满足 `>=0.2.1-rc.2 <0.3.0-0`，`0.3.0-rc.1` 不满足，和真实加载结果完全对齐。

一次真实扫描的输出：

```text
目标内核 0.3.0-rc.1（当前 0.2.2-rc.5）
已装插件 20 个：市场 11 / 本地 5 / 其他 0 / 随内核 4
可直接兼容 1 · 升级后可兼容 2 · 不兼容 1 · 未声明限制 12 · 本地自动适配 1

升级后可兼容：
  ↑ @michengai/dsh-skills-manager 1.2.18 → 1.5.11
  ↑ dsh-cost-meter 1.9.39 → 1.9.113
不兼容：
  ✘ dsh-kicad@0.6.0（本地插件，自动适配为 >=0.2.1-rc.2 <1.0.0-0）
```

对应的三个处理动作：

| 结论 | 谁处理 | 动作 |
| --- | --- | --- |
| 直接兼容 | 无 | 直接升级 |
| 升级后可兼容 | 插件市场 | 自动查到支持新内核的市场版本，升级插件即可 |
| 不兼容且本地插件 | 本壳 | 自动改写 `engines.dsh`：保留原下界，上界抬到目标内核的下一大版本（`<1.0.0-0`），原件备份为 `*.compat-bak-<时间戳>` |
| 不兼容且市场插件 | 插件作者 | 明确告警，提示等待作者适配 |
| 未声明限制 | 内核放行 | 视为可加载 |

升级按钮按下去的顺序是固定的：**先适配本地插件 → 再 `npm install -g` 内核 → 重启服务**。所以本地插件不会在新内核上因为一行 `engines.dsh` 被拦下来。

## 快速开始

### 直接构建

需要：Windows 10/11、[.NET 10 SDK](https://dotnet.microsoft.com/)、[WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)（Win11 自带）、官方 dsh 内核。

```powershell
npm install -g @deepseek-ai/dsh
git clone <this-repo>
cd dsh-shell
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物在 `app\<version>\`，双击 `DSH-Shell.exe` 即用；`launch.cmd` 会自动选择 `app\` 下最高的版本目录。

### 目录约定

```text
DSH-Official\
├─ launch.cmd              # 按版本号选最新壳并启动
├─ launch-hidden.vbs       # 无窗口启动（自启/脚本用）
├─ app\
│  ├─ 0.1.2\DSH-Shell.exe
│  └─ 0.1.3\DSH-Shell.exe  # 新版本放新目录，旧目录保留即可回滚
└─ ...
```

升级桌面壳 = 往 `app\` 里放一个新版本目录；回滚 = 把新目录删掉。互不覆盖。

## 架构

```text
┌──────────────────────────── DSH-Shell.exe (WPF, .NET 10) ────────────────────────────┐
│  MainWindow            WebView2 承载 http://127.0.0.1:<port>                        │
│    ├─ 状态栏 / 启动遮罩 / 菜单 / 托盘                                                │
│    ├─ DshServer        spawn: dsh web --host 127.0.0.1 --port <port> --no-open         │
│    │                   读取 stdout 里的服务地址 → 交给 WebView2                       │
│    ├─ DshUpdate        内核 + 壳版本检查；npm install -g 执行更新                     │
│    └─ DshPlugins       调 plugin-compat.mjs → 兼容矩阵 / 本地插件适配                 │
│           └─ plugin-compat.mjs   createRequire(profile) → semver 判定               │
│                                  link:/file: 定位本地插件；npm 查市场最新 engines    │
└─────────────────────────────────────────────────────────────────────────────────────┘
```

- 插件扫描器以 `EmbeddedResource` 内嵌在 exe 里，启动时释放到 `%USERPROFILE%\.dsh\desktop-shell\plugin-compat.mjs`，内容变化才重写。
- 扫描结果与适配记录追加到 `%USERPROFILE%\.dsh\desktop-shell\plugin-compat.log`，出问题可以直接翻日志。

## 工作区与配置

壳本身不读任何配置文件，全部走官方约定：

| 路径 | 用途 |
| --- | --- |
| `%USERPROFILE%\.dsh\` | dsh home（配置、会话、插件 profile） |
| `%USERPROFILE%\.dsh\profiles\web\` | 默认 profile，插件兼容扫描的对象 |
| `%USERPROFILE%\.dsh\desktop-shell\` | 壳的运行数据：`shell.log`、`plugin-compat.mjs`、`plugin-compat.log` |
| `%LOCALAPPDATA%\Programs\nodejs\` | 用户级 Node 与 `dsh.cmd` 的默认位置 |

## 边界

- 只支持 Windows（WPF + WebView2），Linux/macOS 请直接用 `dsh web`。
- 兼容审查是**声明层**的：它保证插件不会被 `engines.dsh` 拦下，不等于插件内部 API 与新内核 100% 兼容。真有 API 破坏时，仍需插件作者或你自己改代码。
- 更新只查、只在你确认后执行；不会偷偷替换你的内核。
- 端口、工作区、profile 都跟随官方默认，不额外造配置。

## License

MIT。见 [LICENSE](LICENSE)。

---

交流 / 定制：诛冬 API 交流群 <https://qm.qq.com/q/Aw4CQJ8GiI>（入群暗号：诛冬）
