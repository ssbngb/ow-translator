<div align="center">

# OW Translator

**《守望先锋》国际服 Windows 实时聊天翻译工具**

本地识别中 / 英 / 韩 / 日四语 · 无遮挡四向穿透 HUD · 零注入安全回话与战术短语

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

**游戏内无遮挡悬浮译文 + `F5` 快捷回话条**（鼠标穿透，自动锚定聊天选区外侧，保留玩家昵称与频道色条，支持可选原文对照与战术短语）：

![无遮挡悬浮译文 HUD 与 F5 回话条演示](docs/assets/overlay-reply-demo.png)

**主界面 · 深色 / 明亮主题一键实时切换**（内置运行状态卡片、即时试译沙盒与本局记录面板）：

| 深色模式（默认） | 明亮模式 |
| :---: | :---: |
| ![深色模式主界面](docs/assets/home-dark.png) | ![明亮模式主界面](docs/assets/home-light.png) |

---

## 核心特性

- **四语双向实时译聊**：自动识别英 / 韩 / 日队友发言并译为简体中文；按 `F5` 唤出回话条，输入中文即可译为英 / 韩 / 日（默认自动匹配最近一位外语发言者，混排发言按主语种精准更新目标语）并复制，回游戏手动 `Ctrl+V` 发送。
- **高效安全回话体验**：复制后短暂回显实际译文；可选开启**可编辑预览确认**（首次 `Enter` 出预览、松开后再按一次确认复制）；支持剪贴板失败后直接编辑草稿或切换语种重译；内置 **6 条离线秒译战术短语**（最多自定义 12 条，支持 JSON 导出/导入与一键恢复默认、点击与 `Alt+5–9`，不覆盖未发出的手打草稿），并支持 `Ctrl+Tab` / `Alt+1–4` 键盘快切语种。
- **零遮挡四向穿透 HUD**：支持指定**上 / 下 / 右 / 左**任意方向优先锚定，物理定位后强制读回并校验零交集，空间受限时自动翻侧或暂隐，绝不遮挡原聊天；回话条自动避让悬浮译文；响应任务栏与工作区变化自动重排；支持**自适应文字宽度 / 统一等宽**（`180–720 DIP`）、**可选原文副行对照**、空闲自动淡出及按游戏客户区分辨率记忆多组选区（最多 16 组）。
- **纯内存「本局记录」面板**：侧栏实时查看最近 **100 条**已译消息，支持关键词搜索、频道筛选与一键安全复制原文 / 译文（剪贴板写入不阻塞主监控锁）；记录仅驻留内存，清空、重置或退出即释放，绝不落盘。
- **严格过滤地图文字、系统提示与中文轮盘**：正式游戏模式强制校验可识别的玩家聊天前缀，**绝不单凭文本颜色放行**，并隔离暗背景白色前景 HUD（如段位徽章）与彩色聊天通道的色偏干扰，从根源阻断透明聊天框背后的地图招牌与 HUD 文本；完整识别中文客户端换英雄（`切换至` / `曾使用` / `之前为` 等）、国服语音频道提示（含 `- 自由发言 / - 按键说话` 与 `N名玩家在频道中按下P进入频道` 折行）、交流轮盘、信号轮盘、复活倒计时与定向互动（兼容 `士兵:76` 等带冒号英雄名、大招图标缺字及 OCR 拆行）；即使关闭过滤开关，系统提示、轮盘与残损歧义片段仍严格留在本地，绝不外发翻译或进入 AI 上下文。
- **全场景防漏译与防重复翻译时间线**：
  - 支持物理行重排、多列隔离折行合并、多帧共识、补行按视觉顺序（`DisplayOrder`）插入与跨代际隔离的自译回声抑制；
  - 独立追踪受阻后行等待时间，杜绝前驱 OCR 持续抖动饿死后行导致的漏译；静止画面在固定网格快路外补充有界全像素检查，避免短笔画落在采样缝隙漏扫；
  - 兼容聊天框淡出重现、切记分板/回放、结算过场上下位移与频道图标横向偏移、背景变色导致的频道抖动（`Team ↔ Unknown`）、淡出失饱和灰条重现、标点空格抖动（`really ?` ↔ `really?`）、行尾 `?` 丢失、韩语辅音抖动（含 `ㅈㅈ ↔ 지지`）及屏蔽词 `[[举报]](report)` 括号噪声，保持原有消息不重复翻译，同时准确识别底部新增的合法重复发言。
