# OW Translator 修复验收 · 2026-12-13

**发布阻断**　原始标注回放退出 1。独立墨迹测量未替代原框，也未放宽任何阈值。基线 936239a，Windows，.NET SDK 10.0.405。

## 逐项台账

原有 1,092 项保留。数据来自定向红绿运行或两份原审计的基线。测试列含 WPF 集成测试调用的检查方法。表中已修复指列出的软件路径，设备与标注门槛单独签收。

|ID|级别|阶段|状态|改动文件|新增回归测试名|修复前后实测数据|
|---|---|---|---|---|---|---|
|UI-01|P0|1|已彻底修复|AppRuntimeHost.cs、MainWindow.xaml.cs|QueuedLinesDiscardedAfterClear,CheckBindingFailure|重置后旧行通知1→0，旧按钮写盘0|
|UI-02|P0|1|已彻底修复|ReplyBarController.cs|ReservedCopyCannotBeAcceptedTwiceOrRetriedOnReopen|预约后重复接受回调2→1，重开无旧重试|
|HUD-03|P0|1|结构修复+待实机签收|TranslationOverlayWindow.xaml.cs、Win32WindowStyles.cs|PlacementMustBeReadBack|句柄失效仍可见→隐藏，四种读回路径通过|
|UI-04|P0|1|已彻底修复|MainWindow.xaml.cs、AppRuntimeHost.cs|CheckBindingFailure|文件占用异常外溢→保留提示且配置不变|
|EPOCH-05|P1|1|已彻底修复|SelfEchoFilter.cs、MultiFrameConsensus.cs、PipelineCoordinator.cs|EchoDoesNotSurviveEpoch,LateClipboardAcceptanceCannotCrossEpoch|SuppressedSelfEcho→Pending，旧代晚登记无建议|
|OCR-06|P1|2|结构修复+待实机签收|AppRuntimeHost.cs|OneOcrCalibratesWithoutWinRt|WinRT上限0拒绝→501×251两帧成功|
|OCR-07|P1|2|已彻底修复|AdaptivePatrolScheduler.cs、PixelDiffDetector.cs|MissedGridStrokeTriggersBoundedCheck|同签名漏扫→750ms检查命中，Alpha及填充未触发|
|OCR-08|P1|2|结构修复+待实机签收|WindowsOcrLineFusion.cs|TwoColumnsAreNotLanguageAlternatives|同高两栏1→2|
|TIME-09|P1|2|已彻底修复|MultiFrameConsensus.cs|FirstObservationSurvivesAlternation|8帧0→1，首证250ms|
|TIME-10|P1|2|已彻底修复|MultiFrameConsensus.cs|FirstObservationSurvivesAlternation|辅音交替8帧0→1，未合成拼写|
|TIME-11|P1|2|结构修复+待实机签收|TimelineAligner.cs|PersistentSingleSlotEditRemainsAmbiguousUntilScroll|单槽无滚动保守去重，持续歧义计数1，滚动后2条|
|TIME-12|P1|2|已彻底修复|MultiFrameConsensus.cs|AlternatingPredecessorCannotStarveConfirmedTail|20帧尾行0→1，≤1000ms，首证250ms|
|LIFE-13|P1|1|已彻底修复|WorkerClient.cs|UnexpectedSetupFailureSelectsFallback|异常→不可用并选后备|
|LIFE-14|P1|1|已彻底修复|WorkerClient.cs|LateSetupIsReapedBeforeRetry|单次启动→回收后第二次就绪|
|LIFE-15|P1|1|已彻底修复|AppRuntimeHost.cs、MonitoringSession.cs|DemoToGameStartsConsentedWatcher|无抓屏→自动抓屏|
|LANG-16|P1|2|已彻底修复|ChatMessage.cs、OwChatParser.cs、TimelineAligner.cs、AppRuntimeHost.cs|MixedSpeakerUsesPrimaryLanguage|Ana混排自动目标英语→韩语|
|GEOM-17|P1|2|结构修复+待实机签收|ChatMessage.cs、ChannelColorSampler.cs、LabeledReplay.cs|BackgroundVotesCannotOutvoteInteriorInk|原框3.333px→3.333px，影子框1.000px|
|COLOR-18|P1|2|结构修复+待实机签收|ChannelColorSampler.cs|BackgroundVotesCannotOutvoteInteriorInk|200背景票对100前景票，All→Team，合成频道56/56|
|PARSE-19|P1|2|已彻底修复|LineMerger.cs|HorizontalSignStaysOutsidePlayerBody|拼入招牌→仅保留push，正常续句合并|
|LIFE-20|P1|1|已彻底修复|AppRuntimeHost.cs、MonitoringSession.cs|MetadataFaultDoesNotStrandEngine|首次元数据异常后抓屏0→恢复|
|LIFE-21|P2|4|结构修复+待实机签收|App.cs、AppRuntimeHost.cs、ShutdownBarrier.cs、MonitoringSession.cs、UiPublisher.cs|ShutdownWaitsForSubscriberWithinBudget|仅剪贴板等待→正常收齐返回true，阻塞2秒返回false，重复Dispose共用同一任务|
|TIME-22|P2|3|已彻底修复|MultiFrameConsensus.cs|FortyNonmatchingCandidates|40行708952→69752B/op，下降90.2%|
|OBS-23|P2|1|已彻底修复|PolicyGate.cs、ITranslatorDiagnostics.cs、AppRuntimeHost.cs|LateTransportCannotRepopulateHealth|旧200残留→清空，新204未被晚到200覆盖|
|SPEC-24|P3|2|已彻底修复|OverlayLineBuffer.cs、2026-12-10-ow-translator-design.md|RecoveredMiddleRespectsVisualCapacity|规范由Seq改为DisplayOrder，2种到达顺序×3容量|
|SPEC-25|P3|1|已彻底修复|OwChatParser.cs、PipelineCoordinator.cs、PrivacyNoticeWindow.xaml.cs、README.md、README.en.md、2026-12-10-ow-translator-design.md|ResidualOnlyAlignsAndNeverEntersTransport|残留进入传输等待→SkippedLocal，调用0|
|Q-26|P1|2|已彻底修复|PipelineCoordinator.cs、HybridTranslator.cs|BurstReservesLocalAndSkipsDoomedFourthWave|20行2300ms，审计12派发9成功→9派发10成功含本地末行|
|AI-27|P1|2|已彻底修复|OpenAiCompatibleTranslator.cs|QualityBeforeCache|原文与单条指令被接纳→两次均拒，正常译文两次仅1请求|
|AI-28|P1|2|已彻底修复|OpenAiCompatibleTranslator.cs|QualityBeforeCache|左误拒→接纳，近似长回显接纳→拒|
|FREE-29|P1|2|已彻底修复|RemoteTranslationSession.cs、TranslationRequest.cs、ReplyBarController.cs|RejectUnsafeFreeOutput|实体换行与2049字符均从成功变拒绝|
|WORK-30|P1|1|已彻底修复|PipeProtocol.cs、WorkerClient.cs|TwoRejectedFramesKeepLiveConnection|两拒后降级→1次启动，第3帧成功|
|CFG-31|P1|1|已彻底修复|MainWindow.xaml.cs、TranslationDraft.cs、SettingsPresenter.cs|CheckDraftIsolation|保存失败停Free→持久化LocalOnly|
|REP-32|P1|1|已彻底修复|ReplyBarController.cs、ReplyBarWindow.xaml.cs|FailureKeepsTargetUntilExplicitRetranslation|重开显示日语→韩语，显式换日语后须确认|
|CFG-33|P1|1|已彻底修复|MainWindow.xaml.cs、SettingsPresenter.cs|CheckDraftIsolation|模型被覆盖且资源错色→保留草稿且资源与配置一致|
|OLE-34|P1|1|已彻底修复|AppRuntimeHost.cs|HistoryAcceptanceDoesNotBlockStatusOrReset|读状态超时→阻塞中20次推进与清空1秒内完成|
|BUD-35|P2|2|结构修复+待实机签收|FallbackFreeTranslator.cs|ThreeLanesReserveForGoogle|Google无机会→2350ms进入并返回|
|EDGE-36|P2|2|已彻底修复|EdgeFreeTranslator.cs、RemoteTranslationSession.cs|SharedPageFailureCostsOneStrike|第4条后页面请求1→2|
|TERM-37|P2|2|已彻底修复|GlossaryEngine.cs|InlineNormalizationMatchesWholePhrase,CompoundAndBrokenDuplicateAreNotTerms|全角、双空格、韩语助词3条漏保护→3条还原；复合词不拆|
|TERM-38|P2|2|已彻底修复|GlossaryEngine.cs|CompoundAndBrokenDuplicateAreNotTerms|完整槽旁截断副本→拒绝|
|CACHE-39|P2|2|已彻底修复|CircuitBreaker.cs、RemoteTranslationSession.cs、LruCache.cs|NewRouteReleasesNetworkCircuit|三次网络失败后切代理，调用总数3→4，保留语义缓存|
|PERF-40|P2|3|已彻底修复|GlossaryEngine.cs|TwoSlotRoundTrip|2槽保护和还原26088→944B/op，P95为31.8→2.3µs|
|PERF-41|P2|3|已彻底修复|MainWindow.xaml.cs、HistoryProjection.cs|MeasureGlossarySearch|空查询4524条7422696→24B/op，P95为8778.9→0.2µs|
|DESK-42|P2|4|结构修复+待实机签收|OverlayLayoutCalculator.cs|ReplyUsesClearUpperEdge|4档均重合→均分离，1×重合高度16→0px|
|DPI-43|P2|4|结构修复+待实机签收|MainWindow.xaml.cs、TranslationOverlayWindow.xaml.cs|CheckDesktopAndSandbox|仅设置消息无重排→20次合并为1次|
|CAL-44|P2|4|结构修复+待实机签收|WindowOcclusionChecker.cs、Win32WindowMonitor.cs、AppRuntimeHost.cs、CalibrationOverlayWindow.xaml.cs|CalibrationRejectsOnlyUnmappedStrips|负Y外接矩形可含空洞→相邻通过，2px空洞拒绝|
|REP-45|P2|1|已彻底修复|ReplyBarController.cs|UnexpectedTranslatorErrorRestoresEditing|异常外溢→TranslationFailed且可编辑|
|KEY-46|P2|4|结构修复+待实机签收|GlobalHotkeyManager.cs、MainWindow.xaml.cs、MainWindow.xaml|BareTypingKeysAreRejected,CheckHotkeyRollback|3个裸键通过→0，Ctrl组合3个通过，底栏与托盘随注册更新|
|UI-47|P2|4|已彻底修复|MainWindow.xaml.cs、TranslationDraft.cs|CheckDesktopAndSandbox,CheckProbeDraftVersion|20次重复调用仅1次派发，A迟到未覆盖B，探测改回原值仍显示失败→丢弃|
|LOAD-48|P2|3|结构修复+待实机签收|LatestActions.cs、UiPublisher.cs、MainWindow.xaml.cs|BlockedHistoryConsumerCoalescesTenThousandResets,DispatcherProjectionsHoldOnlyLatestPerKind|10001次历史回调→1–2次，Dispatcher三类各1个待执行项|
|UX-49|P3|4|已彻底修复|MainWindow.xaml.cs、SettingsPresenter.cs|CheckHotkeyRollback|冲突改变配置文件第70字节→文件逐字节相同，内存配置不变|
|UX-50|P3|4|已彻底修复|GlossaryStore.cs、AppRuntimeHost.cs、MainWindow.xaml.cs|PatchRoundTripsRemovedBuiltInAndOverrides|删除覆盖新增导出2→3，默认保留，显式应用2次哈希相同|

