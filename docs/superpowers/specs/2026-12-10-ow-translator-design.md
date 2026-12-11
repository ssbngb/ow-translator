# OW Translator 实施规格书（Implementation Spec）

- **状态**：Approved（v20 精简实施版）｜**日期**：2026-12-10｜**协议**：MIT
- **技术栈**：C# / **.NET 10 LTS** WPF（`net10.0-windows10.0.19041.0`，`<SupportedOSPlatformVersion>10.0.19041.0</SupportedOSPlatformVersion>`，Per-Monitor V2 DPI）
- **定位**：《守望先锋 2》国际服零入侵伴随式实时聊天翻译工具（中/英/韩/日双向；无边框窗口/窗口化；标准 SDR，v1 不含独占全屏、HDR 映射、自动模拟按键发送、STT/TTS）。

---

## 1. 平台边界与红线约束

### 平台支持矩阵（截至 2026-12-10）
| 层级 | 范围 | 说明 |
|---|---|---|
| **A. 官方支持期** | `.NET 10 LTS`（至 2028-11）；Win11 25H2+（全版 x64）、Win11 24H2 Ent/Edu（至 2027-10-12）、Win11 Ent LTSC 2024（至 2029-10-09）、Win11 IoT Ent LTSC 2024（至 2034-10-10）、Win10 Ent LTSC 2021（至 2027-01-13）、Win10 IoT LTSC 2021（至 2032-01-13） | 微软 OS 与运行时双重官方支持 |
| **B. v1 发布门槛** | 1) Win11 x64（OneOCR + Windows OCR 双后端实测）；2) 目标 Win10 x64（未打包便携 exe 下 `Windows.Media.Ocr` 实测） | Win10 未完成实机便携版验收前，发布说明不得宣称“已验证 Win10 支持” |
| **C. 社区 Best-Effort** | 其余 Build 19041+ x64（含已 EOL 的 Win10 2004–22H2 及 Win11 21H2–23H2 / 24H2 Home & Pro） | 同 API 目标集，不承诺官方支持 |

### 不可违背红线（Hard Redlines）
1. **零反作弊风险**：严禁 DLL 注入、内存读取、DirectX Hook、向游戏模拟键鼠输入。仅使用 `BitBlt`、外部透明置顶窗（`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOPMOST`）、只读窗口元数据（`GetForegroundWindow`/`GetClientRect`/`ClientToScreen`/`IsIconic`/`GetWindow`）与系统剪贴板。
2. **零遮挡 / 零改名**：悬浮窗与 `CaptureRect` 严格零重叠，锁定态鼠标穿透；保留玩家原始可见名绝不翻译（未知发送者不伪造名称）。
3. **分发合规**：**严禁将从 Windows 截图工具提取的 `oneocr.dll`、`oneocr.onemodel`、`onnxruntime.dll` 及任何 API Key 提交到 Git 或打包进任何 Release 压缩包**（由发布脚本强制校验）。
4. **隐私与日志脱敏**：截图、OCR 图像、坐标与结构化发送者字段 `[SenderName]:` 永不离机；远端仅发送剥离结构化前缀后的正文（UI 明示：自由正文中提及的人名如 `heal Kim99` 属正文一部分会随文本外发）或回话条输入文本。API Key 存 `%AppData%\OWTranslator\config.json` 并经 Windows DPAPI（`ProtectedData`）加密；日志脱敏全部 Key 且**严禁记录含待译正文的完整 URL/QueryString**（仅记 `Host + Path + StatusCode + LatencyMs`）。

---

## 2. 并发策略门控与网络安全（`PolicyGate`）