- **高并发队列与 AI / 免费链护栏**：
  - 团战突发刷屏下，本地词典（L0）与本代可用会话缓存（L1，离线模式与带语境 AI 严格排除）均走零等待快速通道，远端队列优先保新并跳过注定过期的僵尸请求；补入的历史缺行不乱序追加至 AI 短上下文队尾；
  - AI 引擎内置原文回显、系统提示词残片、历史近义回显与超长/多行输出拦截（同时避免误拒正常短战术词），免费链同步校验解码后的多行与超长异常；被拒绝的异常响应绝不显示、绝不写入缓存，也不误触发熔断；
  - 切换代理自动释放网络故障熔断，同时严格保留服务端 HTTP 429 `Retry-After` 冷却并对极端远期响应头设置 15 分钟安全上界，避免整局锁死。
- **4,500+ 内置守望词典与极致热路径性能**：
  - 覆盖全 55 名英雄（官方名与外号）、技能与大招、威能（Perks）、韩语辅音缩写（`ㄱㄱ` / `ㅈㅅ` / `ㅅㄱ` / `정치`）及日服报点（`ミリ` / `アンチピック` / `リグル`）；支持界面热编辑、句内保护（兼容全角/空格/韩语助词与中文复合词排除）、UTF-8 JSON 补丁导入/导出（v1 补丁支持表达内置词条删除，默认仅合并，明确同意后应用删除，兼容旧版数组）及单条或全量恢复；
  - 热路径零分配深度优化：40 行候选匹配分配下降 **90.2%**、术语保护还原分配下降 **96.4%**、4,500+ 词典检索实现批量投影与通知合并；抓屏 Alpha 强制不透明（SIMD 提速 **7.4×**）与 OCR 1.5× 双线性缩放（AVX 四通道并行提速 **2.0×**）均保持位级一致；按尺寸与显示代复用 GDI 内存 DC / DIBSection 并配合管道帧缓冲池化，仪表盘提供纯内存零敏感数据的长时排位健康度自检（OCR P95、快通/远端命中、工作集内存与 GDI 句柄）。
- **本地双 OCR + 三种翻译模式 + 省心自动化**：
  - Windows 11 默认优先独立 Job 隔离进程 **OneOCR**（尺寸上限独立于 WinRT，可恢复单帧拒绝不再误降级整个会话），全平台原生兜底 **Windows OCR**（多语融合加入 X 轴双栏隔离、均衡东亚脚本计分及基于词框间距的 CJK/日文人造空格智能清洗）；
  - 支持**免 Key 免费直连**、**DeepSeek / OpenAI 兼容 AI**（默认 `deepseek-flash` 关闭思考模式，可配超时与 60 秒短上下文）与**仅本地词典**（分区草稿隔离，随时一键切纯本地离线）；内置直连 / 系统 / HTTP / SOCKS5 代理；
  - 支持按键录入器自定义热键（拦截未带修饰键的裸字母/数字/空格，冲突时原子回滚），可选登录自启、启动缩到托盘及检测到游戏自动挂靠监控；零注入、零读内存、零模拟按键，敏感凭据 DPAPI 加密落盘。

---

## 快速上手

### 1. 下载便携包（二选一）

