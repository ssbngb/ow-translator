# OW Translator 实施规格书（Implementation Spec）

- **状态**：Approved（v20 精简实施版）｜**日期**：2026-12-10｜**协议**：MIT
- **技术栈**：C# / **.NET 10 LTS** WPF（`net10.0-windows10.0.19041.0`，`<SupportedOSPlatformVersion>10.0.19041.0</SupportedOSPlatformVersion>`，Per-Monitor V2 DPI）
- **定位**：《守望先锋 2》国际服零入侵伴随式实时聊天翻译工具（中/英/韩/日双向；无边框窗口/窗口化；标准 SDR，v1 不含独占全屏、HDR 映射、自动模拟按键发送、STT/TTS）。

---

游戏模式的 KEEP 仅表示可在本机对齐。翻译调度独立检查 MayTranslateRemotely，残留、歧义、轮盘、系统消息无权发送。MayUseAsContext 仅允许确定玩家频道的完整、无歧义正文，另外受时间、长度、过滤和回声规则约束。远端必须用 HTTPS，仅显式 localhost、127.0.0.1、[::1] 可使用 HTTP 并绕过代理。

启动查找或复制超时后，先等待旧启动任务清理，最多额外等待一个启动周期。仍阻塞则提前降级，不并发拉起第二个进程。单帧完整拒绝与连接故障分开计数，连续第 3 帧起退避，连续 8 帧拒绝后停用，不作 ABI 标记。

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

- **写锁变更**：外发目标、翻译模式、降级、代理、AI 超时、有效思考配置或上下文策略有变更时，`PolicyGate` 在写锁内递增 `PolicyGeneration`、替换策略快照与 `ActivePolicyCts`，再于锁外取消旧代际。启用 AI 上下文时，过滤设置变更也使旧代际失效。上下文随策略变更与 `TimelineEpoch` 重置清空。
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
| **`CaptureGeneration`**（作废在途，保留历史） | `F7` 暂停、Alt-Tab（`ExternalForeground`）、短暂弹窗遮挡、`ReplyBar` 与选区相交、取消校准 | 取消在途 OCR 与待确认 `MultiFrameConsensus` 候选；**保留 40 条已提交 Timeline**，恢复后屏幕上旧消息对齐旧 `Seq` 绝不重译 |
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
   - **游戏模式**：选区按 `ClientWidth x ClientHeight` 保存，坐标是相对游戏客户区的物理像素。旧版单锚点加载时迁入尺寸表。窗口移动、显示器变化或最小化还原后，当前尺寸有合法锚点时自动复用，未命中或越界时暂停并提示重新框选。桌面暂不可用时按原抓屏门禁低频重试。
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
| **4** | 强残留，发送者为空 | 仅保留开启的玩家频道或 Unknown 中有有效外语的右方括号残留 | 另允许右圆括号与 SystemAlert 的有效外语残留，仍受频道开关约束 |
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
   - **显式取舍**：绑定显示名后，正文至少含两个非空白字符和一个字母才可匹配。`gg`、`c9` 继续保留；同名不同标签或主播匿名名恰撞配置名且 10s 内同句属已知极端碰撞例外。
   - **候选绑定提示**：未配置显示名 + 新 `Seq` 具**非空 `SenderName`** + 满足 10s 窗与长度 `>= 4` 规范化正文匹配 → 保留消息和回话自动目标语，在仪表盘提示一键绑定，并排除该消息作为后续 AI 上下文。
