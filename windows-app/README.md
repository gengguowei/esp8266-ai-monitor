# AIClockBridge for Windows

`mac-app/` 菜单栏桥接的 Windows 移植版：同一套功能、同一套设备协议（固件感知不到
桥接跑在哪个系统上），以系统托盘图标形式常驻。

基础功能与 Mac 版一致，Windows 版另有 UP主页面：

- **左键托盘图标** → ESP8266 屏幕实时镜像（额度环 + 桌宠动画 + 股票页 + UP主页，
  与设备渲染同一份数据），底部附 自动/Grok/Codex/Gemini/股票/UP主 快速切换
- **右键托盘图标** → 控制菜单：Grok/Codex/Gemini 完整额度（5h/周或月 + 重置倒计时）、
  自动查找并配对设备、设置设备地址、屏幕显示模式、启用审批/提问强提示同步、petdex 桌宠画廊、
  恢复默认动画、把本机设为设备桥接、桥接服务地址
- **跟随 Windows 锁屏** → 锁定/睡眠时临时关闭设备背光，解锁/恢复时自动点亮；
  不改变用户亮度，掉线重连或设备重启后会从 `/status` 自动校正
- **USB 优先、WiFi 回退**：自动识别 CH340/CP210x 串口，通过 USB 推送状态、
  股票数据、中文名称和 UP主页面；USB 拔出或链路超时后，固件自动恢复局域网 HTTP 轮询
- 本地 HTTP 服务 `0.0.0.0:8765`：`/status`、`/stock`、`/up`、
  `/stock/names.raw`、`/up/screen.raw`、以及仅限本机回环调用的 `POST /event`、
  `POST /hook/{codex|grok|gemini}`（Hooks 秒级状态与审批/提问推送）
- 数据来源：`%USERPROFILE%\.grok\sessions`、`%USERPROFILE%\.codex\sessions`、
  `%USERPROFILE%\.gemini\antigravity\brain\**\transcript.jsonl` 的会话日志与 Hook 事件 +
  各自官方用量接口（凭据读 `%USERPROFILE%\.grok\auth.json`、`%USERPROFILE%\.codex\auth.json`
  和 Windows 凭据管理器 `gemini:antigravity`，token 只发给各自官方 API）
- 凭据续票：Grok（OIDC refresh_token 提前 90 秒主动续票）、Codex（401/403 被动 refresh_token
  原子写回与并发轮换防护）、Gemini（Credential Manager + OAuth 续票，需配置客户端参数）均支持自动刷新；
  失败后在托盘气球提醒用户重新登录

0.5.9 起移除网速功能及网卡、CPU/内存后台采样；配套固件 0.4.18 同步删除该页面。

## Bilibili UP主页面

左键托盘选择「UP主」；右键「设置 UP主 UID…」可输入数字 UID 或空间网址，默认
`39627524`（食贫道）。页面按清晰分区展示头像、名称、粉丝数量、最新视频标题及
北京时间的发布日期/时分。长标题按四行分页，每页停留一分钟，保持 20px 字号。
页面使用与其他屏幕页一致的纯黑底。UP主标签下的「立即获取」按钮以及右键菜单中的
「立即获取 UP主数据」可提前取数，包含粉丝数和资料；获取中会禁用按钮，结果与冷却
时间显示在状态提示中。手动获取不等待日常计划、自动取数的 5 分钟间隔或普通失败退避；
仅风控、验证页和服务端 Retry-After 会阻止手动重试，同一时间只运行一批取数。

设备端需要固件 **0.4.17 或更新版本**。中文在电脑上绘制，镜像和设备消费同一份
240×240 RGB565 像素。USB 使用 RLE 压缩行和完整页面回执；WiFi 使用 `/up` 元数据和
`/up/screen.raw`（4 字节大端修订号 + 115200 字节 RGB565）。设备只缓存两页，避免
长标题占满闪存。设备每 5 秒读取本地桥接缓存，不代表每 5 秒访问 B 站。

自动取数仅首次打开或到期时访问 B 站：视频每 **60–70 分钟**，粉丝每 **6 小时**；同一批请求
之间至少 **6 秒**。头像复用本地缓存，资料仅在新 BV 时读取。不获取播放内容。
未登录时沿用匿名 WBI 请求；匿名视频取数遇风控时，可右键「B站登录 / 更新会话…」，
在内置官方页面手动登录，再点击「保存登录并获取」。登录模式从同一浏览器正常投稿页的
响应读取视频，后台刷新也使用该浏览器；名称、头像和粉丝从登录用户名片读取。
网络路径固定，不在失败后轮换代理重试。

