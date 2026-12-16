# OW Translator 修复验收 · 2026-12-16

基线 `92a71cd`，Windows x64，.NET SDK 10.0.405。指南中的 6 项 P1、7 项 P2 均已修改并通过自动化回归。**标注回放仍阻断正式发布**：基线与候选版在 1.5× 下均未通过原生框误差门槛，Windows OCR 精确解析率也低于目标。

## 逐项回归

测试类位于 `tests/OwTranslator.Core.Tests`。网络行为用受控传输和预算模拟；窗口测试包含实际 WPF 窗口与测试剪贴板。

| 编号 | 修复与验收结果 | 代表测试类或方法 |
| --- | --- | --- |
| 01 · P1 | 残缺昵称经连续两帧确认后沿用原 Seq、首见时间和顺序，只提交一次。本人回显、过期、旧代和歧义匹配不补发，同文不同玩家分开。 | ChatReplayTests、TimelineTests、PipelineCoordinatorTests |
| 02 · P1 | 像素不变且候选局部消失时，最多额外补扫两次，确认帧独立计数。恢复后按顺序显示，耗尽后不空转。 | StaticPartialOcrRetriesUntilRecoveryOrTwoExtraScans、StaticRetryRestoresSplitPlayerAndMissingSecondRowInHudOrder |
| 03 · P1 | 依据物理屏幕范围和当前锚点重验，移回有效区域能自动恢复。切换演示不继承游戏暂停，保留手动暂停，忽略旧选区迟到结果。 | MovingBackFromMonitorGapRestartsCaptureWithoutDisplayEvent、DemoDoesNotInheritMissingGameAnchor、LateInvalidSelectionCannotPauseAnAlreadyMovedWindow |
| 04 · P1 | 英语长句带韩语笑声仍标为 Mixed，主语种为英语；下次自动 F5 和免费备援使用英语，手选不被覆盖。 | LanguageDetectorTests、MixedSpeakerHostTests、TranslatorTests |
| 05 · P1 | Bing 共享页面只对实际发出请求的超时计一次故障，等待者沿用原预算；独立 POST 失败仍能熔断。 | SharedPageTimeoutCostsExactlyOneStrikeInEitherOrder、IndependentBingPostTimeoutsOpenTheCircuitEvenWithOnePage |
| 06 · P1 | OCR 异常时交付已确认后行，无需等待下一帧；未确认前行不显示，宿主更新历史和语种并执行退避。 | EngineFailurePublishesConfirmedBottomAndBacksOffWithoutAnotherFrame、BrokenRowEnumerationStillDeliversTheConfirmedRow |
| 07 · P2 | 背景变化不再续期四秒突发；连续空扫退出，亮带误报冷却，保留变化画面 750 ms 兜底和新消息确认。 | PatrolTests、DynamicBackgroundConfirmsNewChatAndDoesNotRenewBurstOnHistory |
| 08 · P2 | 入站长英文回显在术语还原和缓存成功前被拒绝，继续尝试备援；全部回显可重试，不计网络熔断。 | TranslatorTests 的 IncomingEnglishEcho 系列 |
| 09 · P2 | 同物理行同频道的完整括号昵称与冒号正文可合并，跨行、跨频道、系统事件和缺括号不升级。 | SplitPlayerDelimiterRequiresMatchingBracketsAndSameRowAndChannel、SplitNicknameAndColonReachTranslationOnce |
| 10 · P2 | 「集団戦、延長戦、回復阻害」整句命中本地词典，依次显示团战、加时、禁疗，远端调用为零。共享词与损坏文本不误判。 | JapaneseCalloutPipelineTests、LanguageDetectorTests |
| 11 · P2 | 演示模式支持黑白、白黑、灰阶及原玩家色外语；排除颜色冲突和无效采样。游戏仍拦截无前缀中性文字。 | OnlyDemoDisplaysNeutralOrTeamDesktopTextOnce、DemoRejectsConflictingChannelColorsAndInvalidSamplingArea |
| 12 · P2 | F5 预览与剪贴板预约共用校验。49、100 字符有明确提示且零写入，修正至 48 字符后可复制一次；窄窗单行放置提示。 | WindowInteractionTests.CheckReplyWindow、ReplyBarControllerTests |
| 13 · P2 | HUD 实际位置变化后合并回话条重排，检查避让、无解暂停、恢复与焦点。 | WindowInteractionTests.CheckReplyFollowsHud、OverlayLayoutCalculatorTests |

## 构建、测试与包验证