## 阶段门禁

|阶段|审计项|新增测试|全量通过|失败 / 跳过|Worker|标注回放|
|---|---:|---:|---:|---:|---|---|
|基线|—|—|1,092|0 / 0|—|见原审计|
|1|17|18|1,110|0 / 0|10/10|本阶段未要求|
|2|21|28|1,138|0 / 0|回放调用|退出 1|
|3|4|5|1,143|0 / 0|10/10|退出 1|
|4|8|12|1,155|0 / 0|10/10|退出 1|

50 项含 4 P0、25 P1、17 P2、4 P3。共新增 63 项，另有同一个 WPF Application 下的集成断言。旧测试契约例外为 **0**。测试夹具原默认 WinRT 上限仍为 2600，增加可选参数和元数据故障注入。SPEC-24 与 SPEC-25 增加独立断言，未更改旧输入或放宽验收值。

Phase 2 初次全量 1,135 项时已告知精度失败并获得继续后续阶段的指示。补齐回归后的阶段计数见上表。各阶段回放仍独立判失败。发布包仅在本机重建与审计，未向外分发。

## 拆分与回归

行数按 git show 936239a 对应文件与工作区 Get-Content 的物理行计，入口保留了本轮新增逻辑。新增协作者另计。

|入口|基线 → 当前|保留职责|抽离职责|
|---|---:|---|---|
|MainWindow.xaml.cs|1,626 → 1,534|WPF 事件、控件名、托盘、窗口、对话框与内部测试入口|TranslationDraft 构造分区配置，SettingsPresenter 管理控件回填、自动保存版本及失败回滚，HistoryProjection 缓存展示行，LatestActions 合并刷新|
|AppRuntimeHost.cs|886 → 878|宿主锁、策略代际、观察桌面、各服务入口和提交顺序|MonitoringSession 持有定时器、取消源、引擎占用和阻止判定，SettingsCommit 规范化校验及持久化，UiPublisher 分发，ShutdownBarrier 限时等待|
|TimelineAligner.cs|785 → 391|SyncRoot、EpochChanged、40 条历史、可见视图、Seq 和 DisplayOrder|OcrRowMatch 含行特征和字形比较，RowAlignment 计算位移、残片锚点与评分，HistoryGapDetector 识别可恢复缺行。候选及预订仍由 MultiFrameConsensus 管理|