- **写锁变更**：凡影响外发接收方或传输路径的变更（`TranslationMode`、`AllowAiFallback`、Google 开关、`ApiBaseUrl`/`Model`/`ApiKey`/`ProxyConfig`），必须在 **`PolicyGate` 写锁内**原子执行：① 递增 `PolicyGeneration`；② 替换策略快照与新 `ActivePolicyCts` 并取出 `oldPolicyCts`；③ **释放写锁后再在锁外调用 `oldPolicyCts.Cancel()`**（防止同步取消回调重入死锁）。
- **读锁派发**：每次远端 HTTP 请求（含 L2 翻译、Bing 网页会话获取/刷新、AI 降级重试、「测试连通性」）必须在 **`PolicyGate` 读锁内**完成三步：① 校验 `request.PolicyGeneration == current.PolicyGeneration`、`request.TimelineEpoch == currentTimelineEpoch`（对局翻译任务）及目标主机在当前允许集合内；② 链接请求 CT 至 `current.ActivePolicyCts.Token`；③ **在读锁内调用 `sendTask = client.SendAsync(..., linkedCt)`**，立即释放读锁并在锁外 `await sendTask`。校验失败直接中止；已入传输层请求靠 `oldPolicyCts.Cancel()` 尽力取消，过期返回一律丢弃。
- **传输硬规则**：
  - 自定义 `ApiBaseUrl` 强制 `https://`；仅放行 `http://localhost` / `http://127.0.0.1` / `http://[::1]`（UI 明示）且**强制 `UseProxy = false`**（绕过系统代理与自定义 HTTP/SOCKS5 代理）；
  - 全局 `AllowAutoRedirect = false`（防跨源泄露凭据/正文）；
  - 「测试连通性」严格仅探测当前单一主服务（绝不触发降级链），离线模式禁用。

---

## 3. 核心流水线、双代际隔离与时序契约（`OwTranslator.Core`）

### 3.1 双代际计数器
| 代际 | 触发事件 | 行为 |
|---|---|---|
| **`CaptureGeneration`**（作废在途，保留历史） | `F8` 暂停、Alt-Tab（`ExternalForeground`）、短暂弹窗遮挡、`ReplyBar` 与选区相交、取消校准 | 取消在途 OCR 与待确认 `MultiFrameConsensus` 候选；**保留 40 条已提交 Timeline**，恢复后屏幕上旧消息对齐旧 `Seq` 绝不重译 |
| **`TimelineEpoch`**（重置历史与任务） | 选区坐标变更、手动清历史、`Overwatch.exe` PID 变更、切换游戏/演示模式 | 同步递增 `CaptureGeneration` + 取消 `ActiveEpochCts`（中止旧 Epoch 全部排队/在途翻译）+ 清空 Timeline 与悬浮窗 |

> 所有 `CaptureFrame`、`ConsensusCandidate`、`TranslationJob` 携带 `(CaptureGeneration, TimelineEpoch)`，在**候选提交进入 Timeline 前**与**远端派发前**强制校验 `TimelineEpoch == currentTimelineEpoch`。

### 3.2 端到端管线
1. **抓屏前硬门禁（最高优先级，不可被待确认候选绕过）**：
   `Paused || Calibrating || InvalidRect || ReplyBarIntersectsCaptureRect || (!DemoMode && (ForegroundState == ExternalForeground || GameMinimized || ForeignWindowOccludesCaptureRect))`
   命中即递增 `CaptureGeneration` 并跳过抓屏（`ReplyBarIntersectsCaptureRect` 对演示模式同样生效）。
2. **自适应调度器（Per-Engine Single-Flight）**：
   - 若当前活跃 `IOcrEngine` 实例在途或处于 `OcrEngineStalled` / `OcrUnavailable`，本轮跳过（切至另一独立引擎实例可恢复巡检）。
   - **状态 1（画面静态）**：像素签名无变化且无待确认候选 → 跳过 OCR；有待确认候选且门禁放行 → 安排 250ms 确认帧 OCR。
   - **状态 2（3D 动态空闲）**：每 150ms 亮文字带启发式（`< 0.2ms`），命中切状态 3；每 750ms 低频盲检 OCR。
   - **状态 3（活跃突发 4s）**：每 250ms OCR；4s 无变化回落状态 2。