- `dotnet build OwTranslator.sln -c Release`：0 警告、0 错误。
- `dotnet test OwTranslator.sln -c Release`：1,345 通过，0 失败，0 跳过。
- 在隔离副本中分别运行 `scripts/publish-portable.ps1` 和带 `-SelfContained` 的版本。目录、ZIP（分别 11、479 个文件）及 Worker 自检通过。复制后 SHA-256 与副本一致，`scripts/test-release-audit.ps1` 的 15 个负向样例均被拒绝。
- 可复现命令见 [README](../../../README.md#从源码构建与审计)。本次使用框架依赖包运行回放，两个包和本机日志存于 `dist/2026-12-16/`，未覆盖原有产物。

以下哈希仅用于复现版本号更新前的本地验收记录。v0.3.2 Beta 发布包由带版本号的提交重新构建，请使用 [GitHub Release](https://github.com/ssbngb/ow-translator/releases/tag/v0.3.2) 中的 SHA-256 校验下载文件。

| 本地验收 ZIP | SHA-256 |
| --- | --- |
| OWTranslator-win-x64.zip | `FF0F09DB3F03B4D2F165CD8835B76D8CC249F30CD7E698CFA8E686F1C2C3ABDA` |
| OWTranslator-win-x64-self-contained.zip | `A03CD5C93E0C35CD6246ECAB4305414C0F51B89855DFE1C3407B148F029C3E66` |

## 模拟调度对照

`--patrol-replay` 以 50 ms 步长推进时钟，预热后复用未提交的 BGRA 缓冲，控制像素和 OCR 输出。每隔 10 秒显示一位不同玩家的消息，停留 2 秒。分别校验发送者、正文、本地译文及 Visible，按首次出现到进入 Visible 计算模拟延迟。分配量为当前线程分配字节数除以模拟时长，GC 为进程 Gen0/1/2 次数。下表均为基线 → 候选版。

| 场景 | OCR 提交次数 | 托管分配 MB/s | GC 次数 |
| --- | ---: | ---: | --- |
| 动态 500×250，30 秒 | 119 → 42 | 2.011 → 0.725 | 10/10/10 → 3/3/3 |
| 动态 800×400，30 秒 | 119 → 42 | 5.133 → 1.845 | 23/23/23 → 10/10/10 |
| 动态 1000×500，30 秒 | 119 → 42 | 8.014 → 2.876 | 21/21/21 → 8/8/8 |
| 静止 500×250，600 秒 | 153 → 153 | 0.135 → 0.135 | 19/19/19 → 19/19/19 |
| 动态 500×250，600 秒 | 2,399 → 802 | 2.011 → 0.677 | 212/212/212 → 91/91/91 |
| 动态含聊天 500×250，600 秒 | 2,399 → 1,203 | 2.012 → 1.014 | 217/217/217 → 130/130/130 |

聊天场景两版均送达 60/60，非预期项 0。P50/P95/P99 从 400/400/400 ms 变为 350/350/350 ms。未计入真实抓屏、原生 OCR、网络及 WPF 绘制，不能据此推算游戏帧率或实机延迟。日志：`baseline-patrol.log`、`patrol-replay.log`。

## 真实引擎与合成标注

同一版 `--labeled-replay` 加载两套发布程序集。14 帧 WPF 图像、56 条四语标注，配对复测的 BGRA SHA-256 均为 `BBCB1239E1D26D950A899C591F27784B881AE5E8214D8C1DF5AAA2A29DFB0686`。除加载路径和程序集标识外，两个日志内容一致。各组频道均 56/56，行错 0/56。默认 1.5× 决定退出码，影子框仅观察，不替代原生框。

| 引擎及倍率 | 精确解析（基线 = 候选） | 原生框 P95 | InkBox P95 |
| --- | ---: | ---: | ---: |
| OneOCR 1× | 55/56 | 3.000 px | 1.000 px |
| OneOCR 1.5× | 56/56 | 3.333 px | 1.000 px |
| OneOCR 2× | 56/56 | 3.000 px | 1.000 px |
| Windows OCR 1× | 32/56 | 99.000 px | 100.000 px |
| Windows OCR 1.5× | 41/56 | 6.333 px | 5.000 px |
| Windows OCR 2× | 40/56 | 0.500 px | 1.000 px |

两版退出码均为 1。1.5× 下 OneOCR 解析超过 95% 要求，但原生框超过 1.5 px；Windows OCR 选用 en-US、ko、ja，解析 73.2% 低于 90%，原生框超过 2 px。逐条失败按首要原因归类：OneOCR 四语各 14 条几何误差；Windows OCR 文本错误英 1、韩 3、日 0、中 11，另有仅几何超限英 3、韩 3、日 3、中 1。完整预期、识别文本和框误差见 `baseline-labeled.log`、`labeled-replay.log`。

Worker 冒烟用 `OwTranslator.Ocr.Smoke.exe` 启动，退出 0。初次通过 `dotnet` 启动 DLL 时，自启动管道对端取到的是 dotnet 进程，连接超时（`worker.log`）。用 EXE 重跑后 10/10 帧通过，OneOCR 计入管道、预处理及推理的 P50/P95 为 89.956/94.876 ms。单次终止后 719.7 ms 返回下一帧，连续故障后 642.2 ms 由 WinRT 返回，显式复查恢复 OneOCR，宿主退出后 Worker 被回收。详见 `worker-apphost.log`。

## 仍待实机签收

真实对局开关翻译各 60 秒的 CPU、FPS、帧时间与 OCR 延迟，连续移动和静止各 10 分钟、刷屏叠加延迟 15 分钟、F5/HUD 交互 30 分钟、物理多屏混合 DPI 与分辨率切换、8 小时对局与空闲交替的内存、线程和句柄曲线尚未完成。单屏 WPF 交互和多 DPI 布局计算不能覆盖物理跨屏切换。