前往 **[GitHub Releases](https://github.com/ssbngb/ow-translator/releases/latest)** 下载最新版本，解压整个文件夹即可运行：

| 便携包 | 体积 | 适用环境 |
| :--- | :---: | :--- |
| **`OWTranslator-win-x64.zip`** | ~7.0 MiB | 已安装 [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0)（推荐） |
| **`OWTranslator-win-x64-self-contained.zip`** | ~79.5 MiB | 未安装 .NET 10 运行时，解压即用 |
| **`OWTranslator-ocr-pack-win-x64.zip`**（可选） | ~31.6 MiB | **Windows 10 用户推荐**：中/韩/英增强本地 RapidOCR 扩展包（软件内「词典与 OCR」一键在线安装或导入） |

### 2. 游戏与运行前提

- **游戏显示**：《守望先锋》需设为 **无边框窗口** 或 **窗口化**，并关闭 HDR（标准 SDR）。
- **操作系统**：Windows 11 x64（已实机验证双 OCR 与四语能力包）；Windows 10 x64 共享 Build 19041+ 编译基线，未打包便携实机验收待签收。
- **客户端语言**：专为国际服**简体 / 繁体中文客户端**玩家优化，系统消息、交流轮盘与信号过滤默认按中文客户端格式精准匹配。

### 3. 三步开始使用

1. **启动与确认**：解压后运行 `OwTranslator.App.exe`，阅读并确认首次隐私说明。
2. **框选聊天区（`F6`）**：进入游戏，按 `F6` 拖选聊天区域并确认。确认后会自动启动监控，并为当前游戏分辨率自动记忆选区。也可以在首页开启 **演示模式**，框选桌面上的普通外语文字（例如黑底白字或白底黑字的 `hold the point`），无需玩家昵称。
3. **看译文与快捷回话**：译文实时悬浮在聊天区外侧（可在侧栏「本局记录」回看或复制最近 100 条）。需要回话时按 **`F5`** → 输入中文或点击战术短语 → 译文自动复制 → 回游戏按 `Ctrl+V` 粘贴并手动发送。

### 关于与更新

左侧「关于与更新」页面可查看当前版本、发布说明并手动检查 GitHub Releases。默认每次启动在后台检查一次，发现新版后窗口顶部会持续提醒，程序在后台时也会发送可点击的托盘提醒。网络失败、超时或 GitHub 限流会显示原因，可稍后手动重试。

点击下载按钮会打开浏览器中的项目 Release 页面。下载对应便携包，退出软件后解压新版本即可，配置保留在当前 Windows 用户目录。程序不会自动下载、安装或覆盖文件。

检查更新沿用「翻译引擎」中已保存的代理设置，不发送聊天、截图、API 密钥或录制文件。预发布程序会同时检查预发布版本，正式版仅检查正式发布。更新检查独立于翻译模式，完全离线使用时请关闭「启动时自动检查更新」并避免手动检查。

### 快捷键一览

所有全局快捷键均可在 **悬浮窗与过滤** 页通过按键录入器直接按下录入（`Backspace` / `Delete` 恢复已保存值，侧栏与托盘提示实时同步），支持一键「恢复默认设置」（安全保留 API Key、聊天选区与自定义词典；若恢复默认遇热键冲突，外观、过滤与热键将整体原子保持原值）：

| 快捷键 | 作用域 | 功能说明 |
| :---: | :---: | :--- |
| `F5` | 全局（可改） | 唤出安全回话条 |
| `F6` | 全局（可改） | 框选聊天区，按客户区尺寸保存并自动启动监控 |
| `F7` | 全局（可改） | 暂停 / 恢复监控（保留当前历史消息） |
| `F8` | 全局（可改） | 显示 / 隐藏译文悬浮窗 |
| `Enter` / `Esc` | 回话条内 | 翻译并复制（开启预览确认时首按出预览、松开再按复制）；`Esc` 可在剪贴板预约提交前取消 |
| `Ctrl+Tab` / `Alt+1–4` | 回话条内 | 循环切换目标语种，或直切 自动 / EN / KO / JA（预览或复制失败态支持切语种重译） |
| `Alt+5–9` | 回话条内 | 快速触发前 5 条一键战术短语（保留未发出的手打草稿） |

> 上述全局键为默认值，实际生效热键实时显示于托盘提示与主界面底栏。为防止误抢游戏聊天输入，单个字母、数字与空格键必须搭配修饰键（如 `Ctrl` / `Alt` / `Shift`）。

> [!TIP]
> **主播模式提示**：开启游戏内「隐藏我的名称（Hide My Name）」时，游戏会为你分配随机匿名标签。建议在 **悬浮窗与过滤** 页关闭「自译回声抑制」或清空「我的游戏内显示名称」，以免偶发同名冲突。

---

## 翻译引擎与本地 OCR

### 翻译模式

在 **翻译引擎** 页面可随时切换以下三种策略（支持分区草稿校验，隐藏的 AI/代理草稿不会阻断切换到「仅本地词典」）：

| 模式 | 工作链路与数据去向 | 适用场景 |
| :--- | :--- | :--- |
| **免费直连 (`Free`)** | 本地词典 → 会话缓存 → **Bing 网页翻译**（`cn.bing.com`）→ **MyMemory**；配置非直连代理或显式开启 Google 兜底时为末路预留独立预算尝试 Google 翻译。 | 零配置即开即用（Best-Effort 免费链） |
| **AI 翻译 (`Ai`)** | 发送至所配的 OpenAI 兼容接口（默认预设 DeepSeek `deepseek-flash`，默认关闭思考模式，超时默认 5000 ms，可设 1500–8000 ms；可选附带 60 秒内最多 3 条已过滤正文作语境参考）。内置原文回显、提示词残片与上下文回显校验（异常输出自动拦截、不缓存、不触发熔断）；开启「允许 AI 降级」时，免费链可在剩余预算内兜底。 | 游戏黑话最地道、响应与质量兼顾 |
| **仅本地词典 (`LocalOnly`)** | 仅执行本机完整短语术语匹配，**不查远端缓存、零网络外发**。 | 离线环境或零数据出境需求 |

![翻译引擎与代理配置页面](docs/assets/translation-engine.png)

<details>
<summary><strong>免费通道限额与实测说明（点击展开）</strong></summary>

- **MyMemory 匿名接口**：单条请求上限 500 字节，官方匿名日额度 5,000 字符，共享出口 IP 较易触发限流（HTTP 429）。
- **Bing Web 会话安全**：会话 Cookie 仅驻留内存，仅用于同源翻译请求，绝不落盘或写入日志；并发共享页面失败仅按一次故障计入熔断。
- **本机实测参考**：直连无代理环境下 Bing 主通道可用率高，独立 MyMemory 探测在共享出口 IP 较易限流。追求长期稳定与地道游戏黑话建议配置 AI 接口。

</details>

### 本地 OCR 配置

- **Windows 11（推荐默认 `自动` · OneOCR）**：确保系统已安装新版 **Microsoft 截图工具（Snipping Tool）**。程序会自动发现本机组件，缓存至 `%LocalAppData%\OWTranslator\oneocr\versions\`，并在**独立 Job 隔离进程**中运行（崩溃或卡死自动回收并降级，不拖垮主程序）。升级截图工具后可在 **词典与 OCR** 页点击「重新检测」。
- **Windows 10（推荐可选 · 本地 RapidOCR 扩展包）**：主程序保持轻量且不含任何 ONNX 二进制；如需在 Win10 下获得高准确度韩/中/英混合聊天识别，可在侧栏 **词典与 OCR** 页导入或安装独立扩展包 `OWTranslator-ocr-pack-win-x64.zip`（安装至 `%LocalAppData%\OWTranslator\ocr-pack\`，SHA-256 校验并在独立隔离子进程 `--rapidocr-worker` 中运行，支持一键卸载）。`自动` 模式下优先级为 **OneOCR → RapidOCR 扩展包 → Windows OCR**。
- **Windows 10 / 11（Windows OCR 兜底）**：系统需安装对应语种的 OCR 语言能力包（仅安装显示语言有时不含 OCR 组件）；未安装所需外语 OCR 包时界面会明确提示。窗口遮挡检测已改用 DWM 真实可见边界并报告遮挡进程，避免 Win10 隐形阴影误报遮挡。可在系统 `设置 → 时间和语言 → 语言和区域` 的「语言选项」中安装，或以管理员 PowerShell 执行：

```powershell
# 查看本机可用的 OCR 语言能力包
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*' | Select-Object Name, State

# 按需安装英 / 韩 / 日三语 OCR 语言能力包
Add-WindowsCapability -Online -Name 'Language.OCR~~~en-US~0.0.1.0'
Add-WindowsCapability -Online -Name 'Language.OCR~~~ko-KR~0.0.1.0'
Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'
```

---

## 隐私、安全与反作弊边界

| 维度 | 实现边界与承诺 |
| :--- | :--- |
| **反作弊红线** | 仅使用标准 Windows 桌面接口（BitBlt 截图、只读窗口元数据、外部置顶窗、系统剪贴板）。**零 DLL 注入、零读游戏内存、零图形 API Hook、零模拟键鼠输入**。<br>*注：以上为本工具的技术边界说明，具体合规与裁量权归游戏运营方所有。* |
| **传输与剪贴板提交** | 远端强制 HTTPS；仅显式本机回环 `localhost`、`127.0.0.1`、`[::1]` 允许明文 HTTP 且强制绕过代理。回话与历史复制在剪贴板线程预约提交，预约完成后关闭窗口或清空历史不会撤销本次写入。 |
| **本地与外发边界** | 截图、选区坐标、本局 100 条历史记录与解析出的**玩家昵称字段**均只留在本地（历史仅驻内存，退出即清）。正式游戏模式下，无前缀地图/HUD 文本、残损前缀与歧义括号片段（`Ambiguous`）、系统消息、中文交流/信号轮盘与定向互动**绝不外发翻译、绝不进入 AI 上下文**（即使取消系统过滤勾选也严格留在本地）。AI 入站可选发送同一对局代际、60 秒内最多 3 条已过滤正文作参考（新安装经隐私同意默认启用；旧版已同意用户升级保持单句外发，可在设置手动开启）。被内容护栏拦截的异常译文绝不展示或缓存。正文中手打提及的人名仍是正文的一部分。 |
| **凭据、文件与注册表安全** | API Key、自定义端点与损坏配置备份均采用当前 Windows 用户 **DPAPI** 加密保存于 `%AppData%\OWTranslator\config.json`；端点密文无法解密时硬阻断 AI 派发；词典导出禁止覆盖应用托管配置与词典文件；登录自启（默认关闭）仅写入当前用户 `HKCU\...\Run` 并在启动时双向校准。常规诊断日志仅记录脱敏 `Host`、白名单 `Path`、`HTTP Status` 与耗时，UI 错误提示不透出原始异常正文，常规日志不写聊天正文、上下文、查询串、密钥、Token 或 Cookie。下方的靶场录制需要单独开启。 |
| **剪贴板隐私** | 回话、战术短语与本局历史复制均附加 4 项 Windows 剪贴板历史、云同步与监视排除标记（DWORD `0`），并仍由玩家手动 `Ctrl+V` 粘贴发送。 |
| **零私有依赖分发** | Windows 截图工具附带的 `oneocr.dll`、`oneocr.onemodel`、`onnxruntime.dll` 属于系统私有组件，**严禁提交至仓库或随发布包分发**（构建与发布脚本自动扫描 Git 索引、可达树与发布包强校验拦截）。 |

---

### 日志与反馈

遇到问题后，在侧栏「日志与反馈」导出一个 ZIP，点击「打开反馈文件夹」（资源管理器自动定位选中刚导出的 ZIP），检查内容后连同问题出现的时间和操作步骤一起反馈。导出不需要停止监控。**退出程序前请导出**，临时会话数据会在退出时自动清理。

- **基础日志**随游戏监控自动开启，可以关闭，内存中滚动保留最近 **2 小时**（最多 `32 MiB`），连续相同的遮挡/繁忙/抓取异常事件自动去重。包含版本、系统、游戏窗口尺寸和 DPI、资源使用量、OCR 引擎、翻译模式、DeepSeek 思考开关、队列和请求耗时、重试及错误码，不含聊天正文、玩家名或截图。导出的 `events.jsonl` 适合排查性能和请求失败。
- **详细诊断**默认关闭，开启后以磁盘临时会话流式写入（`%LocalAppData%\OWTranslator\Diagnostics\.sessions`），不再受早先 30 分钟 / 120 张上限限制；**暂停监控不会中断或清空详细诊断**，演示模式也可录制详细日志。可回放的 `session.jsonl` 还包含 OCR 原文、最终显示译文（按 timelineEpoch 和 seq 关联 terminal 事件）、玩家名、坐标、频道、对齐结果及时间线状态（含开始时最多 40 条历史和待确认消息）。详细诊断期间基础日志暂停，关闭后会重新开启新的基础日志。
- **容量上限与智能截图**：详细诊断可在页面选择磁盘容量上限（`64 / 128 / 256 / 512 MiB`，默认 `128 MiB`）。勾选「附带聊天选区截图」后默认按 **事件关键帧（SmartKeyframe）** 仅在识别结果变化或提交时保存截图（也可选 500ms 定时模式），达到容量上限后自动滚动覆盖较早的未标记截图；取消勾选会立即清除本会话已存图片。
- **标记此刻（`Ctrl+Alt+F9`）**：开启详细诊断后，既可在「日志与反馈」页点击「标记此刻」（切出游戏后会附带最近一帧游戏聊天画面），也可开启游戏内临时热键 **`Ctrl+Alt+F9`** 随手打点。标记时刻会写入 `summary.txt` 顶部摘要，对应关键帧受保护不被滚动覆盖。
- 导出 ZIP 附带中文摘要 `summary.txt`，列出耗时、失败、标记时刻及待核对时间点。关闭/清空详细诊断或正常退出时自动清理临时目录（清空不会删除已导出的 ZIP）。程序不会自动上传诊断包，也不记录 API 密钥、代理凭据、HTTP 请求体、服务商原始响应或剪贴板内容。

高级入口 `OWTRANSLATOR_RECORD=manual`、`60` 或 `120` 仍使用传统录制，直接将详细日志和截图写入磁盘，分别手动停止或在 60、120 秒后结束。

#### 离线回放详细日志

在仓库根目录运行以下命令，解压并回放最近一次导出的详细日志。解压目录也包含聊天内容，用完请自行删除。

```powershell
$zip = Get-ChildItem "$env:LOCALAPPDATA\OWTranslator\Diagnostics" -Filter 'OWTranslator-detailed-*.zip' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
$folder = Join-Path $env:TEMP ([Guid]::NewGuid().ToString('N'))
Expand-Archive -LiteralPath $zip.FullName -DestinationPath $folder
& '.\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.exe' --replay-recording (Join-Path $folder 'session.jsonl')
```

回放使用记录的初始状态、OCR 行和时间重新运行合行、解析、对齐和多帧确认，无需联网或 PNG，也不会重新调用原生 OCR。每条 `replayed` 输出本次算法实际提交的消息。`replayedPlayers` 为本次玩家消息次数，`recordedOnly` 与 `replayOnly` 按消息身份、出现时间和顺序比较，忽略去重修复造成的序号平移。

退出码 0 表示提交序列一致，1 表示录制不完整或读取失败，2 表示提交有差异。修复重复消息后回放旧日志会返回 2，需要核对实际消息和差异摘要。`recorded-provider`、`recorded-*` 耗时、`lostFrames`、`expired` 与 `gapRows` 均来自原始录制，分别包含服务结果、阶段耗时、丢失未确认候选的帧、确认过期和旧算法缺口判定，不能当作新算法的实测结果。`scanGap` 是两次扫描的间隔。判断文字首次出现到首次识别的延迟需结合 PNG 和 `capturedAtMs`，仅靠扫描间隔无法判断。

新录制的逐行对齐判定包含 `New`、`History`、`HistoricalExpansion` 与 `Restore`，并为已匹配行输出 `matchedSeq`。对齐使用完整保留历史的有序映射，上方或中间展开的历史行不补翻，底部新增行进入确认。单个锚点上方恰好多一个玩家行时保留新消息歧义，上方展开两行及以上时按历史处理。详见 [2026-12-17 靶场回放验证](docs/superpowers/verification/2026-12-17-field-recording-alignment.md)。

---

## 当前 Beta 验证状态与待签收项

当前版本为 **v0.3.6beta**。

- **重复翻译修复**：加强历史消息、滚动位置、相邻行、频道变化和 OCR 抖动匹配，避免同一条聊天因慢帧或单字变化重复提交，同时保留真实连续发言。
- **韩文 OCR 与术语修复**：改进 ㄴㅇㅅ、ㅈㅈ、ㄹㅇ、ㅈㅂ 等短词识别，修复地图、昵称和韩服游戏口语误读，并补充常用游戏词典。
- **诊断日志增强**：详细日志的 terminal 事件记录最终译文，能够按 timelineEpoch 和 seq 回溯 OCR 原文到显示结果。

- **Windows 10 增强本地 OCR 扩展包（重要更新）**：主便携包保持约 7 MiB 零 ONNX 轻量化；Windows 10 用户可在侧栏 **词典与 OCR** 页一键在线下载或离线导入 `OWTranslator-ocr-pack-win-x64.zip`，通过独立隔离 `--rapidocr-worker` 子进程提供高准确度中/韩/英聊天识别（`自动` 模式优先级为 **OneOCR → RapidOCR 扩展包 → Windows OCR**）。同步修复 Win10 窗口隐形阴影误报遮挡（改用 DWM 真实边界并显示遮挡进程）与 Windows OCR 缺失外语语言包提示。
- **实机对局 OCR 与去重加固**：裁剪 OW2 左侧频道图标（消除 `😴/🙌/🎒/Ψ/"` 幻觉）、隔离右侧白色段位 HUD（如 `翡翠1`）与彩色聊天通道、保护国服系统/语音通知中文后缀防下一行韩文昵称混入正文、韩文正文同步复核韩文 `[昵称]`、支持国服 `- 自由发言 / - 按键说话` 语音通知与缺「已」字大招提示过滤、并补齐 `ㅈㅈ ↔ 지지` 与 `[[举报]](report)` 抖动归并。
- **「日志与反馈」重设计**：基础日志延长至 2 小时并对连续遮挡/抓取异常去重；详细诊断改为磁盘临时会话流式写入（`64–512 MiB` 可选，默认 `128 MiB`，暂停监控不中断），支持 `SmartKeyframe` 事件关键帧截图与 `Ctrl+Alt+F9` 游戏内标记此刻。

### v0.3.3 与此前版本的验证记录

- **2026-12-17 自动化验证**已在清理构建缓存后完成 Release 构建，零警告、零错误，**1,420 / 1,420** 项自动化测试通过，零失败、零跳过。已生成 v0.3.3 Beta 普通便携包与自包含包，两种包均通过发布安全审计、原生 Worker 冒烟 **10/10**、六项模拟调度回放及解压后自检，**15/15** 发布安全负向夹具全部拒绝。包大小、哈希与验证边界见 [打包验收记录](docs/superpowers/verification/2026-12-17-v0.3.3-packaging.md)。独立调试页面已验证开关、重复录制、关闭监控、写入失败、退出等待、深浅色主题及最小窗口滚动。靶场完整录制回放移除一次旧消息重翻并保留真实复读，详见 [靶场回放验证](docs/superpowers/verification/2026-12-17-field-recording-alignment.md)。两轮源码审计报告见 [维度 1/2/5](docs/superpowers/verification/2026-12-13-ow-translator-audit-1-2-5.md) 与 [维度 3/4/6/7](docs/superpowers/verification/2026-12-13-ow-translator-audit-3-4-6-7.md)。
- **《守望先锋》实机复测**：已完成多轮源码审计加固、实机标点空格/淡出灰条去重，以及日服实机短东亚 ID 拉丁误读（如 `[てんい]` → `[Tht]`/`[Thl]`/`[Thti]`）二次隔离恢复、频道图标前缀兼容与全链路多重 OCR 抖动防重加固。
- **双 OCR 标注回放实测（56 条合成四语标注）**：默认 1.5× 下两款引擎的原生框误差、Windows OCR 的精确解析率仍未达标。
  - **OneOCR 1.5×**：频道与精确解析均达 **56/56**（0 漏行 / 拆行 / 多余行），影子 InkBox P95 为 **`1.000 px`**（原始原生框 P95 为 `3.333 px`，待后续结合更多真实游戏画面标注统一几何口径）；
  - **Windows OCR 1.5×（默认运行缩放）**：跨语种包络子片段剪枝与括号单字母粘合后，拆行归零（行错 **`0/56`**）、频道 **`56/56`**，总精确解析提升至 **`41/56`**（默认三语 EN `13/14`、KO `11/14`、JA **`14/14`** 满贯）；
  - **Windows OCR 2×（本机四语能力包就绪）**：经词框几何间距 CJK 空格清洗与防跨语种误判多语融合计分优化后，BBox P95 降至 **`0.500 px`**（≤ 2 px 达标）、行错 **`0/56`**、频道 **`56/56`**，总精确解析由 `18/56` 跃升至 **`40/56`**（其中默认三语 EN `12/14 → 13/14`、KO `6/14 → 10/14`、JA **`0/14 → 14/14`** 满贯）。
- **持续公测收集项**：Windows 10 x64 未打包便携实机、60 秒对局 CPU/FPS 基准与 8 小时连续挂机句柄曲线、混合 DPI 多屏与真实中文 IME 候选窗边界、设备间剪贴板云同步及登录自启。

---

## 从源码构建与审计

在 Windows x64 安装 **.NET 10 SDK** 后，于仓库根目录执行：

```powershell
# 1. Release 构建与全量测试
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# 2. 生成便携包（自动生成 release-manifest.json 并运行安全审计）
.\scripts\publish-portable.ps1                                                         # 默认框架依赖包 (6.91 MiB)
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained  # 自包含包 (79.41 MiB)

# 3. 独立复核发布包与 15 项负向安全夹具
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip -ExpectedManifestPath .\dist\OWTranslator-win-x64\release-manifest.json
.\scripts\test-release-audit.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -SelfContainedReleaseDir .\dist\OWTranslator-win-x64-self-contained

# 4. 在 Windows 桌面运行模拟调度、Worker 冒烟和标注回放；标注未达标时返回 1
$smoke = '.\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.exe'
$app = '.\dist\OWTranslator-win-x64\OwTranslator.App.exe'
& $smoke --patrol-replay $app
& $smoke $app
& $smoke --labeled-replay $app
```

更新检查使用程序集中的 `GitHubReleaseTag` 元数据识别已安装版本。现有 Beta 发布使用 `v0.3.2` 一类纯数字标签，因此默认从 `Version` 去掉预发布后缀并添加 `v`。若改用 `v0.4.0-beta.1` 一类标签，构建或发布时需传入匹配的 `-p:GitHubReleaseTag=v0.4.0-beta.1`，避免同版本误提醒。实现与本次验证范围见 [更新检查验证](docs/superpowers/verification/2026-12-17-update-check.md)。

- **设计规格**：[docs/superpowers/specs/2026-12-10-ow-translator-design.md](docs/superpowers/specs/2026-12-10-ow-translator-design.md)
- **基线记录**：[Win11 验收记录](docs/superpowers/verification/2026-12-10-win11-verification.md) · [2026-12-13 修复验收报告](docs/superpowers/verification/2026-12-13-ow-translator-fix-verification.md)
- **开源协议**：本项目源代码采用 **MIT License** 开源，详见 [LICENSE](LICENSE)。