9. **分层翻译与独立截止（`HybridTranslator` + `PipelineCoordinator`）**：
   - 有界队列 `maxQueue = 16`（队满淘汰最旧未翻项标 `DroppedBackpressure`），并发 `maxConcurrency = 3`；
   - **独立过期截止**从 `FirstObservedAt` 起算。免费及离线为 4.0s。AI 使用 4.0s 和「AI 超时 + 已启用的免费链 3.0s + 管线 1.0s」中的较大值。排队和在途处理共用该截止，且仅在剩余超过 0.3s 时出队派发。
   - **L0**：本地 OW 术语直译（`< 1ms`）；**离线模式严格止步 L0**。
   - **L1**：会话级 LRU 缓存，键 `(Direction, SourceLang, PrimarySourceLang, TargetLang, ActualServingProviderId, ModelOrEndpoint, EffectiveThinking, GlossaryVersionHash, NormalizedText)`。携带上下文的 AI 结果跳过读取和写入。AI 降级至 Bing 的结果只记在 `EdgeFree` 下。词典热修改立即变更 `GlossaryVersionHash`。
   - **L2**：免费链上限 3.0s。AI 在配置的 AI 超时之外可为可选降级保留最多 3.0s，两者都受调用方剩余截止时间限制，并经 `PolicyGate` 读锁派发。
     - 免费链（每个请求生成独立占位符前缀，保护句内含义明确的内置术语和显式勾选句内保护的自定义词条；占位符破损时在当前通道剩余预算内用原文重试一次，空译文算失败）：Bing 网页翻译（保留提供方 ID `EdgeFree`，`https://cn.bing.com:443` 同源 GET `/translator` 与表单 POST `/ttranslatev3` 共用 `2.2s`，受整链剩余预算限制）→ MyMemory（`1.2s`，`UTF-8 <= 500B`、显式 `langpair={src}|{dst}`、429 / `MYMEMORY WARNING` 触发熔断）→ Google Web（仅配代理或显式启用，`1.2s`）。统一熔断：网络/超时/429/5xx/配额/空译文连败 3 次冷却 60s。若 429/5xx 给出有效 Retry-After，则立即冷却至少 60s；期满只允许一个半开探测，主动取消不计失败。
     - Bing 会话按策略代际和页面 TTL 在内存中复用。保持全局 `UseCookies=false`，仅在固定同源 POST 附上适用 Cookie。遇重定向、验证码、字段缺失或空译文即判失败。占位符损坏时只允许上述一次原文重试。401/403 最多刷新一次，200 响应含验证码视为失败。会话锁内已经排队的请求共享最近一次获取失败。诊断记录仅含 `Host / Path / StatusCode / LatencyMs`，提供方与传输结果枚举仅供内存健康面板路由。
     - AI 引擎：预设端点 `https://api.deepseek.com`，默认模型 `deepseek-flash`，DeepSeek 官方端点默认发送 `"thinking": { "type": "disabled" }`。AI 超时可设 1500–8000ms，默认 3500ms。提示要求只输出自然简短的单行游戏译文。
     - 新安装在接受新版隐私声明后默认开启 AI 入站上下文。缺少该字段且已同意旧版声明的配置升级时继续使用单句外发。只使用同代际中确认过的玩家消息正文，最多 3 条，每条最多 512 字符，发送时须在 60 秒内。源行须有可信的已剥离玩家前缀，且通过频道及自译回声过滤；系统和语音轮盘正文、带歧义前缀的续行及已匹配的自译回声不进入上下文。HTTP 请求构建前再次检查正文的单调时间戳。历史作为独立参考轮次，当前正文是最后一个用户轮次。模型回显历史、拼接多行或返回超长结果时，在同一 AI 预算内做一次单句重试，失败后遵循原降级策略。免费通道、离线、回话和探测不携带上下文。入站目标仍为简体中文。
10. **非阻塞有序回填（`TranslationOverlayWindow`）**：
    - 每次插入/更新后可见列表严格 `visible[i].DisplayOrder < visible[i+1].DisplayOrder`（`outOfOrder = 0`）；
    - 最多保留 `MaxVisibleLines`（默认 5）条视觉位置最高的已译消息。按 `DisplayOrder` 严格递增插入，`Seq` 为唯一且不可变的提交 ID。中间补行可呈现 1、3、2，不能挤掉更靠下的消息或改变最新说话人。
    - 非译文终态不阻塞后续 `Seq`。超过请求截止时间或代际失效的回调一律丢弃。
    - 「本局记录」单独保留最近 100 条已译消息，包含时间、频道、发送者、正文和译文。记录只驻内存，清空、重置代际、退出时释放。复制所选正文或译文走同一个排除剪贴板历史与云同步的写入器，不登记回话回声。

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

- **译文悬浮窗**：`[原始玩家名] 译文`，保留频道色条。支持上、下、右、左优先，在同屏工作区内换侧或临时隐藏，始终避开原选区。可选缩小一行原文，使用已剥离前缀的正文，纳入实际测量和滚动高度。空闲可配秒数淡出（默认 12s，0 常驻）。
- **回话条（`ReplyBarWindow`）**：
  - 前台状态机：`GameForeground` / `ReplyBarForeground` / `ExternalForeground`。`F5` 呼出记录 `previousHwnd`（优先放远离 `CaptureRect` 外缘，其次侧方 `WorkArea`；极端相交时触发遮挡门禁暂停抓屏）。
  - 每次打开或提交分配独立会话和取消信号。默认翻译后复制并回显 1.0s。可选预览确认允许编辑译文或选择其他语种重译，键盘提交时需要松开首次 Enter，并在预览显示后再按一次。OLE 接受时登记自译回声，Flush 完成后报告复制成功。回到游戏后由玩家手动粘贴。
  - Ctrl+Tab 循环回话语种，Alt+1–4 选择自动、英、韩、日。设置最多 12 条战术短语，点击后走相同回复链路，Alt+5–9 选择前五条，独立保留手打草稿。预览态暂停短语提交。切语种由本次提交原文重译，放弃预览编辑。外部失焦或再次打开时保留草稿并放弃未确认译文，Esc 清除草稿。短语区按宽度换行，限高滚动，实际窗口高度计入选区相交检测。
- **主控窗（简体中文，关闭时收起至托盘）**：
  1. **仪表盘**：启停、OCR 与翻译状态、框选选区、四向悬浮选择、游戏或演示模式、显示名绑定与试译。
  2. **翻译与网络**：免费 / AI / 仅本地词典三模式、外发清单（含自由正文人名与 MyMemory 5,000 字/天提示）、DeepSeek/OpenAI/自定义配置、关闭思考开关、测试连通性、AI 降级开关、代理（直连默认/系统/HTTP/SOCKS5）；
  3. **悬浮窗、热键与过滤**：实际生效热键在侧栏显示，设置页支持按键录入及 Backspace/Delete 撤回。回话设置与三项可选启动行为也在此页。
  4. **词典与 OCR**：在本地热更新术语、合并导入 2 MiB 以内的 UTF-8 JSON、完整导出使用数组，改动导出使用版本 1 补丁（Upserts 与 RemovedKeys），仅用户明确确认才应用删除，兼容旧数组、恢复单项或整套内置词典。导入先校验整份文件，再原子更新磁盘和内存快照。
  5. **本局记录**：按关键词或频道查看最近译文，按需安全复制或清空。
