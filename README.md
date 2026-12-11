# OW Translator

> 《守望先锋 2》国际服 Windows 实时聊天翻译助手 —— 本地识别中 / 英 / 韩 / 日四语，无遮挡悬浮译文，零注入安全回话。

**简体中文** · [English](README.en.md)

![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=flat-square)
![Runtime](https://img.shields.io/badge/.NET-10%20LTS-512BD4?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-2EA043?style=flat-square)
![Anti-Cheat](https://img.shields.io/badge/Game%20Boundary-Zero%20Injection-FA9C1E?style=flat-square)

**目录**：[界面预览](#界面预览) · [核心特性](#核心特性) · [快速开始](#快速开始) · [默认快捷键](#默认快捷键) · [翻译模式与通道说明](#翻译模式与通道说明) · [平台支持矩阵](#平台支持矩阵) · [本地 OCR 配置](#本地-ocr-配置) · [隐私、安全与反作弊边界](#隐私安全与反作弊边界) · [从源码构建与发布](#从源码构建与发布)

---

## 界面预览

> **游戏内无遮挡悬浮译文 HUD + `F6` 快捷回话条示意**（鼠标穿透，锚定在聊天选区外侧，保留原始玩家名与频道色条，自动过滤系统事件）：

![无遮挡悬浮译文 HUD 与 F6 回话条演示](docs/assets/overlay-reply-demo.png)

> **主界面 · 深色模式 / 明亮模式一键实时切换**（Apple HIG 风格布局，内置即时试译沙盒与运行状态遥测）：

| 深色模式（默认） | 明亮模式 |
| :---: | :---: |
| ![深色模式主界面](docs/assets/home-dark.png) | ![明亮模式主界面](docs/assets/home-light.png) |

---

## 核心特性

- **四语双向实时译聊**：自动将队友的**英 / 韩 / 日**聊天实时译为简体中文；按 `F6` 唤出回话条，输入中文即可译为**英 / 韩 / 日**（或自动跟随最近一位外语发言者）并一键复制，回游戏手动 `Ctrl+V` 发送。
- **无遮挡鼠标穿透 HUD**：译文悬浮窗可锚定在聊天区**上方、下方、左侧或右侧**，保留可见的原始玩家名与频道色条，空间不足时切换方位或暂隐，空闲自动淡出。
- **精准聊天过滤**：专注翻译队伍、全部、小队、私聊 4 类玩家消息；智能过滤英雄切换、进退提示、语音轮盘等系统文本，支持折行合并、多帧防抖与自译回声抑制。
- **内置 4,400+ 守望术语词典**：覆盖全 55 位英雄多语名称/外号、核心技能与大招、威能（Perks）、亚服高频韩语首字母缩写（`ㄱㄱ`/`ㅈㅅ`/`ㅅㄱ`/`정치`）与日服黑话（`ミリ`/`アンチピック`/`リグル`），支持界面内热编辑。
- **灵活翻译引擎**：支持**免 Key 免费直连**、**DeepSeek / OpenAI 兼容 AI** 与**仅本地离线词典**三种模式，内置代理配置（直连 / 系统 / HTTP / SOCKS5）。
- **低开销本地双 OCR & 双主题界面**：Win11 自动优先使用独立隔离进程的 OneOCR，全平台原生兜底 Windows OCR；界面支持**深色 / 明亮主题**实时切换，并提供**演示模式**与**即时试译沙盒**方便离线调试。

---

## 快速开始

### 运行前提

- **游戏显示设置**：《守望先锋 2》需设为 **无边框窗口** 或 **窗口化**，并关闭 HDR（使用标准 SDR）。
- **运行环境**：
  - **标准便携包**（体积小）：需先安装 **.NET 10 Desktop Runtime (x64)**。
  - **自包含便携包**：内置运行时，解压即用。

### 3 步上手

1. **解压并启动**
   将整个便携包解压到任意本地目录，运行 `OwTranslator.App.exe`，阅读并确认首次隐私说明。
2. **框选聊天区（`F7`）**
   进入游戏（或在「现在使用」页切换至 **演示模式** 框选桌面任意文字），按 `F7` 拖选聊天框区域。
   - 游戏模式选区按游戏客户区相对坐标保存，自动跟随窗口移动。
   - 演示模式使用独立的桌面绝对坐标，互不覆盖。
3. **开始监控与快捷回话**
   按 `F7` 确认选区后，监控会自动启动，译文实时显示在聊天区外。需要回复时按 **`F6`** → 输入中文并按 `Enter` → 自动翻译并复制到剪贴板 → 回到游戏 `Ctrl+V` 粘贴后手动发送。

> [!TIP]
> **主播模式提示**：如果在游戏内开启了「隐藏我的名称（Hide My Name）」，游戏会将你的名字替换为随机匿名标签。建议在 **悬浮窗与过滤** 页关闭「自译回声抑制」或清空「我的游戏内显示名称」，以免偶发同名碰撞。

---

## 默认快捷键

以下快捷键均可在应用的 **悬浮窗与过滤** 页面中自定义：

| 默认快捷键 | 功能 | 说明 |
| :---: | :--- | :--- |
| `F6` | 唤出回话条 | 输入中文按 `Enter` 翻译并自动复制；`Esc` 取消 |
| `F7` | 框选聊天区 | 校准游戏聊天区域（或演示模式捕获区域） |
| `F8` | 暂停 / 恢复监控 | 临时挂起抓屏，保留当前消息历史 |
| `F9` | 显示 / 隐藏译文窗 | 一键开关桌面悬浮译文 HUD |

> 游戏窗口最小化、分辨率变化、或选区超出屏幕边界时，程序会自动暂停抓屏，直至窗口恢复或重新按 `F7` 校准。

---

## 翻译模式与通道说明

可在 **翻译引擎** 页面按需切换翻译策略：

| 模式 | 工作方式与数据去向 | 适用场景 |
| :--- | :--- | :--- |
| **免费直连 (`Free`)** | 依次查询本地术语词典 → 会话缓存 → **Microsoft Bing 网页翻译**（`cn.bing.com`）→ **MyMemory**；若配置了非直连代理或显式开启 Google 兜底，还会尝试 Google 翻译。 | 零配置开箱体验（Best-Effort 免费链） |
| **AI 翻译 (`Ai`)** | 将正文发送至你配置的 OpenAI 兼容接口（默认预设 DeepSeek `deepseek-flash`，已默认关闭思考模式以降低延迟）。开启「允许 AI 降级」时，主请求失败后会在剩余预算内降级至上述免费通道。 | 追求最高准确度、语境理解与稳定性 |
| **仅本地词典 (`LocalOnly`)** | 仅执行本机完整短语术语匹配，**不查询远端缓存，不发起任何网络请求**。 | 离线环境或零数据出境需求 |

![翻译引擎与代理配置页面](docs/assets/translation-engine.png)

<details>
<summary><strong>免费直连通道实测记录与限额说明（点击展开）</strong></summary>

- **MyMemory 匿名接口**：单次请求上限 500 字节，官方标注匿名每日额度 5,000 字符，公共出口 IP 较易触发限流（HTTP 429）。
- **2026-12-10 本机实测**（无代理、关闭 Google，两轮冷会话共 6 次请求）：
  - **通过率 5/6**：首轮 Bing Web 全部成功完成韩→中、日→中、中→英；第二轮中→英在 3.0 秒整链截止前超时。
  - 同期独立探测 MyMemory 均返回 HTTP 429。
- Bing 会话 Cookie 仅驻留内存，并仅随固定同源翻译 POST 发送，绝不落盘或写入日志。

</details>

---

## 平台支持矩阵

本项目 API 编译基线为 **Windows build 19041 (x64)**。运行时 / 系统官方服务期与本应用的实机验收相互独立：

| 层级 | 覆盖系统范围 | 说明与当前状态 |
| :--- | :--- | :--- |
| **Tier A · 官方服务期平台** | `.NET 10 LTS` + 仍处于微软支持期的 x64 系统：<br>• Win11 25H2+ / 24H2 Enterprise & Education / LTSC 2024<br>• Win10 Enterprise LTSC 2021 / IoT LTSC 2021 | 需同时满足运行时与对应 Windows 版本处于官方服务期。 |
| **Tier B · v1 实机发布门槛** | • Win11 x64：实测 OneOCR 与 Windows OCR<br>• 目标 Win10 x64：以**未打包便携 EXE**实测 Windows OCR | **Win11 双引擎已实机验证**；<br>**Win10 便携版验收待目标机签收**。 |
| **Tier C · 社区尽力支持** | 其余 build 19041+ x64 系统（含已结束支持的普通 Win10 2004–22H2、Win11 21H2–23H2、Win11 24H2 Home/Pro） | 共享同一 API 基线，提供社区尽力兼容，无维护期承诺。 |

> [!IMPORTANT]
> **Windows 10 支持声明**：截至当前版本，Windows 10 未打包便携 EXE 下的 `Windows.Media.Ocr` 路径**尚未在目标 Win10 实机签收**，请以实际测试结果为准。

---

## 本地 OCR 配置

### 1. Windows 11（推荐默认「自动」模式 · OneOCR）

- 请确保系统已安装最新版的 **Microsoft 截图工具（Snipping Tool）**。
- 选择 **自动** 后，程序会自动从本机 `Microsoft.ScreenSketch` 发现兼容组件，提取至 `%LocalAppData%\OWTranslator\oneocr\versions\`，并在**独立隔离工作进程**中执行识别（崩溃或超时自动回收并回退，不拖垮主界面）。
- 若日后升级了系统截图工具，可在应用的 **词典与 OCR** 页面点击重新检测。

### 2. Windows 10 / 11（Windows OCR 兜底引擎）

若使用 Windows OCR，系统需安装对应语种的 OCR 语言能力（仅安装显示语言有时不含 OCR 组件）：

- **图形界面安装**：打开系统 `设置 → 时间和语言 → 语言（或语言和区域）` → 添加英语 / 韩语 / 日语 / 简体中文 → 进入「语言选项」安装基本键入等可选功能，随后在应用 **词典与 OCR** 页查看已就绪语言并调整优先级。
- **PowerShell 命令行安装（管理员权限）**：

```powershell
# 1. 查询本机可用的 OCR 语言能力包名称与状态
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*' | Select-Object Name, State

# 2. 按查询到的准确名称安装（示例：日语）
Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'
```

---

## 隐私、安全与反作弊边界

### 数据流向与隐私保护

- **始终留在本地**：屏幕截图、原始像素、选区坐标，以及解析出的**玩家发送者名称字段**不会上传。
- **发送至远端的内容**：仅在启用远端翻译且未命中本地词典/缓存时，发送剥离玩家前缀后的**消息正文**或**回话条输入**。
  - OCR 玩家前缀无法可靠剥离时，该行仅保留在本地。
  - 注意：若消息正文内部本身包含人名（例如 `heal Kim99`），该部分属于正文文本，会随正文一同发送。
  - 「现在使用」页的**即时试译沙盒**遵循当前全局翻译策略；开启「演示模式」后，选区内识别到的任意桌面文字也会按当前策略处理。
- **密钥与日志安全**：
  - API Key 和自定义 API 端点经当前 Windows 用户的 **DPAPI** 加密后保存在 `%AppData%\OWTranslator\config.json`。无法读取的配置原件也采用相同方式加密备份。
  - 诊断日志仅记录 `Host`、白名单 `Path`、`HTTP Status` 与耗时毫秒数，**聊天正文、查询参数、API Key、Token 与 Cookie 均不落盘**。
  - 代理设为 `直连` 时强制绕过系统代理；本地回环地址（`localhost` / `127.0.0.1`）同样直连。
- **回话剪贴板**：写入时附带 Windows 历史记录和设备同步排除标记。仍由玩家按 Ctrl+V 粘贴并发送。

### 反作弊与游戏交互边界

- 应用仅使用标准 Windows 桌面接口：**BitBlt 桌面截图**、**只读窗口元数据**、**外部置顶悬浮窗**与**系统剪贴板**。
- **严格零侵入**：无 DLL 注入、无游戏进程内存读取、无 DirectX / 图形 API Hook、无模拟键鼠按键发送（所有回复均由玩家自行粘贴并发送）。
- *说明：以上仅陈述本工具的技术实现边界，具体合规与裁量权归游戏运营方所有。*

---

## 从源码构建与发布

在 Windows x64 环境安装 **.NET 10 SDK** 后，于仓库根目录执行：

```powershell
# Release 构建与全量单元测试
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# 生成默认便携包（框架依赖，自动运行发布前安全审计）
.\scripts\publish-portable.ps1

# 单独运行仓库、发布目录与 ZIP 安全审计
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip

# 如需打包自带 .NET 运行时的自包含版本：
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained
```

- **打包输出**：`dist/OWTranslator-win-x64/` 目录与 `dist/OWTranslator-win-x64.zip`。
- **实测报告**：详见仓库内的 [Win11 实机验收报告](docs/superpowers/verification/2026-12-10-win11-verification.md)（包含硬件环境、IPC / OCR 延迟、进程内存占用、故障恢复与待签收项）。

---

## 开源协议与第三方依赖声明

- 本项目源代码基于 **MIT License** 开源，详见 [LICENSE](LICENSE)。
- Windows 截图工具附带的 `oneocr.dll`、`oneocr.onemodel`、`onnxruntime.dll` 属于系统本机私有组件，**严禁提交至代码仓库或随任何发布包分发**（`audit-release.ps1` 会在打包时自动强制拦截）。