3. **前后双检抓屏（`IScreenCapturer`）**：
   - **游戏模式**：选区相对 `Overwatch.exe` 客户区物理像素偏移保存，随窗口拖动。最小化期间停止抓屏，同尺寸还原后自动续跑。客户区分辨率变化、`WM_DISPLAYCHANGE` 或选区越界时暂停并提示重校准。桌面暂不可用时按原抓屏门禁低频重试。
   - **抓前 + 抓后双检**：`BitBlt` 前后均校验前台合法、未最小化、客户区未变、且 `GetWindow` 向上遍历 `Overwatch.exe` 之上的可见非透明顶层窗（仅排除不重叠的 `TranslationOverlayWindow`；`ReplyBarWindow` 相交视为遮挡）无覆盖 `CaptureRect`。抓前失败跳过，抓后变化丢帧。*(显式边界：桌面 `BitBlt` 无法与 DWM 绝对原子互斥，非内核级采集。)*
   - **尺寸护栏**：校准校验 `Width <= MaxImageDimension && Height <= MaxImageDimension` 且 `Stride * Height <= 16 MB (16,777,216 B)`。
   - **帧不变量**：Top-Down 32-bit `BGRA8888`，`Stride >= Width * 4`，**强制写入 `A = 255`**，记录单调时钟 `long CapturedAt`。
4. **本地 OCR（`IOcrEngine`）**：接收未放大原图帧，输出按 `(Top, Left)` 排序、已归一化回原图物理像素的 `RectD` 行列表（详 §4）。
5. **频道采样与折行合并（`ChannelColorSampler` + `LineMerger`）**：
   - `verticalGap = current.Top - prev.Bottom`；`WrapLineGapThreshold = Math.Round(avgH * 0.45, 4)`；
   - **同色紧邻前驱** := 存在前驱 && 同频道色（`Unknown` 仅匹配 `Unknown`）&& `verticalGap <= WrapLineGapThreshold`；
   - 与 `OwChatParser` 共用 **`ChatLinePrefixRecognizer`**，统一识别 4 类**强边界（始终独立，绝不并入前驱）**：① 合法玩家前缀（`[Name]: `、`[Name]：`、`[Name: `、`(Name]: `、`[Name): `、`(Name): `）；② 语音轮盘前缀 `[玩家名] (已知OW英雄名): `；③ 系统前缀 `[System]:`/`[系统]:` 及完整系统事件模板行；④ 强残留分隔符 `^\s*[\]\)]\s*[:：]\s*\S`；
   - **弱边界**（裸冒号 `^\s*[:：]\s+\S`）与**普通无前缀行**：有同色紧邻前驱则合并到前驱，无则保留独立行。
6. **完备优先级过滤表（`OwChatParser` + `SystemMessageFilter`）**：

| 优先级 | 行形态与条件 | `EnableSystemFilter = ON`（默认） | `EnableSystemFilter = OFF` |
|---|---|---|---|
| **1** | 语音轮盘：`[玩家名] (已知OW英雄名): <短语>` | **DROP** | **KEEP**（`SenderName="玩家名 (英雄名)"`, `Body=短语` → 按第 3 步校验频道开关 → 第 7 步） |
| **2** | `[System]:`/`[系统]:` 或无玩家前缀且命中完整系统事件模板（简/繁/英/韩/日切换英雄、进出房间/语音等；如 `^.+?(切换为了\|更换了英雄\|switched to\|changed hero\|영웅을 변경\|に変更しました)\s+.+`） | **DROP**（带合法玩家前缀的 `[Kim]: I switched to Ana` 不进本行） | **KEEP**（`SenderName = null`，有系统前缀取冒号后正文，无前缀取整行，绕过自译抑制 → 第 7 步） |
| **3** | 完整玩家前缀（`SenderName != null`，含第 1 步转入） | `Team/All/Group/Whisper` 开关 OFF → **DROP**；开关 ON 或 `Unknown`/`SystemAlert` → **KEEP** | 同左 |
| **4** | 强残留分隔符 `^\s*[\]\)]\s*[:：]\s*\S`（`SenderName = null`） | 已关闭玩家频道 / `SystemAlert` / 无有效外语 → **DROP**；开启玩家频道或 `Unknown` 且含有效外语 → **KEEP** | 同左（`SystemAlert` 含有效外语亦 KEEP） |
| **5** | 无同色紧邻前驱的裸冒号行 `^\s*[:：]\s+\S`（`SenderName = null`） | 开启玩家频道或 `Unknown` 且含有效外语（排除 `SystemAlert`）→ **KEEP**；其余 → **DROP** | 同左 |
| **6** | 无前缀且无同色紧邻前驱的独立行 | 仅高置信度开启玩家频道 + 有效外语 → **KEEP**；其余 → **DROP** | 同左 |
| **7** | 全部 KEEP 行的正文语言筛选 | 纯简/繁中、纯数字符号、或中文主体+常见短黑话 → **`SkippedLocal`**；含实质英/韩/日正文 → 入 Timeline | 同左 |

   *(注：OCR 裁掉轮盘 `(英雄名)` 时按第 3 步放行以防误杀玩家手打句。)*