拆分前后 FrameTracePreservesEvidenceAcrossScroll 比较 7 帧的 Seq、拼写、首证、频道和状态。逐帧历史条数为 0、2、2、3、4、4、5。时间线与分配定向 50 项通过。宿主拆分首次触发 MetadataFaultDoesNotStrandEngine，修正元数据读取与引擎占用次序后宿主与 WPF 定向 39 项通过。新增检查捕获草稿改回原值和复制提示带出内容的问题，前者增加编辑版本，后者只显示成功状态。

## 性能与行为证据

同机 Release 微基准测量当前线程分配量与操作耗时。词典基准为 4,524 条空查询的批量刷新，未量化每一种非空查询和所有 UI 渲染开销。单次分位数受机器负载影响。

|场景|次数|B/op 前 → 后|下降|P95 µs 前 → 后|
|---|---:|---:|---:|---:|
|TIME-22，40 行候选|100|708,952 → 69,752|90.2%|1,133.2 → 142.2|
|PERF-40，双槽保护还原|2,000|26,088 → 944|96.4%|31.8 → 2.3|
|PERF-41，空查询|30|7,422,696 → 24|约 100%|8,778.9 → 0.2|

~~~text
dotnet test OwTranslator.sln -c Release --no-restore --filter "FullyQualifiedName~AllocationTests|FullyQualifiedName~DashboardEdits|FullyQualifiedName~BlockedHistoryConsumer" --logger "console;verbosity=detailed"
Before (exit 1)
BENCH consensus40 n=100 B/op=708952 P95us=1133.2
BENCH protect2 n=2000 B/op=26088 P95us=31.8
BENCH search4524 n=30 B/op=7422696 P95us=8778.9
After (exit 0)
BENCH consensus40 n=100 B/op=69752 P95us=142.2
BENCH protect2 n=2000 B/op=944 P95us=2.3
BENCH search4524 n=30 B/op=24 P95us=0.2
~~~