登录窗口使用 Microsoft Edge WebView2 Runtime。会话保存在
`%LOCALAPPDATA%\AIClockBridge\bilibili-session\session.bin`，由 Windows 当前用户 DPAPI
加密；仅向 HTTPS Bilibili 域名发送 Cookie，头像 CDN 不发送。网页资料在
`%LOCALAPPDATA%\AIClockBridge\bilibili-browser`。密码、Cookie 和完整响应不会写入日志。
登录过期或页面要求验证时，重新打开登录窗口由用户操作。首次验证的新登录会话允许重新
检查旧匿名上下文的本地退避；同一登录反复保存不会绕过风控，服务端 Retry-After 始终保留。

普通故障时每组尝试一次备用：登录时视频用 Web 动态，匿名时用 desktop 动态，
名称/头像和粉丝数用用户名片。
名片如已读取则复用，所有字段独立保存；头像下载失败继续使用本地头像。右键菜单可看
当前各字段来源。动态可能漏充电专属或未同步发动态的视频，备用日期取投稿动态时间；
较旧结果不覆盖缓存中的新视频。名片的匿名访问在 2026-10-08 对当前 UID 已实测成功，
但不保证所有环境均可匿名访问。RSSHub 公共实例此前连接失败，未作为默认备用。

HTTP 412/429/403、风控业务码或验证 HTML 页面出现后立即停止，当次也不尝试备用，按 **6/12/24/48 小时**
退避；服务端更长的 Retry-After 也会遵守。一般故障自动获取按 2/4/8/…/24 小时退避，
但允许点击立即获取重试。旧版未区分原因的冷却只限制自动获取；0.5.12 自动解除 0.5.11
误迁移的「旧版保存的接口冷却」对手动按钮的限制，保留资料缓存及明确的风控记录，无需删缓存。
失败保留上次成功数据，菜单会报告错误和下一次检查时间。数据、每个 UID 的到期时间及
全局冷却保存在 `%APPDATA%\AIClockBridge\bilibili\cache.json`；重启、反复点标签和换 UID
都不能绕过风控冷却。不同 UID 的自动首次取数有全局 5 分钟间隔，手动获取不受此限制。

这是保守的客户端策略，B 站未提供可保证不风控的公开频率。2026-09-30 的探测中直连
签名视频接口成功，后续通过系统代理的集成试请求返回 412；测试按规定停止，没有换路径
立即重试。当前实现固定直连，但该路径仍可能受服务器风控，不能保证长期可用。

2026-10-08 对当前 UID `3546619609876957` 的同环境诊断：用户名片与粉丝统计成功，
desktop 动态为 code=0 的空列表，签名视频列表 HTTP 412。签名摘要独立复算一致；
不能因此认定接口已废弃，也不能保证匿名请求只补某个参数就能恢复。当前流程先获取视频，
该步骤风控会终止整批取数，因此资料接口可用也不代表现有页面已能显示资料。
0.5.13 增加实际失败接口提示与 code=0 风控凭据识别，仅改善诊断，未恢复匿名视频取数。
随后 0.5.14 的正常登录复验成功：官方投稿页返回 BV1VGHD6XERR，用户名片返回名称、
头像和粉丝 460,958；Web 动态返回 12 条。独立进程的隐藏浏览器也读取成功，支持跨重启
使用。这里只证明本次登录环境可用，不保证后续不会要求重新登录或验证。

回归测试默认全离线：`dotnet run --project windows-app/AIClockBridge.Tests`。
加 `-- --up-preview` 可生成实际 240×240 排版图；显式加 `-- --up-live` 才执行一次真实
低频取数，使用 `dist/research/bilibili-39627524/live-monitor` 中的独立持久化闸门，不动
用户 UID 设置。该集成目录处于冷却时不会新增请求。

与 Mac 版的差异：