7. **Timeline 对齐与多帧共识（`TimelineAligner` + `MultiFrameConsensus`）**：
   - 提交前复核 `frame.TimelineEpoch == currentTimelineEpoch`；权威 Timeline 保留最近 40 条已提交 `Seq`；
   - 后缀对齐 + 连续同句计数（multiplicity）；无重叠整屏跳变自顶向下追加新候选；
   - 候选继承首个证据帧单调时间戳 **`FirstObservedAt = firstEvidenceFrame.CapturedAt`**；连续 2 帧一致（或 Jamo/编辑距离达阈值）提交；450ms 截止若确认帧仍在途，等该单次返回后判定（仍可见提交，消失丢弃）。
8. **保守自我回声抑制（`SelfEchoFilter` — 仅在 Timeline 提交新 `Seq` 后执行一次）**：
   - 旧 `Seq` 永不再入；命中抑制的新 `Seq` 持久记为 `SuppressedSelfEcho` 直到滑出 Timeline（防跨帧重入队）。
   - **严格时钟**：仅当 `Candidate.FirstObservedAt >= RecentReply.CopiedAt` 且差值 `<= 10.0s` 时允许匹配（同一单调时钟；复制前极短瞬间上屏但复制后首次采到属已知观测边界）。
   - **跳过规则**：`SenderName` 为空/`null`、未配置「我的游戏内显示名称」、关闭自译屏蔽、或主播模式匿名名不匹配 → **跳过抑制一律保留**。
   - **双重联合条件**（配置 `Name#1234` 自动去 `#` 后缀）：(1) 非空 `SenderName` 去首尾空白与括号后与配置名完整精确匹配（`OrdinalIgnoreCase`，禁模糊/前缀）；(2) 正文经固定四步规范化（`Unicode NFKC` → `Trim` → 连续空白折为单 ASCII 空格 → `OrdinalIgnoreCase`，禁去标点/近似）后，按 FIFO 命中近期已成功复制队列（最多 5 条、规范化长度 `>= 4`、满足 10s 时钟窗）最早未消耗条目 → 消耗并标 `SuppressedSelfEcho`。
   - **显式取舍**：长度 `< 4` 短句（如 `힐좀`/`gg`/`c9`）不抑制；同名不同标签或主播匿名名恰撞配置名且 10s 内同句属已知极端碰撞例外。
   - **候选绑定提示**：未配置显示名 + 新 `Seq` 具**非空 `SenderName`** + 满足 10s 窗与长度 `>= 4` 规范化正文匹配 → 不丢弃消息，不覆盖回话自动目标语，在仪表盘提示一键绑定。