- 抓屏只复用未提交帧。Worker 串行读取与同步原生预处理允许复用，已提交帧及未完成的 WinRT 调用独占原缓冲。ReusableScaleBufferPreservesEveryPixel 对比全部像素。超时不会强制回收在途资源。
- 20 行突发，三并发、每次 2300 ms 的确定性场景，审计基线成功率 9/20，改后 10/20，含末条本地命中。每成功条对应远程派发 12/9 → 9/10。单槽无滚动近词继续保守去重并计歧义，未据此推断真实聊天重复率。
- 20 帧前驱抖动、静态网格漏采、跨局回声和 AI 正反例见 TIME-12、OCR-07、EPOCH-05、AI-27、AI-28。结构化发送者、截图、选区和本局记录均留在本机。远程翻译和上下文使用分别检查授权。
- UX-49 依任务要求采用整组原子提交。UX-50 使用版本 1 补丁，旧数组只做合并。删除项需显式同意。默认全局键为 F5 回话、F6 框选、F7 暂停或继续、F8 显隐。

## 精度阻断及最小真机签收清单

1. 用独立标注的 OW2 实机画面覆盖四语、透明背景、频道色与分辨率。OneOCR 应用上限 4096 需核对设备边界。1.5× 原框 P95 3.333 px 超出 1.5 px，影子 InkBox P95 1 px。背景抵扣与墨迹测量有独立参数，原始框继续参与验收。安装完整四语包的 Win10/11 目标机须复跑 WinOCR，当前机器仅 zh-Hans-CN，1.5× 原框 P95 71 px，精确 5/56。禁止用本组合成数据拟合偏移。
2. 在 100%、125%、150%、200% 混合 DPI、负坐标、多屏空洞、热拔和移动任务栏下读回 HUD、回话条和选区。核验置顶穿透、焦点、IME 候选窗、全局热键冲突及手动粘贴。验证设备间剪贴板同步和登录自启。
3. 同机跑 60 秒 CPU/FPS 对照和 8 小时持续对局，检查通知积压、在途 WinRT、内存、句柄趋势及 100 次进退的 Job 回收。关闭屏障从停收后的异步收尾开始计时，不能据此保证任意阻塞的同步驱动调用在 2 秒内返回。
4. 在有授权的联网环境用非敏感样例验证 AI 端点和免费链时延、限流、降级及多路预算。核对真实单槽近词和刷屏场景的漏译、重复及尾延迟。当前自动化使用受控服务时间，未调用用户私有密钥。

## 本地包校验

|ZIP|文件数|SHA-256|
|---|---:|---|
|OWTranslator-win-x64.zip|11|3D203625714C241DEC62C8DAA05E18E76DCA4A0C5882E7BC9374E882F80B479D|
|OWTranslator-win-x64-self-contained.zip|479|2CB77AA891E9CE107A914A33A83C4569838E7F095C394D49BDC8F03A0D894887|

两套包均经过发布脚本内置审计及显式目录、压缩包和清单复查。负向脚本无参调用要求 ReleaseDir，补全两目录后 15/15 拒绝。以下为各命令原始输出节选，略去编译路径列表、逐帧内容和合成识别正文。

## 命令与原始输出摘要


### p1 · 退出 0

~~~text
dotnet test OwTranslator.sln -c Release
  正在确定要还原的项目…
  所有项目均是最新的，无法还原。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.dll
  OwTranslator.Ocr.Smoke -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.App.dll
  OwTranslator.Core.Tests -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll
C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll (.NETCoreApp,Version=v10.0)的测试运行
总共 1 个测试文件与指定模式相匹配。
已通过! - 失败:     0，通过:  1110，已跳过:     0，总计:  1110，持续时间: 9 s - OwTranslator.Core.Tests.dll (net10.0)
~~~

### s1 · 退出 0