- **启动**：登录自启写入当前用户的 HKCU Run 项，无需管理员权限。启动缩到托盘须等待隐私确认。游戏自动监控约每 2.5s 轮询，只有匹配合法锚点才开始，手动停止抑制当前游戏进程的自动启动。三项默认关闭。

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
- **Timeline / 共识 / 代际**：健康回放集 `missing=0, duplicates=0, outOfOrder=0`；晚到旧 `Seq` 不挤掉已满槽位更新消息；`CaptureGeneration`（F7/Alt-Tab/弹窗恢复 `duplicates=0`）；`TimelineEpoch`（清历史时在途确认帧不提交、改选区时排队旧消息取消不外发）；演示模式下回话条相交同样暂停。
- **自译回声**：非碰撞集 `falseDropTeammate=0`；`1.000s` 采旧帧 → `1.050s` 复制 → `1.100s` 返回不误消耗；旧留屏不消耗；新回声持久抑制；后续新同句正常翻；双次复制 FIFO；剪贴板重试；`SenderName=null` 不触发绑定；同名不同标签（OCR 仅 `Name`）、相似 ID、主播匿名名、NFKC 等价 vs `!/?`、绑定显示名后的短外语回声抑制、`gg`/`c9` 保留及两类已知碰撞行为。
- **翻译与 PolicyGate**：读锁内 `SendAsync` + 锁外 `Cancel`；回环绕过代理；禁止重定向；按翻译模式计算独立总截止；AI 降级缓存按提供方隔离；词典热失效；占位符破损后的原文重试与总预算；MyMemory 500B/配额熔断；日志零明文 URL/Key。
- **OCR 恢复与隔离**：管道半请求/半响应重连、主动取消后卡死 500ms 看门狗关闭 Job，两次实际强制回收触发会话降级、迟到响应丢弃、全部混合故障转换与 `OcrUnavailable`、模拟忽略取消的 WinOCR 零重叠并发并进入 `OcrEngineStalled` + 切 OneOCR 恢复。

### 实机与发布门槛（待实测签收）
- **性能与延迟**（固定 Win11 6–8 核基线、60s 增量 CPU 含主进程+Worker）：非游戏/暂停/静态 CPU `< 0.5%`，动态空闲 CPU `<= 2.5%`，OW2 平均 FPS 与 1% Low 波动 `< 2%`，内存 WinOCR ~60–110MB / OneOCR 合计 ~175–250MB，IPC P95 `<= 2ms`。`FirstObservedAt` 到终态遵守 §3.2 的模式截止。L0/L1 启发式目标 OneOCR `<= 550ms` / WinOCR `<= 700ms`，L2 OneOCR P50 `<= 1.6s` / P95 `<= 2.6s`。恢复目标为 `t_fault <= 1.5s`、`t_ready <= 6.5s`、`t_next_sent <= 6.75s`、`t_next_returned <= 8.25s`、`t_fallback_ready <= 8.5s`。
- **双后端标注回放（>= 50 条）**：OneOCR（BBox P95 `<= 1.5px`、漏/拆行 `<= 2%`、频道 `>= 98%`、最终解析 `>= 95%`）；WinOCR（`<= 2.0px` / `<= 5%` / `>= 96%` / `>= 90%`，含 `タンク差`/`回復`/中日汉字/韩英混排）。
- **实机合规**：Win11 `--oneocr-worker` 冒烟 + Job Object 强杀 + 版本化缓存 + 故障注入；**目标 Win10 便携 exe 下 `Windows.Media.Ocr` 实机通过**；窗口拖拽/多屏负坐标/`F5/Esc/外切` 焦点与草稿；DeepSeek `deepseek-flash` 与免代理免费链实测；发布审计脚本确认源码与便携压缩包零 `oneocr*`/`onnxruntime*` 文件。


## 2026-12-13 验收补充

默认 F5 回话、F6 校准、F7 暂停或继续、F8 显隐。裸字母、数字与空格不可注册。提示采用生效绑定。恢复默认时任何注册冲突均中止整组写入。试译和草稿探测按请求与编辑版本回填。

校准与抓屏共用物理屏幕覆盖判定。工作区变化触发重排，回话条优先避让选区和译文。HUD 定位读回不符则隐藏。退出时宿主停止接单，收尾屏障限时 2 秒，超时不提前回收在途缓冲。

Release 自动化 1,155 项通过。标注回放仍未达到原框及 WinOCR 精度门槛，独立墨迹框仅用于评估。详见[修复验收](../verification/2026-12-13-ow-translator-fix-verification.md)。