9. **分层翻译与独立截止（`HybridTranslator` + `PipelineCoordinator`）**：
   - 有界队列 `maxQueue = 16`（队满淘汰最旧未翻项标 `DroppedBackpressure`），并发 `maxConcurrency = 3`；
   - **独立过期截止 `MaxMessageAge = 4.0s`**（自 `FirstObservedAt` 起算）：创建任务即绑定 `FirstObservedAt + 4.0s` 定时 CTS（链接 `ActiveEpochCts`），排队或远端在途到点均转 `Expired`；出队校验 `TimelineEpoch` 且 `remaining > 0.3s` 才派发；
   - **L0**：本地 OW 术语直译（`< 1ms`）；**离线模式严格止步 L0**。
   - **L1**：会话级 LRU 缓存，键 `(Direction, SourceLang, PrimarySourceLang, TargetLang, ActualServingProviderId, ModelOrEndpoint, EffectiveThinking, GlossaryVersionHash, NormalizedText)`。AI 提供商身份包含实际是否发送禁用 thinking 的参数。AI 降级至 Bing 的结果只记在 `EdgeFree` 下。词典热修改立即变更 `GlossaryVersionHash`。
   - **L2**：总预算 `Min(3.0s, remaining)`，经 `PolicyGate` 读锁派发：
     - 免费链（每个请求生成独立占位符前缀，保护句内含义明确的内置术语和显式勾选句内保护的自定义词条；占位符破损时在当前通道剩余预算内用原文重试一次，空译文算失败）：Bing 网页翻译（保留提供方 ID `EdgeFree`，`https://cn.bing.com:443` 同源 GET `/translator` 与表单 POST `/ttranslatev3` 共用 `2.2s`，受整链剩余预算限制）→ MyMemory（`1.2s`，`UTF-8 <= 500B`、显式 `langpair={src}|{dst}`、429 / `MYMEMORY WARNING` 触发熔断）→ Google Web（仅配代理或显式启用，`1.2s`）。统一熔断：网络/超时/429/5xx/配额/空译文连败 3 次冷却 60s。若 429/5xx 给出有效 Retry-After，则立即冷却至少 60s；期满只允许一个半开探测，主动取消不计失败。
     - Bing 会话按策略代际和页面 TTL 在内存中复用。保持全局 `UseCookies=false`，仅在固定同源 POST 附上适用 Cookie。遇重定向、验证码、字段缺失或空译文即判失败。占位符损坏时只允许上述一次原文重试。401/403 最多刷新一次，200 响应含验证码视为失败。会话锁内已经排队的请求共享最近一次获取失败。诊断记录仅含 `Host / Path / StatusCode / LatencyMs`，提供方与传输结果枚举仅供内存健康面板路由。
     - AI 引擎：DeepSeek 预设 `ApiBaseUrl = "https://api.deepseek.com"`（自动拼 `/v1/chat/completions`，兼容已含完整路径）、模型 `deepseek-flash`、默认发送 `"thinking": { "type": "disabled" }`（非 DeepSeek 服务默认关）；AI 主请求限时 `Min(2.2s, 预算)`，失败且允许降级时免费链仅用扣除已耗时后的余额。
10. **非阻塞有序回填（`TranslationOverlayWindow`）**：
    - 每次插入/更新后可见列表严格 `visible[i].Seq < visible[i+1].Seq`（`outOfOrder = 0`）；
    - 最多保留 `MaxVisibleLines`（默认 5）条最高 `Seq` 已译消息：允许 `Seq 2` 先展示，随后 `Seq 1` 在 4.0s 内完成且可见未满（或 `Seq 1 > 最旧可见 Seq`）时按 `Seq` 插入上方；已有 5 条更新 `Seq` 时，晚到更旧 `Seq` 直接忽略**绝不挤掉新消息**；
    - 任意非译文终态（`SkippedLocal`/`SuppressedSelfEcho`/`Failed`/`Cancelled`/`Expired`/`DroppedBackpressure`）绝不阻塞后续 `Seq`；超 4.0s 或 `TimelineEpoch`/`PolicyGeneration` 过期回调一律丢弃。

---

## 4. 双原生本地 OCR 契约（`OwTranslator.Ocr`）

### 4.1 几何与坐标归一化
- `IOcrEngine.RecognizeAsync` 恒接收原图帧，内部 `Bilinear` 缩放，`scaled = (int)Math.Round(orig * s, MidpointRounding.AwayFromZero)`；
- `RectD(Left, Top, Right, Bottom)` 为双精度半开区间 `[Left, Right) × [Top, Bottom)`，禁止提前取整；逆向换算 `scaleX = scaledW / (double)origW`、`scaleY = scaledH / (double)origH`，裁剪为与 `[0, origW) × [0, origH)` 求交；
- `ChannelColorSampler` 离散像素范围 `[Floor(Left), Ceiling(Right)) × [Floor(Top), Ceiling(Bottom))` 并忽略 Alpha。