~~~text
& "./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe" "./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe"; exit $LASTEXITCODE
10 synthetic EN/KO/JA/ZH frames, 501x251 BGRA, stride=2016, padding=12, scale=1.5
Bright text heuristic 0.0002 ms/frame, 2000/2000 hits
Cross-process IPC only, production wire codec, full request=506048 B, four-line reply=732 B, no inference [ms] n=10 mean=0.325 P50=0.196 P95=1.171 (nearest rank) samples=[0.196, 0.206, 1.171, 0.225, 0.194, 0.197, 0.191, 0.190, 0.186, 0.496]
OneOCR startup 958.7 ms; state=Ready
OneOCR end-to-end including pipe, preprocessing and inference [ms] n=10 mean=79.576 P50=78.990 P95=80.665 (nearest rank) samples=[78.840, 80.187, 78.990, 80.179, 78.871, 78.696, 78.795, 80.665, 79.948, 80.585]
Published worker PID 28964 private working set after each frame [MiB] n=10 mean=123.849 P50=123.617 P95=126.168 (nearest rank) samples=[122.840, 122.133, 126.168, 122.520, 124.441, 123.914, 126.141, 122.883, 123.832, 123.617]
Job Object: worker 27888 exited after owner 29368 was killed.
Single real worker kill 28964 -> 672, recovery from kill [ms] t_fault=21.4 t_ready=533.2 t_next_sent=533.6 t_next_returned=639.6, next OCR lines=4
Mixed consecutive real worker kills 672 (injected native exit 0xC0000005) -> 31404 (exit 1), from first kill [ms] t_fallback_ready=540.8 t_fallback_returned=631.7, Auto WinRT zh-Hans-CN lines=4, isolated quarantine confirmed by fresh client
Explicit recheck reached Ready and recognized 4 lines.
WinRT installed: zh-Hans-CN
WinRT zh-Hans-CN 22.5 ms; state=Ready
~~~

### p2 · 退出 0

~~~text
dotnet test OwTranslator.sln -c Release
  正在确定要还原的项目…
  所有项目均是最新的，无法还原。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.App.dll
  OwTranslator.Ocr.Smoke -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.dll
  OwTranslator.Core.Tests -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll
C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll (.NETCoreApp,Version=v10.0)的测试运行
总共 1 个测试文件与指定模式相匹配。
已通过! - 失败:     0，通过:  1138，已跳过:     0，总计:  1138，持续时间: 9 s - OwTranslator.Core.Tests.dll (net10.0)
~~~

### l2 · 退出 1

~~~text
& "./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe" --labeled-replay "./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe"; exit $LASTEXITCODE
Synthetic WPF replay: 14 frames / 56 labeled messages, BGRA SHA256=BBCB1239E1D26D950A899C591F27784B881AE5E8214D8C1DF5AAA2A29DFB0686
OneOCR state=Ready;
OneOCR 1x: bbox P95=3.000px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=55/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
OneOCR 1.5x: bbox P95=3.333px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=56/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
OneOCR 2x: bbox P95=3.000px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=56/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
WinOCR 1x: bbox P95=101.000px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=0/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=101.000px (raw gate unchanged)
WinOCR 1.5x: bbox P95=71.000px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=5/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=71.000px (raw gate unchanged)
WinOCR 2x: bbox P95=48.500px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=10/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=49.000px (raw gate unchanged)
~~~

### p3 · 退出 0

~~~text
dotnet test OwTranslator.sln -c Release
  正在确定要还原的项目…
  所有项目均是最新的，无法还原。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.dll
  OwTranslator.Ocr.Smoke -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.App.dll
  OwTranslator.Core.Tests -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll
C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll (.NETCoreApp,Version=v10.0)的测试运行
总共 1 个测试文件与指定模式相匹配。
已通过! - 失败:     0，通过:  1143，已跳过:     0，总计:  1143，持续时间: 9 s - OwTranslator.Core.Tests.dll (net10.0)
~~~

### s3 · 退出 0

~~~text
& "./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe" "./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe"; exit $LASTEXITCODE
10 synthetic EN/KO/JA/ZH frames, 501x251 BGRA, stride=2016, padding=12, scale=1.5
Bright text heuristic 0.0002 ms/frame, 2000/2000 hits
Cross-process IPC only, production wire codec, full request=506048 B, four-line reply=732 B, no inference [ms] n=10 mean=0.370 P50=0.195 P95=1.208 (nearest rank) samples=[0.176, 0.195, 1.208, 0.178, 0.175, 0.228, 0.402, 0.323, 0.184, 0.630]
OneOCR startup 1053.4 ms; state=Ready
OneOCR end-to-end including pipe, preprocessing and inference [ms] n=10 mean=95.354 P50=94.818 P95=98.864 (nearest rank) samples=[94.483, 93.801, 92.501, 94.610, 98.864, 95.529, 97.332, 95.474, 96.129, 94.818]
Published worker PID 14056 private working set after each frame [MiB] n=10 mean=123.933 P50=123.168 P95=126.863 (nearest rank) samples=[119.398, 121.902, 123.168, 122.527, 122.633, 126.324, 125.992, 125.746, 124.773, 126.863]
Job Object: worker 14804 exited after owner 29568 was killed.
Single real worker kill 14056 -> 7060, recovery from kill [ms] t_fault=28.7 t_ready=603.8 t_next_sent=604.3 t_next_returned=727.4, next OCR lines=4
Mixed consecutive real worker kills 7060 (injected native exit 0xC0000005) -> 13084 (exit 1), from first kill [ms] t_fallback_ready=606.1 t_fallback_returned=712.8, Auto WinRT zh-Hans-CN lines=4, isolated quarantine confirmed by fresh client
Explicit recheck reached Ready and recognized 4 lines.
WinRT installed: zh-Hans-CN
WinRT zh-Hans-CN 24.4 ms; state=Ready
~~~

### l3 · 退出 1