- 无固件刷写入口（刷写请用网页版刷写工具）
- [ImageSharp](https://github.com/SixLabors/ImageSharp) 负责 petdex 的 WebP 精灵图及多帧 GIF；
  [Microsoft WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) 负责 B 站官方登录和投稿页。

## 构建 / 运行

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows 10
19041+ / Windows 11）。**注意只装运行时是不够的**——共享 host `dotnet.exe` 照样存在，
但 `dotnet build` 会报 "No .NET SDKs were found"。

### 首次准备环境（只需一次）

```powershell
powershell -ExecutionPolicy Bypass -File .\windows-app\setup-dev-env.ps1
```

走微软官方 `dotnet-install.ps1` 把 SDK 装到 `%LOCALAPPDATA%\Microsoft\dotnet`：
**用户级安装，不需要管理员权限、不弹 UAC、不写你 profile 以外的任何地方**，也不会干扰
系统级 .NET 或 Visual Studio。装完把该目录追加进用户 PATH、设好 `DOTNET_ROOT`，再
restore 一遍依赖确认 nuget.org 通。可重复执行：已有 8.x SDK 会直接跳过，PATH 也只追加一次。

| 开关 | 作用 |
|---|---|
| `-SkipPath` | 不动 PATH / `DOTNET_ROOT`（`build-release.ps1` 会自己探 `%LOCALAPPDATA%`，构建照样能跑，只是终端里敲 `dotnet` 找不到） |
| `-SkipRestore` | 跳过 restore 验证 |
| `-Force` | 已有 8.x SDK 也强制重装 |
| `-Channel` | 换版本线，默认 `8.0` |

卸载：删掉 `%LOCALAPPDATA%\Microsoft\dotnet`，再从用户 PATH 里移除该项并删掉
`DOTNET_ROOT`（脚本结束时会把具体值打印出来）。

### 日常运行

```powershell
cd windows-app\AIClockBridge
dotnet run                # 前台运行（托盘出现小电脑图标）
```

### 出 Release 包

```powershell
powershell -ExecutionPolicy Bypass -File .\windows-app\build-release.ps1
```

脚本先跑一遍回归测试，再发布**框架依赖的单文件** exe，产物固定落在
`dist\AIClockBridge-<版本>-Windows-x64\AIClockBridge.exe`（约 27MB），最后打印大小和
SHA256。版本号取自 `AIClockBridge.csproj` 的 `<Version>`，那是发布目录命名的唯一来源。

**版本线独立于固件**：桥接和固件（`firmware/include/config.h` 的 `FW_VERSION`）曾经同步升，
从 **0.5.0** 起分开走——自启动、单实例、额度缓存修正这类改动完全不碰设备，设备协议也没变，
没理由拖着固件一起升版。发版流程：改 `<Version>` → 在 [`CHANGELOG.md`](CHANGELOG.md) 记一笔
→ 跑 `build-release.ps1`，产物目录名自动跟上。

常用开关：

| 开关 | 作用 |
|---|---|
| `-SelfContained` | 改出自包含单文件（约 150MB），目标机器不需要装任何运行时 |
| `-SkipTests` | 跳过回归测试 |
| `-KeepStale` | 保留 `dist\` 下的旧 Windows 产物目录（默认会清掉，固件 bin 和刷机备份不动） |
| `-StopRunning` | 构建前自动结束正在运行的 AIClockBridge。**不加的话，托盘里开着旧版就会构建失败**——运行中的 exe 锁着自己，删不掉；脚本会提前拦下来并提示你从托盘退出 |

默认产物是**框架依赖**的，用户机器需要 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)；
不想让用户装运行时就用 `-SelfContained`。

首次启动 Windows 会弹防火墙授权（HTTP 服务监听 0.0.0.0:8765，设备要从局域网访问，
选"允许"）。

**开机自启**：右键托盘图标 → 勾选「开机自动启动」。写的是
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`，用户级、不需要管理员权限。几点说明：

- 注册表是唯一状态来源，不在 `settings.json` 里存副本——你也可以在任务管理器「启动应用」
  里禁用它，勾选框每次打开菜单都重新读注册表，不会跟系统显示打架
- 任务管理器的「禁用」不删 Run 值，而是写 `StartupApproved\Run` 的标志位；判断时两处都读，
  重新勾选会清掉那个标志
- 升级换了版本目录后路径会失效，所以每次启动会自愈：发现已启用但注册的路径不是当前 exe，
  就自动改指过来
- 如果你以前按旧文档往启动文件夹里放过快捷方式，勾选时会提示你删掉，否则会启动两次
- **首次开机自启时 Windows 防火墙会弹授权框**（HTTP 服务要监听 0.0.0.0:8765）。想避开，
  就先手动运行一次点掉「允许」，再打开这个开关

程序现在是**单实例**的：重复启动会提示「已经在运行了」并退出，不会出现两个托盘图标抢
8765 端口和 CH340 串口。开机自启那份带 `--autostart` 参数，重复启动时静默退出、不弹框。

**Hooks 实时状态**（可选，同主 README §7）：Claude Code / Codex 的 hooks 往
`http://127.0.0.1:8765/event` POST 事件即可，Windows 下 curl 自带。

## 验证

```powershell
curl.exe -s http://localhost:8765/status | python -m json.tool
```

配置持久化在 `%APPDATA%\AIClockBridge\settings.json`（设备地址等）。

## 排查问题

**日志**：`%APPDATA%\AIClockBridge\logs\bridge.log`，超过 1MB 滚动一代
（托盘菜单 →「打开日志文件夹」）。记录串口连接/断开、HTTP 端口绑定、额度和行情的
请求错误、HttpClient 重建及当时的系统代理、未捕获异常。程序是 `WinExe` 没有控制台，
所以**这个文件是唯一的诊断来源**。

**「额度/行情卡住不动」**：先看托盘。Codex 那行若带 `（缓存：…）`、股票那行若显示
「股票：行情请求失败：…」，说明是**上游取数失败**，跟设备通讯无关。Codex、股票与
UP主取数都访问公网，而 Claude 桌面额度可以读取本地缓存。常见原因是代理客户端在桥接运行期间改了
系统代理；0.5.1 起 HttpClient 会在连续 3 次传输层失败后重建并重读代理设置，不必再
重启程序。日志里搜 `[http:` 能看到重建记录和当时的代理配置。

## 三家额度与审批/提问强提示同步

在托盘菜单点击 **启用审批/提问强提示同步（Codex / Grok / Antigravity）**，`AgentHooks` 会将轻量转发脚本写入 `%APPDATA%\AIClockBridge\aiclock-hook.cmd`，并幂等合并以下三处配置（修改前自动生成 `.aiclock-*.bak` 备份）：

- **Codex CLI**：写入 `%USERPROFILE%\.codex\hooks.json`（含 `PermissionRequest`、`PreToolUse`、`PostToolUse`、`Stop` 等），并在 `%USERPROFILE%\.codex\config.toml` 中开启 `[features] hooks = true`。首次配置后需在 Codex 终端运行一次 `/hooks` 信任新命令。
- **Grok Build**：写入 `%USERPROFILE%\.grok\hooks\aiclock.json`（含 `PermissionRequest`、`Notification`、`Elicitation`、`PreToolUse`、`PostToolUse` 等）。
- **Antigravity**：写入 `%USERPROFILE%\.gemini\config\hooks.json` 下的 `aiclock-bridge` 节点（保留其他已有插件/Hook）。`PreToolUse` 固定返回 `{"decision":"allow"}`、`Stop` 返回 `{"decision":"stop"}`，只做被动状态观测，不拦截任何工具调用。

触发强提示后：
- **审批（`approval`）**：14px 红黄双色快闪 + 底部 `ACT NOW / APPROVE!`；
- **提问（`question`）**：14px 青蓝双色快闪 + 底部 `ASKING YOU / QUESTION?`；
- 强提示期间临时拉满 100% 背光并强制抢占股票/UP主/固定页面（审批优先级高于提问），处理完后立即恢复原亮度、原页面或继续播放干活动画。
- 即使尚未重载 Hook，桥接也会通过三家 `.jsonl` 会话日志与 `FileSystemWatcher` 进行兜底识别（Antigravity 对 `BypassSandbox` / 越权访问采用 `1.2s` 延迟判定，快速自动放行不误报）。

回归验证（不请求额度 API、不修改用户配置）：

```powershell
dotnet run --project windows-app/AIClockBridge.Tests -c Release
```

## 代码结构

| 文件 | 对应 Mac 版 | 说明 |
|---|---|---|
| `Program.cs` | `main.swift` | 入口 + 路由表 + 被动发现 |
| `TrayAppContext.cs` | `MenuBarController.swift` | 托盘图标 + 控制菜单 |
| `MirrorForm.cs` | `MirrorPopover.swift` | 240x240 屏幕镜像弹窗 |
| `PetPickerForm.cs` | `PetPickerWindow.swift` | petdex 桌宠选择器 |
| `PetdexService.cs` | `PetdexService.swift` | manifest / 精灵图 / GIF 合成 |
| `StatusService.cs` | `StatusReader.swift` | JSONL 日志扫描 + hook 事件 |
| `UsageFetcher.cs` | `UsageFetcher.swift` | 官方额度接口 |
| `SerialLink.cs` | `SerialLink.swift` | USB 串口发现、握手、状态推送和自动重连 |
| `DeviceClient.cs` | `DeviceClient.swift` | 设备 HTTP API + 自动配对/子网扫描 |
| `MiniHttpServer.cs` | `HTTPServer.swift` | 0.0.0.0:8765 极简 HTTP 服务 |
| `Rgb565.cs` | （MirrorPopover 内联） | RGB565 大端编解码 |