### 4.2 OneOCR 常驻隔离工作进程（`OneOcrWorkerClient` / `OneOcrWorkerHost`）
- **隔离与联动**：子进程 `OwTranslator.App.exe --oneocr-worker` 绑定 Win32 Job Object（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）；Worker 端负责四点框转轴对齐框并唯一执行原图 `RectD` 归一化。
- **管道协议（`PipeOptions.CurrentUserOnly`）**：
  - 请求头（32B 小端）：`Magic("OWOC",4B)` + `Version(1,2B)` + `Flags(2B)` + `RequestId(uint32,4B)` + `OrigW(4B)` + `OrigH(4B)` + `Stride(4B)` + `ScaleOverride(float32,4B;0=Auto)` + `PayloadLen(4B, == Stride*OrigH && <= 16MB)` + 含填充行像素；
  - 响应帧：`RequestId(uint32,4B)` + `StatusCode(4B)` + `JsonLen(4B, <= 2MB)` + `UTF-8 JSON`；
  - **半帧取消与卡死看门狗**：写/读中途主动取消不计故障，立即关闭销毁当前管道；Worker 见 EOF 丢弃半帧/旧结果回到监听；客户端尝试 **500ms** 内重建新管道，失败时关闭 Job 回收 Worker。连续两次必须强制回收且其间无成功帧时，会话内降级至 WinOCR。普通取消重连成功免计数；此重启额度耗尽不写入不兼容指纹。完好管道上 `RequestId` 不匹配的完整迟到响应直接丢弃。
- **运行时来源与版本化缓存**：手动目录 `runtimes/oneocr/` 最优先；否则经 `PackageManager`（失败回退目录扫描）定位 `Microsoft.ScreenSketch`，提取至不可变目录 `%LocalAppData%\OWTranslator\oneocr\versions\<PackageVersion>-<ShortHash>\`（先写临时目录再重命名），原子替换清单 `active-manifest.json`（`File.Move(tmp, active, overwrite: true)`）；组合 SHA-256 指纹覆盖 `oneocr.dll + oneocr.onemodel + onnxruntime.dll`。
- **故障状态机**：每次启动的查找、哈希、复制和握手共用 **5.0s**，单帧超时 **1.5s**。启动 ABI 缺失/原生崩溃写 `incompatible.json`；首次启动超时重试 1 次，连 2 次会话级降级；运行期单次故障丢帧强杀重启（5.0s 截止），重启首帧成功清零计数；任意含崩溃二次故障写 `incompatible.json`，纯两次超时仅会话级降级。强制 OneOCR 或 WinOCR 不可用时进 `OcrUnavailable`。

### 4.3 `Windows.Media.Ocr` 原生兜底（`WindowsMediaOcrEngine`）
- 缩放先按 `OcrEngine.MaxImageDimension` 钳制 `effectiveScale`；`OcrLine.BBox` = 同一行所有有效 `OcrWord.BoundingRect` 回映求交后的并集（无有效单词行丢弃）。
- **多语顺序聚类**：按配置优先级 `L0, L1, L2` 依次识别（无可用包 → `OcrUnavailable`）；`L0` 初始化行簇，后续 `Lk` 按行高降序贪心 1 对 1 匹配（`Y-IoU >= 0.5`，平局取最大 `Y-IoU` → 最小 `|TopA - TopB|` → 最小簇索引），未匹配新建行簇。评分覆盖 Hangul、假名、CJK 汉字（不误扣 `タンク差`/`回復`）、拉丁词与合法前缀；平局按 `L0 > L1 > L2` → 更长非空文本决胜。
- **严禁重叠调用的卡死护栏**：单帧 **2.0s** 超时 → `IAsyncOperation.Cancel()` + **500ms 宽限期**；若真实退出则释放槽位丢帧继续，若忽略取消不返回则**绝不释放槽位**，直接转 `OcrEngineStalled` 并在仪表盘提示切换 OneOCR 或重启。

---

## 5. GUI、悬浮窗与安全回话条规格（`OwTranslator.App`）

- **译文悬浮窗**：`[原始玩家名] 译文`（3px 频道色条：队伍 `#38BDF8`、全局 `#F97316`、小队 `#4ADE80`、私聊 `#F472B6`；未知发送者仅色条 + 译文）。`Gap = 8 DIPs`，`MinOverlayHeight = 48 DIPs`，严格限定在 `CaptureRect` 中心所在屏 `WorkArea`（支持多屏混合 DPI/负坐标）：首选侧不足 48 DIPs 自动翻侧，两侧均不足则钳制 `MaxHeight` 绝不侵入 `CaptureRect`；四侧均不足 48 DIPs 则暂停悬浮窗并提示重校准。空闲可配秒数淡出（默认 12s，0 常驻）。
- **回话条（`ReplyBarWindow`）**：
  - 前台状态机：`GameForeground` / `ReplyBarForeground` / `ExternalForeground`。`F6` 呼出记录 `previousHwnd`（优先放远离 `CaptureRect` 外缘，其次侧方 `WorkArea`；极端相交时触发遮挡门禁暂停抓屏）。
  - 每次打开/提交递增 `replySessionId` + 独立 CTS；翻译中按 `Esc`/外部切屏/新提交立即取消；未提交草稿或剪贴板失败重试文本在外部切屏时隐藏窗口并保留于内存草稿槽；仅剪贴板写入成功才入近期复制队列（记 `CopiedAt`），显示「已复制」**1.0s** 后收起；收起时仅当仍持有前台焦点且 `previousHwnd` 有效才尽力 `SetForegroundWindow`。