~~~text
& "./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe" --labeled-replay "./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe"; exit $LASTEXITCODE
Synthetic WPF replay: 14 frames / 56 labeled messages, BGRA SHA256=BBCB1239E1D26D950A899C591F27784B881AE5E8214D8C1DF5AAA2A29DFB0686
OneOCR state=Ready;
OneOCR 1x: bbox P95=3.000px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=55/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
OneOCR 1.5x: bbox P95=3.333px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=56/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
OneOCR 2x: bbox P95=3.000px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=56/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
WinOCR 1x: bbox P95=101.000px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=0/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=101.000px (raw gate unchanged)
WinOCR 1.5x: bbox P95=71.000px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=5/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=71.000px (raw gate unchanged)
WinOCR 2x: bbox P95=48.500px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=10/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=49.000px (raw gate unchanged)
~~~

### build · 退出 0

~~~text
dotnet build OwTranslator.sln -c Release
  正在确定要还原的项目…
  所有项目均是最新的，无法还原。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.dll
  OwTranslator.Ocr.Smoke -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.App.dll
  OwTranslator.Core.Tests -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll
已成功生成。
    0 个警告
    0 个错误
已用时间 00:00:02.53
~~~

### p4 · 退出 0

~~~text
dotnet test OwTranslator.sln -c Release
  正在确定要还原的项目…
  所有项目均是最新的，无法还原。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.dll
  OwTranslator.Ocr.Smoke -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Ocr.Smoke\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Ocr.Smoke.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.App.dll
  OwTranslator.Core.Tests -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll
C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\tests\OwTranslator.Core.Tests\bin\Release\net10.0-windows10.0.19041.0\OwTranslator.Core.Tests.dll (.NETCoreApp,Version=v10.0)的测试运行
总共 1 个测试文件与指定模式相匹配。
已通过! - 失败:     0，通过:  1155，已跳过:     0，总计:  1155，持续时间: 9 s - OwTranslator.Core.Tests.dll (net10.0)
~~~

### s4 · 退出 0

~~~text
& "./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe" "./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe"; exit $LASTEXITCODE
10 synthetic EN/KO/JA/ZH frames, 501x251 BGRA, stride=2016, padding=12, scale=1.5
Bright text heuristic 0.0002 ms/frame, 2000/2000 hits
Cross-process IPC only, production wire codec, full request=506048 B, four-line reply=732 B, no inference [ms] n=10 mean=0.393 P50=0.209 P95=1.525 (nearest rank) samples=[0.335, 0.234, 1.525, 0.209, 0.199, 0.191, 0.225, 0.179, 0.180, 0.653]
OneOCR startup 1054.1 ms; state=Ready
OneOCR end-to-end including pipe, preprocessing and inference [ms] n=10 mean=93.883 P50=91.916 P95=101.641 (nearest rank) samples=[98.447, 90.396, 93.480, 97.816, 91.648, 90.113, 87.907, 95.462, 101.641, 91.916]
Published worker PID 12044 private working set after each frame [MiB] n=10 mean=124.823 P50=123.926 P95=129.176 (nearest rank) samples=[121.531, 122.488, 125.516, 122.891, 123.168, 128.422, 126.266, 124.852, 123.926, 129.176]
Job Object: worker 22968 exited after owner 8236 was killed.
Single real worker kill 12044 -> 20528, recovery from kill [ms] t_fault=22.2 t_ready=589.4 t_next_sent=589.9 t_next_returned=715.0, next OCR lines=4
Mixed consecutive real worker kills 20528 (injected native exit 0xC0000005) -> 17096 (exit 1), from first kill [ms] t_fallback_ready=613.5 t_fallback_returned=719.0, Auto WinRT zh-Hans-CN lines=4, isolated quarantine confirmed by fresh client
Explicit recheck reached Ready and recognized 4 lines.
WinRT installed: zh-Hans-CN
WinRT zh-Hans-CN 25.2 ms; state=Ready
~~~

### l4 · 退出 1

~~~text
& "./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe" --labeled-replay "./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe"; exit $LASTEXITCODE
Synthetic WPF replay: 14 frames / 56 labeled messages, BGRA SHA256=BBCB1239E1D26D950A899C591F27784B881AE5E8214D8C1DF5AAA2A29DFB0686
OneOCR state=Ready;
OneOCR 1x: bbox P95=3.000px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=55/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
OneOCR 1.5x: bbox P95=3.333px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=56/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
OneOCR 2x: bbox P95=3.000px (n=56, max=1.5px), row errors=0/56 (max 2 %), channel=56/56 (min 98 %), exact parse=56/56 (min 95 %): FAIL
  InkBox shadow coverage=56/56, P95=1.000px (raw gate unchanged)
WinOCR 1x: bbox P95=101.000px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=0/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=101.000px (raw gate unchanged)
WinOCR 1.5x: bbox P95=71.000px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=5/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=71.000px (raw gate unchanged)
WinOCR 2x: bbox P95=48.500px (n=56, max=2px), row errors=0/56 (max 5 %), channel=56/56 (min 96 %), exact parse=10/56 (min 90 %): FAIL
  InkBox shadow coverage=56/56, P95=49.000px (raw gate unchanged)
