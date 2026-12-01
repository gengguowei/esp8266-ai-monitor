# 开发文档

> 面向想改代码 / 自己折腾硬件的人，普通使用看仓库根目录的 [README](../README.md) 即可。

一个 ESP8266 WiFi 时钟固件：显示时间 + Claude Code / Codex CLI 的实时工作状态和用量。
不需要任何官方账单 API key —— 数据来自两处本地已有的来源：

- **工作状态**（working/idle/offline）：本地会话日志的新旧程度
  - `~/.claude/projects/**/*.jsonl`（Claude Code 会话记录）
  - `~/.codex/sessions/**/*.jsonl`（Codex CLI 会话记录）
- **真实额度**（5h / 周窗口用量百分比 + 重置时间）：复用两个 CLI 已经存在本机的
  OAuth 登录凭据，直接调各自官方用量接口（做法与
  [CodexBar](https://github.com/steipete/CodexBar) 相同，token 只发给各自官方 API）：
  - Claude：Keychain 里的 `Claude Code-credentials` → `api.anthropic.com/api/oauth/usage`
  - Codex：`~/.codex/auth.json` → `chatgpt.com/backend-api/wham/usage`

架构：`mac-app/` 是一个 **Swift 原生菜单栏 app**（Windows 用户用 `windows-app/`，
功能一致的 C# 托盘移植版），读日志、开一个本地 HTTP 服务；
`firmware/` 是 ESP8266 固件，联网后每 15 秒轮询这个服务，把时间 + 状态画到 240x240
ST7789 彩屏上。桌宠动画（GIF）的上传和解码**全部在 ESP8266 板子上完成**，换形象不再需要
电脑参与（详见第 4 节）。

## 目录结构

```
mac-app/      Mac 原生菜单栏 app (Swift / SPM，仅用系统框架，无第三方依赖)
windows-app/  Windows 托盘 app (C# / .NET 8 WinForms)，功能与 mac-app 一致（见其 README）
firmware/     ESP8266 固件 (PlatformIO + Arduino framework)，含板上 GIF 解码
tools/        GIF -> RGB565 默认精灵图头文件的转换脚本（改编译进固件的默认动画时用）
```

## 1. 跑起 Mac 端菜单栏 app

> Windows 用户：功能一致的托盘版见 [`windows-app/README.md`](../windows-app/README.md)，
> 本节其余说明（左右键交互、自动配对、数据来源）同样适用。

需要 Xcode / Swift 工具链（macOS 自带 `swift`）。

```bash
cd mac-app
swift run                # 前台运行；或 swift build 后跑 .build/debug/AIClockBridge
```

菜单栏会出现一个**复古麦金塔小电脑图标**（代码画的模板图，自动适配深浅色菜单栏，
不占宽度显示额度数字）：

- **左键点击** → 弹出 ESP8266 屏幕的**实时镜像**：Mac 端用与固件完全相同的数据
  重绘同一个画面（方形额度环 + 当前桌宠动画 + logo + 额度文字），动画帧直接从设备
  `GET /sprite/<app>/raw` 拉取（设备正在用什么就播什么，自定义/内置都一样），
  working 时同步播放走路循环，随设备 2s/6s 切换同步换角色；底部附
  自动/Claude/Codex 快速切换。
- **右键点击** → 控制菜单：完整额度（5h/周 用量 + 重置倒计时）+ 设备遥控：

- **自动查找并配对设备**：一般不用手动——设备本来就在轮询本机的 `/status`，
  bridge 记下来访 IP 即完成发现（零扫描）；地址为空时自动配对，设备 DHCP 换了 IP
  也会自愈。菜单项走完整流程：最近来访 IP → 已配置地址复验 → 子网 /24 扫描兜底
  （覆盖"刚配完 WiFi、还没设过桥接"的全新设备）。
- **设置设备地址…**：手动填时钟的 IP（开机时屏幕会显示；有自动配对后基本用不上）
- **屏幕显示**：自动（A 股交易日北京时间 9:30–11:30、13:00–15:00 空闲时优先股票；Claude/Codex 工作或等待确认时切换到对应助手；其余时间空闲时按 Claude → Codex → UP主 轮换，每页 12 秒）/ 固定 Claude / 固定 Codex / 固定股票 / 固定 UP主。自动判断使用桥接状态中的 Unix 时间戳 `ts`；交易日由桥接的 `cn_trading_day` 字段给出（Windows 桥接 0.5.15 起内置交易所休市表，见 `ChinaMarketCalendar.cs`），未提供该字段的桥接（如 Mac 版）退回到只按星期判断。UP主轮换需固件 0.4.20。
- **更换桌宠动画…**：内置 [petdex.dev](https://petdex.dev) 画廊（3300+ 开源桌宠），
  搜索 → 选动画（待机/跑步/挥手…9 种）→ 预览 → 一键上传到设备
- **恢复默认动画**：删掉自定义 GIF，回到固件内置形象
- **把本机设为设备桥接**：一键把设备的 Bridge host 指到这台 Mac

验证服务是否正常：

```bash
curl -s http://localhost:8765/status | python3 -m json.tool
```

已验证返回示例（真实数据）：

```json
{
  "claude": {"status": "working", "tokens_today": 4868001, "session_min": 26, "session_window_min": 300},
  "codex":  {"status": "offline", "tokens_today": 61471, "primary_pct": 1.0, "primary_window_min": 300,
             "primary_reset_min": 0, "weekly_pct": 2.0, "weekly_window_min": 10080, "weekly_reset_min": 8729}
}
```

想要开机自启：`swift build -c release` 得到 `.build/release/AIClockBridge`，把它包成
LaunchAgent（`~/Library/LaunchAgents/`）即可，未内置，按需再加。

**注意**：HTTP 服务监听 `0.0.0.0:8765`，同一局域网内的设备都能读到（只是状态和 token
计数，不含任何 API key），如果在意，建议只在家庭可信网络下跑，或用系统防火墙限制。

### 数据来源与局限

- **额度（两家都是真实值）**：app 每 2 分钟调一次官方用量接口（见开头），拿到
  5h / 周窗口的已用百分比和重置时间，合并进 `/status` 下发给设备。接口 429 限流时
  自动退避 5 分钟并沿用上一次的数值。
- Claude 的 OAuth token 存在 Keychain，app 通过 `security` CLI 读取，第一次运行
  macOS 可能弹一次授权框（选"始终允许"即可）；`~/.claude/.credentials.json` 存在时
  优先读文件。
- 若凭据缺失/过期，额度显示"?"，工作状态仍照常工作（来自日志，不依赖网络）。

## 2. 烧录 ESP8266 固件

已确认的硬件：ESP8266EX（ESP-12S 模组）/ 4MB flash / CH340C 转串口，设备节点
`/dev/cu.usbserial-130`。这是拼多多"WiFi天气时钟 MG01"成品板，本质是 oshwhub 上
["SD2/小电视"开源方案](https://oshwhub.com/q21182889/sd2) 的量产版。

**接线是厂家固定的，一体成型无法重接**，网上能搜到的几份"看起来像"的教程接线图实测
都是错的——真正正确的引脚来自该开源项目附带的厂家参考固件源码
（`TFT_eSPI/User_Setup.h` + `SmallDesktopDisplay.ino`），已在实机验证点亮：

| 屏幕引脚 | 说明 | ESP-12S | GPIO |
|---|---|---|---|
| SCLK | SPI 时钟 | D5 | GPIO14（硬件 SPI）|
| MOSI | SPI 数据 | D7 | GPIO13（硬件 SPI）|
| CS   | 片选 | D8 | GPIO15 |
| DC   | 数据/命令选择 | D3 | GPIO0  |
| RESET| 复位 | D4 | GPIO2  |
| 背光 | LED 背光，**低电平点亮**，厂家固件用 PWM 调光 | D1 | GPIO5  |
| VCC  | 电源 | 3V3 | - |
| GND  | 地 | GND | - |

驱动型号也有讲究：要用 TFT_eSPI 的 `ST7789_2_DRIVER`（一个专门的简化初始化变体），
用普通的 `ST7789_DRIVER` 配合正确引脚依然点不亮。`platformio.ini` 里已经按这个组合
配置好了。

如果你买到的是完全不同的板子，改 `firmware/platformio.ini` 里 `build_flags` 的
`TFT_*` 几行即可；但如果就是这款"WiFi天气时钟 MG01"，直接用现在的配置就行，不用再猜。

```bash
cd firmware
python3 -m venv .pio-venv && source .pio-venv/bin/activate
pip install platformio
pio run -t upload          # 已验证：编译成功，Flash 45.7%，RAM 39.7%
```

Windows 上可以复用仓库内已经实机验证的刷写脚本：

```powershell
# 自动选择唯一的 USB 串口、备份完整 4MB Flash、写入并校验
powershell -ExecutionPolicy Bypass -File .\firmware\flash-windows.ps1

# 多串口时明确指定；也可手动指定 BIN
powershell -ExecutionPolicy Bypass -File .\firmware\flash-windows.ps1 `
  -Port COM4 -FirmwarePath .\dist\firmware-0.4.12.bin

# 只确认芯片和 Flash 容量，不执行备份或写入
powershell -ExecutionPolicy Bypass -File .\firmware\flash-windows.ps1 -VerifyOnly
```

脚本固定使用已验证的 ESP8266EX / 4MB / DIO / 40MHz 参数，默认先把完整 Flash 备份到
`dist/backup-esp8266-before-flash-*.bin`，随后只覆盖地址 `0x000000` 开始的应用固件，
不会执行 `erase_flash`，所以 LittleFS、WiFi、亮度和自定义动画配置均会保留。首次运行会把
`esptool 3.0` 安装到被 Git 忽略的 `firmware/.flash-tools/`，后续直接复用。

烧录后串口会打印调试日志（这版固件不再是"静默"的）：

```
[wifi] starting WiFiManager autoConnect...
*wm:AutoConnect
*wm:No wifi saved, skipping
*wm:StartAP with SSID:  AI-Clock-Setup
*wm:AP IP address: 192.168.4.1
```

首次开机（或 WiFi 配置丢失时）会开一个热点 `AI-Clock-Setup`，手机连上后自动弹出配置页
（或手动访问 `192.168.4.1`），选择你的 WiFi，并在 "Bridge host (ip:port)" 里填这台 Mac
的局域网 IP，例如 `192.168.1.23:8765`。保存后设备会记住配置（存在 LittleFS 里），下次
开机自动连线。

查看串口日志：

```bash
pio device monitor -b 115200
```

## 3. 屏幕布局

全屏单应用视图（不显示时钟），一次只显示 Claude 或 Codex 其中一个，规则：

- **只有一方在工作** → 固定显示正在工作的那个
- **两方都在工作** → 每 2 秒交替
- **都空闲** → 每 6 秒慢速交替
- Mac 菜单栏里也可以强制固定显示某一方（`POST /api/display`），固定后忽略上述规则

视觉元素：

- 屏幕中央：对应角色的大幅像素动画（Claude = 跑步的 Dario，Codex = 戴耳机的宠物），
  仅在该角色 `working` 时播放动画，否则停在静止帧。
- 屏幕四周一圈方形进度环：环的填充长度 = 用量百分比（Claude 用 5 小时滚动窗口已用
  比例近似，Codex 用真实的 5h `primary_pct`）；环的颜色/动画参考
  [vibecoding-signal-light](https://github.com/starlight36/vibecoding-signal-light)
  的红绿灯设计：
  - **常亮绿** = 空闲/离线，不需要关注
  - **绿→黄→红缓慢循环** = 正在工作
  - **红色闪烁**（最高优先级，覆盖其他状态）= 桥接服务连不上或数据过期（超过
    2 个轮询周期没更新），需要马上看一眼
- **整圈边框双色强提示 = 需要你审批或回答问题**：Grok / Codex / Antigravity 弹出权限审批（`attention: "approval"`）或向用户提问（`attention: "question"`）时，设备**强制抢占当前所有页面**（包括股票、UP主或手动固定页面）切到对应助手、临时拉满 100% 背光，并保留中央桌宠与左上角应用标识：
  - **审批（`approval`）**：14px 红黄双层加粗边框 180ms 高频交替闪烁 + 底部 `ACT NOW / APPROVE!`；
  - **提问（`question`）**：14px 青蓝双层加粗边框 180ms 高频交替闪烁 + 底部 `ASKING YOU / QUESTION?`；
  - 审批优先级高于提问，同级别多助手待处理时每 3 秒轮换。用户在终端/IDE 完成选择或回答后，立即熄灭闪烁并恢复原亮度、原固定页面或继续播放干活动画（5 分钟无响应自动超时清除）。
  - 桌面镜像弹窗同步显示红黄 / 青蓝强提示。

## 4. 自定义桌宠形象

两个入口，推荐 Mac 菜单栏（petdex 画廊 + 预览），设备网页作为兜底：

1. **Mac 菜单栏 →「更换桌宠动画…」**：从 [petdex.dev](https://petdex.dev) 的公开
   manifest（`assets.petdex.dev/manifests/petdex-v1.json`，3300+ 开源桌宠）搜索选择。
   每个桌宠是一张 1536x1872 的 WebP 精灵图（8 列 x 9 行，每帧 192x208，每行一种动画：
   待机/左右跑/挥手/跳跃/失败/等待/原地跑/思考）。app 在本地裁出所选动画行、缩放到
   目标插槽尺寸、合成黑底循环 GIF，然后 POST 到设备的 `/sprite/claude|codex`。
2. **设备网页** `http://<设备IP>/`：手动上传任意 `.gif`，适合用自己的图。

两条路最终都走同一条链路：设备收到 GIF 后**自己在板上解码并缩放**，立刻替换该角色的
动画，重启后也记得，**不需要重新编译或烧录固件**。

### 设备 HTTP API（Mac app 用的就是这套）

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/api/info` | 设备状态 JSON：ip/ssid/bridge/显示模式/当前显示/自定义精灵标记 |
| POST | `/api/display` | `mode=auto\|claude\|codex\|gemini\|stock\|up` 切换屏幕显示（stock=股票页，up=UP主页）|
| POST | `/api/bridge` | `host=ip:port` 设置桥接地址 |
| POST | `/api/brightness` | `level=0-100` 设置并持久化用户亮度 |
| POST | `/api/screen` | `on=0\|1` 临时关闭/恢复背光，不修改或持久化用户亮度 |
| POST | `/api/status` | 桥接在 WiFi 模式下即时推送 `/status` JSON（缩短强提示延迟） |
| POST | `/sprite/claude`、`/sprite/codex`、`/sprite/gemini` | multipart 上传 GIF 并板上解码替换 |
| POST | `/sprite/claude/reset`、`/sprite/codex/reset`、`/sprite/gemini/reset` | 删除自定义动画，恢复内置形象 |
| GET | `/sprite/claude/raw`、`/sprite/codex/raw`、`/sprite/gemini/raw` | 当前生效动画的原始帧流 `[1B帧数][RGB565大端帧...]`（镜像窗口用）|

`/api/info` 里的 `sprite_rev` 在每次上传/重置动画后自增，镜像端据此决定是否重新拉帧。
`screen_on` 表示临时背光开关；Windows 桥接还会在 `/status` 中持续下发该字段，使设备
重启或网络短暂中断后能够重新跟随 Windows 锁屏状态。

### USB 串口数据链路

设备与桌面桥接使用 CH340 串口的 115200 8N1 通道。Windows 端优先按 USB VID/PID
查找 CH340/CP210x，并用 `#HELLO` / `#DEVICE` 握手确认设备；握手成功后发送：

- `#STATUS {json}`：Claude/Codex 状态、额度和临时背光状态，每 5 秒
- `#STOCK {json}`：股票代码、价格和涨跌，每 5 秒
- `#CMD {json}`：显示模式、亮度和临时背光控制

所有帧以换行结尾。固件在最近 15 秒收到过有效串口帧时停止对应 HTTP 轮询；USB
拔出或客户端退出后自动恢复 WiFi。桌面端仍会在后台探测串口，重新连接后再次切回 USB。
动画上传/读取仍使用 HTTP。Windows 桥接已支持通过串口逐行传输股票中文名称图片；固件在 USB 链路有效时直接走串口，避免失败的 HTTP 请求阻塞串口接收。

## 5. 显示页面

Windows 客户端 0.5.9 / 固件 0.4.18 起删除网速页面、网卡与 CPU/内存采样、HTTP 接口和串口推送。
Windows 保留自动、Claude、Codex、股票、UP主；Mac 源码同步删除网速功能。
自动模式继续在助手状态与交易时间的股票页面之间选择。

Mac 端常驻进程由 LaunchAgent（`~/Library/LaunchAgents/local.AIClockBridge.plist`，
每 60 秒拉活 `mac-app/.build/AIClockBridge.app`）管理；**改代码后要把新二进制和
资源包同步进这个 .app**（`cp .build/debug/AIClockBridge .build/AIClockBridge.app/Contents/MacOS/`），
否则 LaunchAgent 会不断复活旧版本、和手动启动的新版本抢 8765 端口轮流应答。

## 6. Hooks 实时状态（秒级，参考 clawd-on-desk 的做法）

除了日志 mtime 轮询（保留为兜底），bridge 还接收两个 CLI 官方 hooks 的事件推送，
状态切换从"最多迟滞 20 秒"变成"毫秒级"：

- bridge 新增 `POST /event`，body：`{"agent":"claude|codex","event":"PreToolUse"}`
- `~/.claude/settings.json` 已注册 8 个事件的 curl hook（UserPromptSubmit/PreToolUse/
  PostToolUse/Stop/SessionEnd/Notification/PreCompact/SubagentStop，每条 `-m 1` 超时，
  不会拖慢 Claude Code；与已有 hooks 共存，靠命令里的 `8765/event` 标记幂等）
- 映射：UserPromptSubmit/Pre/PostToolUse 等 → working（TTL 10 分钟，覆盖长工具调用）；
  Stop/Notification 等 → idle（TTL 60 秒，只用来立刻压掉 mtime 的"工作尾巴"）
- Codex 侧已写入 `~/.codex/hooks.json` + `config.toml [features] hooks = true`，
  但 Codex 要求在 TUI 里跑一次 `/hooks` 信任新命令后才生效；未信任前走 mtime 兜底。
- 局限：事件是全局的不分会话——A 会话 Stop 会把还在干活的 B 会话压成 idle 最多 60 秒
  （B 的下一个工具调用事件会立刻翻回 working）。

### GIF 上传架构

架构：GIF 通过 `ESP8266WebServer` 的 multipart 文件上传（`HTTPUpload` 回调）边收边流式
写进 LittleFS 的临时文件（`/c.gif` / `/x.gif`），然后固件用
[AnimatedGIF](https://github.com/bitbank2/AnimatedGIF) 库**逐行解码**成设备要的 RGB565
帧，写入 `/c.bin` / `/x.bin`（格式 `[1字节帧数][各帧像素...]`），最后删掉临时 GIF。

ESP8266 总共只有 ~80KB RAM，一帧 120x120 的 RGB565 就 ~28KB，AnimatedGIF 自己也要
~24KB，两个大缓冲塞不下，所以整条链路都是**逐行流式、不常驻整帧**：

- 上传：multipart 分块写文件，不把整个 body 攒进一个 `String`（那样体积必炸内存）。
- 解码：AnimatedGIF 逐行回调，只用两条「一行」缓冲把源行最近邻缩放到目标尺寸，直接
  逐行写进 `.bin`；不覆盖到的区域用**上一帧**补齐（读回刚写进 `.bin` 的上一帧），
  这样被优化器裁成小矩形的 GIF（disposal method 1）也能拼对。解码期间才在堆上
  临时 `new` 出 AnimatedGIF，用完就 `delete`。
- 显示：每次也只把「当前要画的一帧」从 LittleFS 逐行读出来 `pushImage`，不整帧驻留内存。
- 没有自定义素材时，退回固件里编译好的默认动画（`firmware/include/img/*.h`）。

**注意事项 / 局限**：

- GIF 太大（尺寸很大、颜色/帧很多）可能因内存不足解码失败，页面会报错，换小一点的即可。
- 目标插槽尺寸固定：Claude 111x120、Codex 120x120，板上会最近邻缩放匹配（质量不如
  PIL 的 LANCZOS，像素风 GIF 通常没问题）。
- 最多取 GIF 的**前 8 帧**（没有整体帧数信息，就不做均匀抽帧了）。
- disposal method 2（"恢复到背景色"）没有单独区分，未覆盖像素保留上一帧而不是清空；
  对循环角色动画来说无所谓。
- WiFi 上传大文件偶尔会瞬时掉线（broken pipe 之类），失败重新上传一次即可。

## Windows UP主页面（0.5.8 / 固件 0.4.17）

`BilibiliMonitor` 负责 WBI 视频列表、视频作者及粉丝数据，只在 UP主页面启用后工作。
视频 60–70 分钟、粉丝 6 小时、批内请求间隔 6 秒；持久化全局风控闸门，412/429
后 6/12/24/48 小时退避。B 站固定直连，不做失败后的代理切换。普通 HTTP 本地设备
轮询与 B 站请求分离。Mac 端尚未加入 UP主功能。

`BilibiliScreen` 在 Windows 绘制中文、头像和北京时间，`UpScreenFrames` 把完整
RGB565 帧压成逐行 RLE：`#UP` 元数据 → `#WANTUP rev` → `#UPBEGIN rev` →
240 条 `#UPROW rev row base64` → `#UPEND rev` → `#UPOK rev`。每批最多 1400 字节，
避开状态发送批次。固件写临时文件，只有 240 行完整收齐才提交，闪存最多保留
两个页面槽；断线或丢行不会提交残图。图像修订号由 UID 和像素哈希生成，内容未变不重传。

HTTP 替代链路：`/up` 返回修订号/UID/页码/240×240 尺寸，`/up/screen.raw` 的首
4 字节是大端修订号，随后是 RGB565 图像。固件匹配修订号后逐行读取，避免分页切换
或换 UID 导致元数据与画面混用。一个分页停留 60 秒。

回归测试覆盖 UID 校验、实测 WBI 签名、最新视频选择、刷新合并、重启/换 UID 不绕过
冷却、Retry-After、部分成功保留、标题完整换行、像素逐行一致及串口缓冲边界。
真实接口探测记录见本地 `dist/research/bilibili-39627524/report.md`；系统代理集成
请求返回过 412，已保留独立测试闸门，不为验证而连续尝试。

## 已知限制 / TODO

- Mac 端 app 无鉴权，HTTP `/status` 监听 `0.0.0.0:8765`，仅建议在可信局域网使用（`/event` 与 `/hook/*` 仅允许本机回环调用）；设备的 HTTP API 同样无鉴权。
- Claude 用量接口有较严格的服务端限流（429），app 已做 60s 节流 + 429 后 5 分钟退避 +
  沿用旧值，偶尔菜单里额度会显示为几分钟前的数据。
- 未做开机自启 LaunchAgent，需要的话可以再加（见第 1 节）。
- 改**默认**编译进固件的动画（`firmware/include/img/claude_sprite.h` /
  `codex_sprite.h`）仍可用 `tools/convert_sprites.py` 生成新的 `.h` 后 `pio run -t upload`；
  日常换形象用菜单栏 petdex 选择器或设备网页即可，无需烧录。