- **主控窗（暗色主题，关闭最小化托盘，4 标签页）**：
  1. **仪表盘**：启停、OCR 状态（含 `OcrEngineStalled`/`OcrUnavailable` 恢复指引）、翻译状态、框选选区、上方/下方切换、前台/演示模式开关（演示+远端常驻外发警示徽章）、候选显示名一键绑定、本地沙盒试译框；
  2. **翻译与网络**：免费 / AI / 仅本地词典三模式、外发清单（含自由正文人名与 MyMemory 5,000 字/天提示）、DeepSeek/OpenAI/自定义配置、关闭思考开关、测试连通性、AI 降级开关、代理（直连默认/系统/HTTP/SOCKS5）；
  3. **悬浮窗、热键与过滤**：位置/间距/最大条数/字号/透明度/淡出、`F6–F9` 热键、4 玩家频道开关、系统消息过滤开关、自译抑制开关与「我的游戏内显示名称」；
  4. **词典与 OCR**：OW 术语表增删改查热更新、OCR 引擎模式（自动/强制 OneOCR/强制 Windows OCR）、重新检测 OneOCR、WinOCR 语言包状态/优先级排序/安装引导。

---

## 6. 仓库目录规划

```text
OVERWATCH-TRANSLATOR/
├── .gitignore                   # 严格排除 bin/obj/config/keys/oneocr* & onnxruntime*
├── LICENSE                      # MIT
├── README.md                    # 双语说明、三层平台矩阵、Win10/11 OCR 指南、隐私与反作弊声明
├── docs/superpowers/specs/      # 实施规格书
├── scripts/                     # 便携发布与零违规二进制审计脚本
├── src/
│   ├── OwTranslator.Core/       # Models/, Pipeline/, Parsing/, Translation/, Storage/, Resources/ow-glossary.json
│   ├── OwTranslator.Ocr/        # Capture, Preprocessor, BBoxNormalizer, ColorSampler, Heuristic, OneOCR Worker/Client/Protocol, WinOCR, RuntimeManager
│   └── OwTranslator.App/        # WPF UI, --oneocr-worker 入口, Tray, Calibration, Overlay, ReplyBar, Hotkeys, WindowMonitor
├── tests/
│   └── OwTranslator.Core.Tests/ # xUnit 单测与离线回归套件
└── OwTranslator.sln
```

---

## 7. 验收门槛（Verification Checklist）