~~~

### publish-fd · 退出 0

~~~text
.\scripts\publish-portable.ps1
  正在确定要还原的项目…
  已还原 C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\OwTranslator.App.csproj (用时 2.21 秒)。
  已还原 C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\OwTranslator.Ocr.csproj (用时 2.21 秒)。
  已还原 C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\OwTranslator.Core.csproj (用时 2.21 秒)。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-3b0a8a169f774dd5ba5675650e6dc8cd\build\bin\OwTranslator.Core\release\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-3b0a8a169f774dd5ba5675650e6dc8cd\build\bin\OwTranslator.Ocr\release\OwTranslator.Ocr.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-3b0a8a169f774dd5ba5675650e6dc8cd\build\bin\OwTranslator.App\release_win-x64\OwTranslator.App.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-3b0a8a169f774dd5ba5675650e6dc8cd\OWTranslator-win-x64\
Scanned Git index and 20 reachable trees.
Verified release directory (11 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-3b0a8a169f774dd5ba5675650e6dc8cd\OWTranslator-win-x64
Verified ZIP (11 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-3b0a8a169f774dd5ba5675650e6dc8cd\OWTranslator-win-x64.zip
Worker protocol and managed dependencies passed the self-test.
Release audit passed for the listed targets.
Published directory: C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64
Published ZIP: C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64.zip
~~~

### publish-sc · 退出 0

~~~text
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained
  正在确定要还原的项目…
  已还原 C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Ocr\OwTranslator.Ocr.csproj (用时 282 毫秒)。
  已还原 C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.App\OwTranslator.App.csproj (用时 282 毫秒)。
  已还原 C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\src\OwTranslator.Core\OwTranslator.Core.csproj (用时 282 毫秒)。
  OwTranslator.Core -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-8ac86ff5a9564deca05fcfa378468364\build\bin\OwTranslator.Core\release\OwTranslator.Core.dll
  OwTranslator.Ocr -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-8ac86ff5a9564deca05fcfa378468364\build\bin\OwTranslator.Ocr\release\OwTranslator.Ocr.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-8ac86ff5a9564deca05fcfa378468364\build\bin\OwTranslator.App\release_win-x64\OwTranslator.App.dll
  OwTranslator.App -> C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-8ac86ff5a9564deca05fcfa378468364\OWTranslator-win-x64-self-contained\
Scanned Git index and 20 reachable trees.
Verified release directory (479 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-8ac86ff5a9564deca05fcfa378468364\OWTranslator-win-x64-self-contained
Verified ZIP (479 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\.stage-8ac86ff5a9564deca05fcfa378468364\OWTranslator-win-x64-self-contained.zip
Worker protocol and managed dependencies passed the self-test.
Release audit passed for the listed targets.
Published directory: C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64-self-contained
Published ZIP: C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64-self-contained.zip
~~~

### audit-fd · 退出 0

~~~text
pwsh -NoProfile -File scripts/audit-release.ps1 -ReleaseDir dist/OWTranslator-win-x64 -ZipPath dist/OWTranslator-win-x64.zip -ExpectedManifestPath dist/OWTranslator-win-x64/release-manifest.json
Scanned Git index and 20 reachable trees.
Verified release directory (11 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64
Verified ZIP (11 files): dist/OWTranslator-win-x64.zip
Worker protocol and managed dependencies passed the self-test.
Release audit passed for the listed targets.
~~~

### audit-sc · 退出 0

~~~text
pwsh -NoProfile -File scripts/audit-release.ps1 -ReleaseDir dist/OWTranslator-win-x64-self-contained -ZipPath dist/OWTranslator-win-x64-self-contained.zip -ExpectedManifestPath dist/OWTranslator-win-x64-self-contained/release-manifest.json
Scanned Git index and 20 reachable trees.
Verified release directory (479 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64-self-contained
Verified ZIP (479 files): dist/OWTranslator-win-x64-self-contained.zip
Worker protocol and managed dependencies passed the self-test.
Release audit passed for the listed targets.
~~~

### fixtures · 退出 1

~~~text
.\scripts\test-release-audit.ps1
test-release-audit.ps1:
Line |
   2 |  .\scripts\test-release-audit.ps1
     |  ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
     | 无法处理命令，因为缺少一个或多个必需参数: ReleaseDir。
~~~

### negative · 退出 0

~~~text
.\scripts\test-release-audit.ps1 -ReleaseDir dist/OWTranslator-win-x64 -SelfContainedReleaseDir dist/OWTranslator-win-x64-self-contained
Rejected fixture: settings.snapshot.dpapi-backup-test
Rejected fixture: Forbidden file name in worktree
Rejected fixture: Forbidden file name in history tree
Rejected fixture: Forbidden file name in history tree
Rejected fixture: Forbidden file name in history tree
Rejected fixture: Unverified Git mode in index
Scanned Git index and 0 reachable trees.
Rejected fixture: Independent ZIP audit requires -ExpectedManifestPath
Scanned Git index and 0 reachable trees.
Rejected fixture: SHA-256 mismatch: README.md
Scanned Git index and 0 reachable trees.
Rejected fixture: Package manifest differs from the trusted expected manifest
Scanned Git index and 0 reachable trees.
Verified release directory (11 files): C:\Users\Admin\Desktop\OVERWATCH-TRANSLATOR\dist\OWTranslator-win-x64
Rejected fixture: ZIP and release directory differ
Scanned Git index and 0 reachable trees.
Rejected fixture: duplicate ZIP entry
Scanned Git index and 0 reachable trees.
Rejected fixture: Missing required release file: OwTranslator.Ocr.dll
已成功生成。
    0 个警告
    0 个错误
已用时间 00:00:01.09
Scanned Git index and 0 reachable trees.
Rejected fixture: CodeView record is forbidden
Scanned Git index and 0 reachable trees.
Rejected fixture: Missing dependency asset: System.IO.Compression.Native.dll
Scanned Git index and 0 reachable trees.
Rejected fixture: Missing required release file: PresentationCore.dll
Release negative fixtures passed (15).
~~~


## 独立 Diff 交叉复审补充修复与四语 WinOCR 复跑 · 2026-12-13

### 交叉复审补充修复（11 项，均已合入并锁盘提交）

1. **`CircuitBreaker.Record`**：在 `!success` 分支无条件递增 `failures++`，防止切代理时 `ResetNetworkFailures` 误清 HTTP 429 `Retry-After` 或非网络半开探测冷却（新增 `RouteChangeDoesNotClearRetryAfterCooldown`）。
2. **`GlossaryEngine.EmbeddedInWord`**：以精准中文复合词排除表替代全量汉字后继拦截，恢复“大招全交 / 炮台拆掉 / 辅助别送”等真实守望中文句内保护，同时继续排除“大招牌”（扩展 `CompoundAndBrokenDuplicateAreNotTerms`）。
3. **`PipelineCoordinator`**：在 `ResetEpoch`、策略切换与 `Finish` 队列清空时同步复位 `overloaded` / `preferNewest` / `recentServiceMs`；对 `recentServiceMs` 做 EWMA 平滑并封顶在 `MaxAgeMs * 3 / 4`，改用 `waiting.Remove(job.Node!)` 并填充 `TranslationRequest.PrimarySourceLang`。
4. **`OneOcrWorkerClient.RecognizeFrameAsync`**：将 `lines is null` 拒绝退避等待移出连接故障 `catch` 块，避免退避期间取消误拆健康管道。
5. **`ReplyBarWindow`**：修复 `ClipboardFailed` 状态文字编辑走 `SetDraft`，以及点击语种胶囊在 `ClipboardFailed` 状态触发 `RetranslatePreviewAsync`。
6. **`AppRuntimeHost.TryBind`**：改按 `(Epoch, SuggestedName)` 校验建议身份避免聊天刷屏吞点击，并通过 `TryUpdateConfig` 将磁盘保存移出 `sync`、将 `PolicyGate` 退役回调移出 `sync` 与 `settingsWrites` 双锁。
7. **`TranslationOverlayWindow.RefreshVisibility`**：对已可见 HUD 重定位同样安排 `DispatcherPriority.Loaded` 布局后复检。
8. **`TimelineAligner.AmbiguousEditCount`** 补锁 `SyncRoot`；**`LineMerger`** 对前驱块对称校验 `IsMapSign`（扩展 `HorizontalSignStaysOutsidePlayerBody`）；**`MainWindow`** 补齐演示选区显示变更回退与清 Key 刷新草稿版本。

- 补充后验证：`dotnet build OwTranslator.sln -c Release`（0 警告、0 错误）、`dotnet test OwTranslator.sln -c Release --no-build`（**1,156 / 1,156 通过**，0 失败、0 跳过）、原生 Worker 冒烟 10/10（IPC P95 = 1.232 ms，OneOCR E2E P95 = 98.847 ms）。

### 补齐四语系统 OCR 包后的标注回放结果

本机已通过 `Add-WindowsCapability -Online` 补装 `en-US`、`ko-KR`、`ja-JP`（加原有 `zh-CN` 共四语就绪），重跑 `--labeled-replay` 汇总：

| 引擎与倍率 | BBox P95 | 行错 | 频道 | 精确解析 | 说明 |
|---|---:|---:|---:|---:|---|
| OneOCR 1.5× | 3.333 px（InkBox 1.000 px） | 0/56 | 56/56 | 56/56 | 原始框仍超 1.5 px 门禁 |
| WinOCR 1× | 12.000 px | 1/56 | 55/56 | 21/56 | EN 14/14，KO 7/14，JA/ZH 0/14 |
| WinOCR 1.5× | 42.000 px | 1/56 | 55/56 | 19/56 | EN 12/14，KO 7/14，JA/ZH 0/14 |
| WinOCR 2× | **1.000 px** | **1/56** | **55/56** | 18/56 | BBox / 行错 / 频道均达标；JA 失败系 WinRT 对日文逐字插空格（如 `タ ン ク 差`、`回 復`）；ZH 未在默认 `[en-US, ko, ja]` 三语中 |

注：本地 `dist/` 便携包尚未在本次 11 项补充修复后重新打包，实机验收前可重跑 `scripts/publish-portable.ps1` 更新便携包。
