<div align="center">

# OW Translator

**《守望先锋》国际服 Windows 实时聊天翻译工具**

本地识别中 / 英 / 韩 / 日四语 · 无遮挡鼠标穿透 HUD · 零注入安全回话

**简体中文** · [English](README.en.md)

[![Release](https://img.shields.io/github/v/release/ssbngb/ow-translator?style=flat-square&label=Release&color=0078D6)](https://github.com/ssbngb/ow-translator/releases/latest)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square)
![Runtime](https://img.shields.io/badge/.NET-10%20LTS-512BD4?style=flat-square)
![Anti-Cheat](https://img.shields.io/badge/Anti--Cheat-Zero%20Injection-FA9C1E?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-2EA043?style=flat-square)

[前往 Releases 下载](https://github.com/ssbngb/ow-translator/releases/latest) · [界面预览](#界面预览) · [快速上手](#快速上手) · [翻译与 OCR](#翻译引擎与本地-ocr) · [隐私与反作弊](#隐私安全与反作弊边界) · [从源码构建](#从源码构建与审计)

</div>

---

## 界面预览

**游戏内无遮挡悬浮译文 + `F6` 快捷回话条**（鼠标穿透，自动锚定聊天选区外侧，保留玩家昵称与频道色条，自动过滤系统提示）：

![无遮挡悬浮译文 HUD 与 F6 回话条演示](docs/assets/overlay-reply-demo.png)

**主界面 · 深色 / 明亮主题一键实时切换**（内置运行遥测卡片与即时试译沙盒）：

| 深色模式（默认） | 明亮模式 |
| :---: | :---: |
| ![深色模式主界面](docs/assets/home-dark.png) | ![明亮模式主界面](docs/assets/home-light.png) |

---

## 核心特性

- **四语双向实时译聊**：自动识别英 / 韩 / 日队友发言并译为简体中文；按 `F6` 唤出回话条，输入中文即可译为英 / 韩 / 日（默认自动匹配最近一位外语发言者）并复制，回游戏手动 `Ctrl+V` 发送。
- **零遮挡鼠标穿透 HUD**：译文支持锚定在聊天区**上 / 下 / 左 / 右**四个方向，空间受限时自动切换方位或暂隐；提供**自适应文字宽度**与**固定等宽**（`180–720 DIP`）实时调节、空闲自动淡出。
- **智能过滤与防抖**：专注队伍、全部、小队、私聊四类玩家频道，自动过滤换英雄、进退房与语音轮盘等系统文本，内置折行合并、多帧确认与自译回声抑制。
- **4,480+ 内置守望词典**：覆盖全 55 名英雄（官方名与常见外号）、技能与大招、威能（Perks）、韩语辅音缩写（`ㄱㄱ` / `ㅈㅅ` / `ㅅㄱ` / `정치`）及日服常见报点（`ミリ` / `アンチピック` / `リグル`），支持界面热编辑与自定义术语句内保护。
- **本地双 OCR + 三种翻译模式**：Windows 11 默认优先使用独立隔离进程的 OneOCR，全平台原生兜底 Windows OCR；翻译支持**免 Key 免费直连**、**DeepSeek / OpenAI 兼容 AI** 与**完全离线词典**，内置代理设置（直连 / 系统 / HTTP / SOCKS5）。
- **便携安全设计**：零注入、零读内存、零模拟按键；API Key 与自定义端点经 Windows DPAPI 加密落盘，回话写入自动附加 Windows 剪贴板历史与云同步排除标记。

---

## 快速上手

### 1. 下载便携包（二选一）

前往 **[GitHub Releases](https://github.com/ssbngb/ow-translator/releases/latest)** 下载最新版本，解压整个文件夹即可运行：

| 便携包 | 体积 | 适用环境 |
| :--- | :---: | :--- |
| **`OWTranslator-win-x64.zip`** | ~6.8 MB | 已安装 [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)（推荐） |
| **`OWTranslator-win-x64-self-contained.zip`** | ~79.3 MB | 未安装 .NET 10 运行时，解压即用 |

### 2. 游戏与运行前提

- **游戏显示**：《守望先锋》需设为 **无边框窗口** 或 **窗口化**，并关闭 HDR（标准 SDR）。
- **操作系统**：Windows 11 x64（已实机验证双 OCR）；Windows 10 x64 编译基线兼容（build 19041+），未打包便携版实机验收待签收。

### 3. 三步开始使用

1. **启动与确认**：解压后运行 `OwTranslator.App.exe`，阅读并确认首次隐私说明。
2. **框选聊天区（`F7`）**：进入游戏（或在首页开启 **演示模式** 框选桌面任意文字），按 `F7` 拖选聊天区域并确认。确认后会自动启动监控；游戏选区按客户区相对坐标保存，自动跟随窗口移动。
3. **看译文与快捷回话**：译文会实时悬浮在聊天区外侧。需要回话时按 **`F6`** → 输入中文并按 `Enter` → 译文自动复制 → 回游戏按 `Ctrl+V` 粘贴并手动发送。

### 默认快捷键

所有快捷键均可在 **悬浮窗与过滤** 页自定义，支持一键「恢复默认设置」（安全保留 API Key、聊天选区与自定义词典）：

| 默认快捷键 | 功能 | 说明 |
| :---: | :--- | :--- |
| `F6` | 唤出回话条 | `Enter` 翻译并复制；`Esc` 随时取消（翻译与写入期间均有效） |
| `F7` | 框选聊天区 | 校准游戏聊天区域（或演示模式捕获区域），确认后自动监控 |
| `F8` | 暂停 / 恢复监控 | 临时挂起抓屏并保留当前历史消息 |
| `F9` | 显示 / 隐藏译文窗 | 一键切换悬浮译文 HUD 可见性 |

> [!TIP]
> **主播模式提示**：开启游戏内「隐藏我的名称（Hide My Name）」时，游戏会为你分配随机匿名标签。建议在 **悬浮窗与过滤** 页关闭「自译回声抑制」或清空「我的游戏内显示名称」，以免偶发同名冲突。

---

## 翻译引擎与本地 OCR

### 翻译模式

在 **翻译引擎** 页面可随时切换以下三种策略：

| 模式 | 工作链路与数据去向 | 适用场景 |
| :--- | :--- | :--- |
| **免费直连 (`Free`)** | 本地词典 → 会话缓存 → **Bing 网页翻译**（`cn.bing.com`）→ **MyMemory**；配置非直连代理或显式开启 Google 兜底时可尝试 Google 翻译。 | 零配置即开即用（Best-Effort 免费链） |
| **AI 翻译 (`Ai`)** | 发送至自定义的 OpenAI 兼容接口（默认预设 DeepSeek `deepseek-flash`，默认关闭思考模式以降低延迟）；开启「允许 AI 降级」时，失败后可在剩余预算内回退免费通道。 | 追求高准确度、上下文理解与稳定低延迟 |
| **仅本地词典 (`LocalOnly`)** | 仅执行本机完整短语术语匹配，**不查远端缓存、零网络外发**。 | 离线环境或零数据出境需求 |

![翻译引擎与代理配置页面](docs/assets/translation-engine.png)

<details>
<summary><strong>免费通道限额与实测说明（点击展开）</strong></summary>

- **MyMemory 匿名接口**：单条请求上限 500 字节，官方匿名日额度 5,000 字符，共享出口 IP 较易触发限流（HTTP 429）。
- **Bing Web 会话安全**：会话 Cookie 仅驻留内存，仅用于同源翻译请求，绝不落盘或写入日志。
- **本机实测参考**：2026-12-10 与 2026-12-11 两轮直连无代理、关闭 Google 复核中，Bing 主通道分别通过 5/6 与 5/6，独立 MyMemory 探测在当前出口 IP 受限流。追求长期稳定建议配置 AI 接口。

</details>

### 本地 OCR 配置

- **Windows 11（推荐默认 `自动` · OneOCR）**：确保系统已安装新版 **Microsoft 截图工具（Snipping Tool）**。程序会自动发现本机组件，缓存至 `%LocalAppData%\OWTranslator\oneocr\versions\`，并在**独立 Job 隔离进程**中运行（崩溃或卡死自动回收并降级，不拖垮主程序）。升级截图工具后可在 **词典与 OCR** 页点击「重新检测」。
- **Windows 10 / 11（Windows OCR 兜底）**：系统需安装对应语种的 OCR 语言能力包（仅安装显示语言有时不含 OCR 组件）。可在系统 `设置 → 时间和语言 → 语言和区域` 的「语言选项」中安装，或以管理员 PowerShell 执行：

```powershell
# 查看本机可用的 OCR 语言能力包
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*' | Select-Object Name, State

# 按需安装对应语言包（示例：日语）
Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'
```

---

## 隐私、安全与反作弊边界

| 维度 | 实现边界与承诺 |
| :--- | :--- |
| **反作弊红线** | 仅使用标准 Windows 桌面接口（BitBlt 截图、只读窗口元数据、外部置顶窗、系统剪贴板）。**零 DLL 注入、零读游戏内存、零图形 API Hook、零模拟键鼠输入**。<br>*注：以上为本工具的技术边界说明，具体合规与裁量权归游戏运营方所有。* |
| **本地与外发边界** | 屏幕截图、选区坐标与解析出的**玩家昵称字段**永不上传；仅在启用远端翻译且未命中本地词典/缓存时发送剥离前缀后的**消息正文**或**回话条输入**。残损/疑似玩家前缀无法可靠剥离时仅留在本地。*（正文内部自身提及的人名如 `heal Kim99` 属于正文文本，会随正文发送；演示模式与试译沙盒遵循当前全局策略。）* |
| **凭据与日志安全** | API Key、自定义端点与损坏配置备份均采用当前 Windows 用户 **DPAPI** 加密保存于 `%AppData%\OWTranslator\config.json`；自定义端点密文无法解密时硬阻断 AI 派发，避免密钥误发默认端点。诊断日志仅记录脱敏 `Host`、白名单 `Path`、`HTTP Status` 与耗时，**零聊天正文、查询串、密钥、Token 或 Cookie 泄露**。 |
| **回话剪贴板隐私** | 写入回话译文时同步附加 Windows 剪贴板历史、云同步与监视排除标记（DWORD `0`），并仍由玩家手动 `Ctrl+V` 粘贴发送。 |
| **零私有依赖分发** | Windows 截图工具附带的 `oneocr.dll`、`oneocr.onemodel`、`onnxruntime.dll` 属于系统私有组件，**严禁提交至仓库或随发布包分发**（构建与发布脚本自动强校验拦截）。 |

---

## 当前 Beta 状态与待签收项

项目目前处于 **v0.1.3 Beta** 阶段。以下项目仍待实机签收（完整数据见 [Win11 验收记录](docs/superpowers/verification/2026-12-10-win11-verification.md)）：

- **OneOCR 边框口径**：56 条合成标注回放中 1.5× 频道与精确解析均达 **56/56**（0 漏行/拆行/多余行），BBox P95 为 `3.333 px`（高于 ≤ 1.5 px 门槛，属原生文本框与字墨边界口径差异），留待真实游戏画面标注后裁定；
- **实机待签收项**：Windows 10 x64 未打包便携实机、《守望先锋》真实对局 60 秒 CPU/FPS 性能基准、完整四语言包真实游戏画面回放、混合 DPI 双屏实机交互，以及设备间剪贴板云同步实机验证。

---

## 从源码构建与审计

在 Windows x64 安装 **.NET 10 SDK** 后，于仓库根目录执行：

```powershell
# 1. Release 构建与全量单元测试（当前 773 项通过）
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# 2. 生成便携包（自动生成 release-manifest.json 并运行安全审计）
.\scripts\publish-portable.ps1                                              # 默认框架依赖包 (~6.8 MB)
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained  # 自包含包 (~79.3 MB)

# 3. 独立复核发布包与 15 项负向安全夹具
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip -ExpectedManifestPath .\dist\OWTranslator-win-x64\release-manifest.json
.\scripts\test-release-audit.ps1 -ReleaseDir .\dist\OWTranslator-win-x64
```

- **设计规格**：[docs/superpowers/specs/2026-12-10-ow-translator-design.md](docs/superpowers/specs/2026-12-10-ow-translator-design.md)
- **开源协议**：本项目源代码采用 **MIT License** 开源，详见 [LICENSE](LICENSE)。