### 自动化单测（100% 通过）
- **几何与预处理**：`501×251 -> 752×377` 缩放与 Stride、`A=0` 帧处理、`RectD` 求交裁剪、`ChannelColorSampler` 离散取整、`gap = 8.0 / 9.0 / 10.0 px` 边界、跨倍率 `1.0x/1.5x/2.0x` BBox 误差 `<= 1.0px`。
- **解析与过滤**：共享前缀（系统事件与轮盘不被 `LineMerger` 吞并）、`EnableSystemFilter = ON/OFF` 全部 7 行分支（含 `[Kim]: I switched to Ana`、`[Kim] (Ana): I need healing`、`[System]: ...`、玩家前缀采成 `SystemAlert` 仍保留、强残留/裸冒号/无前缀边界）。
- **Timeline / 共识 / 代际**：健康回放集 `missing=0, duplicates=0, outOfOrder=0`；晚到旧 `Seq` 不挤掉已满槽位更新消息；`CaptureGeneration`（F8/Alt-Tab/弹窗恢复 `duplicates=0`）；`TimelineEpoch`（清历史时在途确认帧不提交、改选区时排队旧消息取消不外发）；演示模式下回话条相交同样暂停。
- **自译回声**：非碰撞集 `falseDropTeammate=0`；`1.000s` 采旧帧 → `1.050s` 复制 → `1.100s` 返回不误消耗；旧留屏不消耗；新回声持久抑制；后续新同句正常翻；双次复制 FIFO；剪贴板重试；`SenderName=null` 不触发绑定；同名不同标签（OCR 仅 `Name`）、相似 ID、主播匿名名、NFKC 等价 vs `!/?`、`<4` 字符不抑制及两类已知碰撞行为。
- **翻译与 PolicyGate**：读锁内 `SendAsync` + 锁外 `Cancel`；回环绕过代理；禁止重定向；独立 `4.0s` 过期；AI 降级缓存按提供方隔离；词典热失效；占位符破损后的原文重试与总预算；MyMemory 500B/配额熔断；日志零明文 URL/Key。
- **OCR 恢复与隔离**：管道半请求/半响应重连、主动取消后卡死 500ms 看门狗关闭 Job，两次实际强制回收触发会话降级、迟到响应丢弃、全部混合故障转换与 `OcrUnavailable`、模拟忽略取消的 WinOCR 零重叠并发并进入 `OcrEngineStalled` + 切 OneOCR 恢复。

### 实机与发布门槛（待实测签收）
- **性能与延迟**（固定 Win11 6–8 核基线、60s 增量 CPU 含主进程+Worker）：非游戏/暂停/静态 CPU `< 0.5%`；动态空闲 CPU `<= 2.5%`；OW2 平均 FPS 与 1% Low 波动 `< 2%`；内存 WinOCR ~60–110MB / OneOCR 合计 ~175–250MB；IPC P95 `<= 2ms`；不变量 `FirstObservedAt -> 终态/接纳 <= 4.0s`；L0/L1（空闲基线自 `t0`）启发式 OneOCR `<= 550ms` / WinOCR `<= 700ms`；L2 OneOCR P50 `<= 1.6s` / P95 `<= 2.6s`；恢复里程碑（门禁放行）`t_fault <= 1.5s`, `t_ready <= 6.5s`, `t_next_sent <= 6.75s`, `t_next_returned <= 8.25s`, `t_fallback_ready <= 8.5s`。
- **双后端标注回放（>= 50 条）**：OneOCR（BBox P95 `<= 1.5px`、漏/拆行 `<= 2%`、频道 `>= 98%`、最终解析 `>= 95%`）；WinOCR（`<= 2.0px` / `<= 5%` / `>= 96%` / `>= 90%`，含 `タンク差`/`回復`/中日汉字/韩英混排）。
- **实机合规**：Win11 `--oneocr-worker` 冒烟 + Job Object 强杀 + 版本化缓存 + 故障注入；**目标 Win10 便携 exe 下 `Windows.Media.Ocr` 实机通过**；窗口拖拽/多屏负坐标/`F6/Esc/外切` 焦点与草稿；DeepSeek `deepseek-flash` 与免代理免费链实测；发布审计脚本确认源码与便携压缩包零 `oneocr*`/`onnxruntime*` 文件。
