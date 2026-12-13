# OW Translator 逐行审查报告 · 维度 1、2、5

2026-12-13 · main · `936239a4699cc7cadf3e2ce6763ad5a0afa5df16` · Windows x64 · .NET SDK 10.0.405

### 1. 全局健康度评分与核心结论

**先修复跨代回填、剪贴板提交和异常退出，再优化 OCR。** 当前提交 Release 测试 1,092/1,092 通过，跳过 0，比 README:146 的 1,045 多 47 个测试结果。原生 Worker 冒烟成功，双后端标注回放退出码 1。共 25 项，P0 4 项、P1 16 项、P2 3 项、P3 2 项。P0 中三项能由代码时序证明，一项涉及物理窗口，需实机确认。没有修改产品、现有测试和发布产物。

| 维度 | 本轮分数 | 评分依据 |
|---|---:|---|
| 1 并发、代际与生命周期 | 7.0/10 | 进程联动、取消和核心提交有多重保护。UI、剪贴板、失败状态与退出仍缺少统一的完成边界 |
| 2 OCR、解析与时间线 | 6.5/10 | 合成 OneOCR 正文表现好，稳定后行饿死、首轮抖动、静态漏采和几何门槛均有反例 |
| 5 隐私与发布控制 | 7.5/10 | 仅评可观察的控制和验收证据。策略、DPAPI、诊断字段及两套包有实证，声明口径与证据边界仍需收紧 |
| 3、4、6、7 | 未评分 | 本轮按限定范围只追踪交叉调用和相应回归，不作其余四维的独立审计 |

分数为工程判断，不能解释成正确率或合规认证。实证缺陷表示能构造明确的代码执行路径，标有探针的条目另有实际运行结果。实机待验表示仅观察到合成数据或缺少现场触发证据。并未对线上目标做漏洞发现、渗透、绕过验证或凭据测试。

**五项最值得优先做的改动**

1. 在 UI 执行、绑定写盘和剪贴板接受这三个最终动作上校验当前状态，消除旧回调的最后一段竞态。
2. 为已确认但被前行卡住的消息单独计时，避免在队列之前就耗尽四秒预算。
3. 首轮共识加入受约束的位移和韩语抖动证据，保留合法重复出现次数。
4. 将抓屏尺寸从 WinRT 能力查询中解耦，并给固定像素网格补一条有界的全覆盖检查路径。
5. 将原生框、墨迹框、有效翻译和发布控制分开验收，以免单项高分掩盖漏译或合规证据缺口。

### 2. 分级问题清单

以下路径均相对仓库根目录，行号固定在审阅提交。各条的回归验收为拟增加的验收标准，已经实际执行的命令和观测值另列于第 3、4、5 节。

> **[UI-01] 清历史后，排队的旧通知仍可回填 HUD，旧姓名建议还能绑定**｜级别：`P0`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:139-145,476-485,495-504,678-686,699-703,837-842` DeliverNotificationsAsync、ResetHistory、PublishVisible；`src/OwTranslator.App/UI/MainWindow.xaml.cs:115-118,134-137,804-810,876-898` QueueUi、BindSuggestedName_Click；`src/OwTranslator.App/UI/TranslationOverlayWindow.xaml.cs:236-254` UpdateMessages
> - **根因与触发路径**：1）E 代已完成，宿主把行和建议分别封进闭包 → 2）用户清历史进入 E+1，宿主清字段，投递空列表却不发建议失效事件 → 3）旧闭包由 Channel 转交 Dispatcher，执行时仅判断退出，绑定按钮使用缓存名称。
> - **影响评估**：旧行有一次被重新应用的窗口，后续空列表通常会纠正，未实测是否上屏。旧姓名横幅能一直保留并写回设置，随后影响自译抑制。此处是本地状态竞态。
> - **极致改造方案**：仿照 ReplyBarWindow.xaml.cs:96-102，在 UI 执行时重取不可变 `ViewSnapshot(Epoch, Revision, Lines, SuggestedName)`，旧版本直接退出。重置立即清横幅。绑定调用 `TryBind(epoch, revision, name)`，在宿主写配置事务内复核。
> - **回归验收用例**：用阻塞订阅者暂停首个事件，清历史后放行并逐条泵 Dispatcher。断言没有一次 UpdateMessages 收到 E 代非空列表。再测先显示建议再清空、换 PID 后点击旧绑定，磁盘配置不变。

> **[UI-02] 回话复制的会话检查和 OLE 提交之间存在竞态**｜级别：`P0`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.App/Reply/ReplyBarController.cs:214-231,268-310` CopyAsync、Close；src/OwTranslator.App/Reply/Win32ReplyClipboard.cs:62-72,119-142 Commit；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:689-696` CopyHistoryAsync
> - **根因与触发路径**：1）STA 在 canCommit 内拿锁验证会话后释放 → 2）Esc、重新打开或外部失焦可在此时结束旧会话 → 3）已通过检查的 STA 继续执行 OleSetClipboard，旧内容仍可能写入。
> - **影响评估**：取消已返回后可能改写剪贴板并登记旧回声。代码证明存在交错区间，未测 Windows 调度概率。OLE 已经接受之后继续 Flush 属预期。
> - **极致改造方案**：把会话取消和提交放到同一个有序执行器，或用 `TryReserveCommit(id)` 在锁中将可取消状态转为已提交，界面明确该分界。若要求以 OLE 接受为准，须串行确认关闭和 OLE 结果，避免跨 COM 持有宿主锁。保留 onAccepted。
> - **回归验收用例**：用可阻塞的 IOleClipboard 伪实现把屏障放在检查后、实际接受前。取消胜出时写入和回声计数均为零，提交胜出时各一次。补测二次 F5、外切、Flush 失败和关闭超时，检查无锁等待环。

> **[HUD-03] 实际定位失败时 HUD 仍可继续显示**｜级别：`P0`｜类型：`实机待验`
>
> - **精准定位**：`src/OwTranslator.App/UI/TranslationOverlayWindow.xaml.cs:326-363` RefreshVisibility、ApplyPhysicalPlacement；src/OwTranslator.App/UI/Win32WindowStyles.cs:50-63 MoveWindowPhysical；`src/OwTranslator.Ocr/Capture/WindowOcclusionChecker.cs:43-49` Check
> - **根因与触发路径**：1）工作区变化导致旧 HUD 矩形与新选区相交 → 2）布局计算出安全目标，第一次和第二次移动都忽略 Win32 返回值 → 3）没有最终读回并隐藏的分支。抓屏检测到相交会暂停，但窗口仍可见。
> - **影响评估**：代码能确认移动失败没有关闭显示，持续遮挡未在真机复现。按零重叠红线列为 P0 待验。
> - **极致改造方案**：将原生操作抽为 `TryPlaceAndVerify`，选区变化且旧框不安全时先隐藏。最终必须读回有效边界并验证 `!rect.Intersects(actual)`，失败保持隐藏并有限重试。按布局版本废弃旧回调。
> - **回归验收用例**：注入首次失败重试成功、两次失败、返回成功但实测相交、读回失败四种情况，逐次断言可见即零交集。真机拖动跨屏，统计不安全展示次数与隐藏恢复时间。

> **[UI-04] 绑定姓名时保存失败会触发应用退出**｜级别：`P0`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.App/UI/MainWindow.xaml.cs:883-892` BindSuggestedName_Click、1565-1580 TryApplyConfig；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:635-639,699-703` UpdateConfig；`src/OwTranslator.App/App.cs:16-21` DispatcherUnhandledException
> - **根因与触发路径**：1）用户点击绑定，界面先删除提示 → 2）直接调用宿主写盘，配置被占用或无法写入时异常返回 → 3）点击处理器没有捕获，应用级处理器调用 Shutdown(1)。
> - **影响评估**：局部保存失败可以终止监控和内存历史。代码路径明确，未对真实配置制造写入失败。
> - **极致改造方案**：复用现有配置事务的异常处理方式。`if (!TryBindCurrentSuggestion(...)) return`，成功后才隐藏提示，失败保留可重试状态和固定错误提示。
> - **回归验收用例**：在临时目录创建宿主，注入存储 IOException 或锁住目标文件。用 STA Dispatcher 执行点击，断言未触发全局异常、配置和历史不变、重试仅写一次。

> **[EPOCH-05] 跨局保留了上局复制回声**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:32,50,52-62` Reset、OnCaptureGenerationChanged；`src/OwTranslator.Core/Parsing/SelfEchoFilter.cs:22-36,58-73` ApplyCommitted；`src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs:232-251` ResetEpoch
> - **根因与触发路径**：1）成功复制后加入最近 5 条队列 → 2）清历史、换 PID 或换模式时重置 Timeline 和候选，保留同一个 SelfEchoFilter → 3）10 秒内新局出现同名同句仍消耗旧记录。
> - **影响评估**：离线探针 echo_after_epoch 得到 SuppressedSelfEcho。绑定名相同才会抑制，未绑定还可能产生过期绑定提示。普通暂停保留队列符合预期。
> - **极致改造方案**：在 Epoch 重置的临界区中更新回声队列版本，复制成功回调用复制时取得的版本登记。`RecordCopiedReply(epoch, text, at)` 在同一把锁下检查 `epoch == currentEpoch`。仅清队列不能解决延迟登记。
> - **回归验收用例**：手动时钟 t=0 复制，重置至 1，在 250/500 ms 确认同名同句，期望 Pending。插入旧登记晚到、仅暂停、同局双份 FIFO、10,000/10,001 ms 对照。

> **[OCR-06] OneOCR 的选区被 WinOCR 能力值锁死**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Ocr/WinOcr/WinRtOcrBackend.cs:17-29` RefreshAvailableLanguages；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:397,421-423,597-598` ValidateSelectionRect；`src/OwTranslator.Ocr/Capture/IScreenCapturer.cs:20-25` IsSizeAllowed
> - **根因与触发路径**：1）WinRT 能力查询异常使 MaxImageDimension=0 → 2）宿主无论当前引擎都把它传给校准、锚点校验和实际抓屏 → 3）正宽高无法通过。
> - **影响评估**：探针 selection=False。即便 OneOCR 可用也无法框选或复用选区。仅缺某个语言包且最大尺寸有效时不触发。
> - **极致改造方案**：引入 `CaptureLimits For(IOcrEngine engine)`。统一保留 16 MiB 原图、步长和缩放后内存限制，按实际引擎求边长。OneOCR 上限须来自本机验证。切换后重新校验并给出具体原因。
> - **回归验收用例**：伪后端 MaxImageDimension=0 且 OneOCR Ready，501×251 应能校准并完成两帧。切回 WinOCR 报不可用。另测 16 MiB 和超一行的输入。

> **[OCR-07] 固定网格遗漏变化后，静态图可能一直不再识别**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/PixelDiffDetector.cs:13-22` Signature；`src/OwTranslator.Core/Pipeline/AdaptivePatrolScheduler.cs:49-96` TryBegin、118-120 Finish
> - **根因与触发路径**：1）首帧非空且不再有候选 → 2）501×251 的相邻采样行在 y=233 和 250，新增笔画仅占 234–249 → 3）签名不变，亮带和 750 ms 路径都依赖 needsScan，空帧重试也未开启。
> - **影响评估**：离线探针在 200 个 tick 内新增 OCR 次数为 0。短字、窄标点也可能落在采样点之间。实际频率待实机统计。
> - **极致改造方案**：保留便宜的网格快路。对相同签名且距离上轮全覆盖检查 ≥750 ms 的图做按行 BGR 比较，基准必须来自上次成功识别的帧。`needsScan |= due && !SamePixels(lastScanned,frame)`。基准须由引擎持有且代际切换释放。
> - **回归验收用例**：固定图先完成非空提交，再加上述笔画，750 ms 加一个 tick 内应触发 OCR。全静态图不得周期性强跑 OCR。另测仅 Alpha、padding 变化及取消换代。

> **[OCR-08] WinOCR 把同高不同列聚成一行**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Ocr/WinOcr/WindowsOcrLineFusion.cs:23-58` AddLanguage、FindMatch；`src/OwTranslator.Ocr/WinOcr/WindowsMediaOcrEngine.cs:149-156` ReadFrameAsync
> - **根因与触发路径**：1）第一语种只识别左栏 → 2）第二语种只识别右栏，两个框 Y 区间相同 → 3）FindMatch 只用 Y-IoU 和顶边距离，择优后仅存一个。
> - **影响评估**：探针 two_columns=1。两个物理行在 LineMerger 之前已少一个。符合旧规格 §4.3 的 Y 单轴匹配，和多列保真目标冲突。
> - **极致改造方案**：配对前增加 X 方向证据。`if (xOverlap == 0 && xGap > k * minH) continue`，部分重叠保留原评分和优先级。用多语截断框校准 k。
> - **回归验收用例**：两语种分别返回 x=[0,100)、[500,620)，y=[0,20)，应保留两行。同列左右裁剪、同语种多行、同分和跨倍率仍须满足现有排序。

> **[TIME-09] 首轮共识比历史对齐更怕频道与横移同时抖动**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:131-152,167-175,219-234` FindEvidence；`src/OwTranslator.Core/Pipeline/TimelineAligner.cs:653-672` SamePlayerSlot、SameHistorySlot
> - **根因与触发路径**：1）新行以 Team、x=0 首现 → 2）第二帧 Unknown、x=20，行高 20，超过新候选阈值 15 → 3）同频道近似也不成立，前帧未确认项被替换。反复交替永远得不到首个 Seq。
> - **影响评估**：探针 channel_x_jitter=0，8 帧同名同文。相同图形进入历史后的横向容差却为 30 px。
> - **极致改造方案**：仅对同名同规范正文、可信玩家前缀、已知频道与 Unknown 配对，在唯一邻行或整体位移支持下扩至 `SameHistorySlot`。保留频道不确定标记，禁止作为上下文。
> - **回归验收用例**：8 帧间隔 250 ms 交替，期望 1 次提交且首证时间不变。两栏同句、两个明确不同频道和底部多一条重复应保持独立。

> **[TIME-10] 韩语辅音首轮交替时没有历史可供纠错**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:219-234` FindEvidence；`src/OwTranslator.Core/Pipeline/TimelineAligner.cs:594-607,686-701,721-784` SameHangulJamoSkeleton
> - **根因与触发路径**：1）同槽两帧在兼容辅音与带中性元音音节间交替 → 2）首轮只比较原文、规范化和 FormD 一字编辑 → 3）两个短串不匹配，历史分支的辅音骨架规则根本未执行。
> - **影响评估**：离线探针 jamo_first=0。已提交行的去重测试不能证明新行能进 Timeline。
> - **极致改造方案**：同一精确发送者、状态、频道和稳定位置时引入低优先级 `SameHangulJamoSkeleton`，短串要求第三帧回到一种实测拼写。保留实际观察到的原文，不合成昵称或正文。
> - **回归验收用例**：交替 ㅈㅅ 与 즈스 共 8 帧应产生 1 条。ㅈㅅ 与 ㄱㄱ、单辅音、跨位置及同帧双份均不得合并。

> **[TIME-11] 稳定的新词可能被永久当成旧词的单字抖动**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/TimelineAligner.cs:416-440` AlignRecentRows、594-607 IsVariantOf、627-636 IsOneEditFrom；`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:119-132` CompleteFrame
> - **根因与触发路径**：1）同名同槽先连续观测 heals → 2）唯一可见行换成 deals，两个词均为五个字母 → 3）任意单字母代换被视作历史变体，known 覆盖整行，后续没有候选。
> - **影响评估**：探针 one_letter=1。能证明算法区分不了这两种输入，无法仅凭截图证明第二句是真实新发言。昵称一字变体也有相近歧义。
> - **极致改造方案**：区分强匹配和弱匹配，`WeakMatch(seq, spelling, stableFrames, scrollEvidence)` 记录持久变化。优先用相邻锚点滚动、新增底槽、逐帧数量变化晋升。无滚动证据时保守去重，单列不确定计数。
> - **回归验收用例**：旧句→单帧错字→旧句仍只提交一次。加入明确滚动证据的合法近词应各提交一次。单槽无证据样本独立报告误合并率，不能同时要求无条件保留和零重译。

> **[TIME-12] 前驱不断换字会饿死已确认的后行**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:90-98,131-175,190-206` CompleteFrame、PublishConfirmedPrefix；`src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs:265,288-298` Schedule
> - **根因与触发路径**：1）每 250 ms 输入稳定首行、在 one 与 four 间交替的中行、稳定末行 → 2）中行不断替换成新的未确认候选，末行已确认却遇到首个未确认就 break → 3）20 帧后停止，推进 500 ms，末行才获准提交。
> - **影响评估**：探针 starved_before=1、starved_after=2、stable_age=5250 ms。免费模式剩余时间已为负，Schedule 将其直接置 Expired。450 ms 限制单个候选，未限制后行受阻时间。
> - **极致改造方案**：按受阻后行保留 `BlockedSince`，同槽前驱换字不续期。超过 450 ms 时保留已预订的那一次确认机会，结束后发布已确认后行；未决前驱若获证，沿用 BeforeSeq 补位。不得篡改 FirstObservedAt。
> - **回归验收用例**：用 ManualTimeProvider 和三行序列推进 20 帧，断言稳定末行在免费截止前恰好入队一次，交替中行不入队。补测中行及时稳定、清 Epoch、慢确认和正常滚屏。

> **[LIFE-13] 启动抛出未列举异常后，Auto 一直停在准备中**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Ocr/OneOcr/WorkerClient.cs:170-214` EnsureStartedAsync；`src/OwTranslator.Ocr/OcrRuntimeManager.cs:43-48` SelectEngine；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:392-402,425-430` WarmUpAsync
> - **根因与触发路径**：1）启动前置 NeedsStartup=false、Recovering → 2）launch 抛 InvalidOperationException 等过滤器外异常 → 3）槽释放但状态未改，后台热身任务失败，Auto 持续选择 Recovering，Poll 不会再次热身也不会识别。
> - **影响评估**：注入探针 unexpected_launch=Recovering/False。异常类型用替身构造，未证明真实系统会以该类型失败。自动监控可长期无输出，手动重检仍可恢复。
> - **极致改造方案**：在独占槽内给启动设置完成不变量 `finally { if (!ready && !retryPending) TransitionUnavailable(); }`，区分主动取消、可重试错误和进程级致命错误。宿主观察任务并发布固定原因码，禁止误记 ABI。
> - **回归验收用例**：launcher 抛指定异常，断言释放一次、Auto 下一 tick 选择 Win、强制 OneOCR 为不可用、重新检测可恢复。并行 Dispose 后不再发布 Ready。

> **[LIFE-14] 查找或复制超时和握手超时的重试次数不同**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Ocr/OneOcr/WorkerClient.cs:176-205,216-248,317-330` EnsureStartedAsync、ObserveAbortedLaunch；`src/OwTranslator.Ocr/OneOcr/RuntimeLocator.cs:30-69,113-127` Locate
> - **根因与触发路径**：1）首次启动用时超过限额 → 2）WaitAsync 返回时 pendingLaunch 尚未完成 → 3）terminal=true 导致第一次直接不可用。若超时发生在握手阶段则允许第二次。
> - **影响评估**：探针用 350 ms 替代 5 s，blocked_launch=1/OcrUnavailable/False。规格 §4.2 把查找、复制、握手都计入首次超时重试。当前分支保护了尚未返回的启动任务，不能直接并发重试。
> - **极致改造方案**：保留唯一启动所有者，`RetryPending = !launch.IsCompleted`。在总恢复预算内等待旧任务清理完成后再试一次，超出预算则明确报告原因并降级。把仍阻塞时允许提前降级写入规格。
> - **回归验收用例**：用手动时钟、启动屏障分别模拟 5 s 后立即退出、永久阻塞、首轮握手超时、连续两次超时。断言最大并发启动数为 1，晚到进程只回收一次，纯超时无指纹。

> **[LIFE-15] 切出演示模式后自动监控可能一直未启动**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.App/UI/MainWindow.xaml.cs:157-174,661,861-866` DashRunModeRadio_Checked；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:215-233,261-279,641-658` ConfigureAutoMonitoring
> - **根因与触发路径**：1）已同意并启用游戏自动监控，启动在无选区的演示模式 → 2）OnLoaded 计算 enabled=false → 3）切回游戏模式只更新配置，未创建自动轮询。反向切换时已有轮询继续空转。
> - **影响评估**：之后启动有合法锚点的游戏也可能没有 2.5 s 自动发现，直到再次保存体验设置或重启。
> - **极致改造方案**：将 `ReconcileAutoMonitorLocked(config)` 收口到宿主成功提交配置和首次启动完成处。用运行实例引用去重，继续尊重手动停止的 PID。
> - **回归验收用例**：虚拟时钟从未监控的 Demo 开始，切至 Game，推进一个轮询周期，断言只启动一次。往返切换后检查 timer 数量、手动停止抑制和退出无回调。

> **[LANG-16] 有明确主语种的混排消息未更新回话目标**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Parsing/LanguageDetector.cs:83-95` Analyze；`src/OwTranslator.Core/Parsing/OwChatParser.cs:18,44` Parse；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:486-491` AcceptCommit；`src/OwTranslator.Core/Translation/HybridTranslator.cs:45-46` TranslateAsync
> - **根因与触发路径**：1）识别到韩语句中夹一个英文英雄名 → 2）Analyze 得到 Mixed 和 Korean，但 Parse 只传 Mixed → 3）宿主只接受三种单一语种，后续翻译器补算主语种也不会回写。
> - **影响评估**：探针 mixed=Mixed primary=Korean。上一位为英语时，下一次按 F5 自动目标仍可能是英语。
> - **极致改造方案**：为 ParsedMessage、ChatMessage 增加内部 PrimaryLanguage，`auto = source == Mixed ? primary : source`。保留 SuppressAutoTargetLangUpdate、回声、无名和不确定语言门禁。
> - **回归验收用例**：前一位英语，随后两帧 Ana 뒤에 있어，断言自动目标韩语，SourceLang 仍为 Mixed。再测日英混排、汉韩歧义、补行和匿名消息。

> **[GEOM-17] 原生行框与可见墨迹的边界偏差超过门槛**｜级别：`P1`｜类型：`实机待验`
>
> - **精准定位**：`src/OwTranslator.Ocr/OneOcr/NativeEngine.cs:93-123` Recognize；`src/OwTranslator.Ocr/Imaging/OcrImagePreprocessor.cs:17-21,66-70` SampleAxis；`src/OwTranslator.Ocr/Imaging/BBoxNormalizer.cs:7-23` ToOriginal；`tests/OwTranslator.Ocr.Smoke/LabeledReplay.cs:79-130,187-200,228-254` EvaluateAsync
> - **根因与触发路径**：1）600×180 合成帧用 8 级亮度差确定墨迹半开框 → 2）原生输入恰为 900×270，取四点极值并按实际倍率回映 → 3）每行四边最大绝对差排序，第 54 个为 3.333 px。
> - **影响评估**：超标已复现，真实游戏影响待验。每行至少一边大于 1.5 px，左、上、右、下分别为 44、50、26、9 行，可重叠。原生框与墨迹不同，无法从现有数据把偏差唯一归因给模型、抗锯齿或四点外接。
> - **极致改造方案**：保留 `RawBox`。在原图局部估计笔画与背景，只有高置信度才生成 `InkBox` 供采样，行合并独立做 A/B。先用已知四角验证变换，再分离斜边外接误差和墨迹阈值敏感性。禁止按本批中位数硬裁。
> - **回归验收用例**：固定原门槛，用独立本地实机标注 ≥50 行和 501×251 奇数尺寸、1/1.5/2 倍、透明及亮底复测。分别报告四边、漏拆行、频道和精确解析，保留未通过结果。

> **[COLOR-18] 满框色票会把背景当作频道**｜级别：`P1`｜类型：`实机待验`
>
> - **精准定位**：`src/OwTranslator.Ocr/Imaging/ChannelColorSampler.cs:13-40,43-60` Sample、Classify；`src/OwTranslator.Core/Parsing/OwChatParser.cs:19-35` Parse；`src/OwTranslator.Core/Parsing/LineMerger.cs:173-193` AreAdjacent
> - **根因与触发路径**：1）整框统计所有高饱和亮像素 → 2）100 个队伍色像素被 200 个全局色背景像素压过 → 3）返回 All，置信度 0.667。完整玩家分支按频道开关处理，不使用该置信度。
> - **影响评估**：合成色块已有反例。实战中可能导致错色、关闭频道时误杀、同句上下行不同色断开，发生率未知。
> - **极致改造方案**：优先比较局部梯度或笔画掩码内外的色票比例，减去背景基线。`Vote(ink) - λ * Vote(ring)`。证据不足保留不确定状态，禁止仅凭颜色放行新消息。
> - **回归验收用例**：以真实笔画覆盖率、透明度和亮背景分层，同一行切换背景，统计混淆矩阵、Unknown 率及禁用频道误判，OneOCR 频道 ≥98%、WinOCR ≥96%。

> **[PARSE-19] 横向合并不使用竖向的地图招牌判断**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Parsing/LineMerger.cs:39-58,85-108,196-216` MergeHorizontal、IsMapSign、Join；`src/OwTranslator.Core/Parsing/ChatLinePrefixRecognizer.cs:88-131` Recognize
> - **根因与触发路径**：1）一条完整玩家行右侧紧跟同色地图文字 → 2）水平间隔符合 1.8 倍行高限制，招牌不属于强前缀 → 3）Join 拼为同一正文。竖向相同文字则会检查两个固定招牌。
> - **影响评估**：离线探针 horizontal_sign_attached=True，地图文字被归到玩家名下。实战占比未知，单独的无前缀行仍按游戏模式过滤。
> - **极致改造方案**：共用 `CanAttachContinuation(block, tail, axis)`，统一现有招牌规则，进一步要求行基线、字高、列间隔与多帧同步移动证据。对不明确的尾行先分离，保留玩家原始正文。
> - **回归验收用例**：同色两框 [0,100) 和 [110,260)，高度 20，尾框分别为 ON THE AIR、正常英语续句。横向和竖向都只合并正常续句。带完整前缀的同名正文不得删除。

> **[LIFE-20] 占槽后调度前出现异常会卡住同一引擎**｜级别：`P1`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:392-409` Poll、466-472 ObserveAsync；`src/OwTranslator.Ocr/Capture/IScreenCapturer.cs:36-40` DisplayGeneration
> - **根因与触发路径**：1）引擎 Ready，activeTicks.Add 成功 → 2）构造 selection 或检查许可时抛宿主会捕获的异常 → 3）未调度 ObserveAsync 就进入 DeferDesktopCapture，因此 finally 无人移除该引用。
> - **影响评估**：一次前置异常就可让后续所有同实例 Add 返回 false。生产 DisplayGeneration 当前是 Interlocked.Read，未见其自然抛错，结论限于可注入的异常路径。
> - **极致改造方案**：先读取会失败的元数据，再占槽。或 `using var lease = TryReserve(engine)`，只有任务创建成功后才转交所有权，原线程异常路径回收。
> - **回归验收用例**：假 IScreenCapturer 首次读取 DisplayGeneration 抛 InvalidOperationException，后续正常。推进 500 ms 加一个 tick，断言同引擎恢复抓屏且最多在途一个。

> **[LIFE-21] 退出只等待剪贴板，未提供可验证的宿主收尾点**｜级别：`P2`｜类型：`架构债`
>
> - **精准定位**：`src/OwTranslator.App/App.cs:27-32` RunMainWindow；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:107,196,225,394-402,847-885` Dispose、FinishOcrShutdownAsync；`src/OwTranslator.Ocr/OneOcr/WorkerClient.cs:238-249,323,366-377` StopAsync
> - **根因与触发路径**：1）关闭 UI 后宿主发起取消 → 2）OcrShutdown 仅覆盖 lifetime、当前 Worker 和重检信号，监控、通知和 Tick 没有统一等待 → 3）程序只给剪贴板 2 s。
> - **影响评估**：无法在 Dispose 返回时证明所有循环已退出。Job 实测正常回收，没有证据说明必然残留进程。阻塞指纹写入本来就不应拖住退出。
> - **极致改造方案**：建立 `ShutdownCompletion`，分离停止接单与限时收尾。保留运行任务引用，在锁外合并等待，卡死 WinRT 与指纹写入保留独立所有权，超时仅记阶段枚举。
> - **回归验收用例**：逐个阻塞监控、重检、通知、剪贴板与 WinRT，断言 Dispose 幂等、停收后无新写入、正常任务收齐、超时路径有界。重复进出 100 次测句柄趋势和 Job 退出信号。

> **[TIME-22] 同名候选整屏不匹配时反复分解字符串**｜级别：`P2`｜类型：`性能瓶颈`
>
> - **精准定位**：`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:119-155,219-234` FindEvidence；`src/OwTranslator.Core/Pipeline/TimelineAligner.cs:258-282,395-445,524-539,686-691` FindOverlap、IsOneLetterEdit
> - **根因与触发路径**：1）交替两批同名、同频道但数字不同的 N 行 → 2）无匹配时 previousIndex 不推进，逐行扫描 N 个候选 → 3）每对重新 FormD 与 Rune 数组化。
> - **影响评估**：30 次循环单线程分配均值，5 行 10,985 B，40 行 475,313 B，120 行 4,130,761 B。构造的最差候选形态约 O(N²·L)，L 为文本长度。已提交历史上限 40 不限制未确认候选。
> - **极致改造方案**：按每帧和候选缓存 `EvidenceKey(Sender, Status, Channel, Normalized, RuneCount)`，精确索引保存升序出现位置，近似分支再惰性分解，每行最多一次。先复用再考虑池化。
> - **回归验收用例**：固定输入、先热身，比较 5/40/120 行的中位分配、每帧时长、逐条 Seq 和重复数。40 行以降低 70% 为实验目标。保留 ChatReplayTests.cs:140 的不同场景。

> **[OBS-23] 传输健康面板未绑定策略版本**｜级别：`P2`｜类型：`实证缺陷`
>
> - **精准定位**：`src/OwTranslator.Core/Translation/PolicyGate.cs:169-201,239-260` RecordDiagnostic；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:149-170,645-657` Diagnostics.Record、OnProviderObserved；`src/OwTranslator.App/Runtime/RuntimeStatus.cs:10-21` ProviderHealth
> - **根因与触发路径**：1）旧请求已通过返回检查 → 2）策略切换，或旧任务在传输异常路径结束 → 3）诊断只按 provider 更新，未校验 generation，切换时也没有清旧健康值。
> - **影响评估**：新目标可能显示上一个目标的 HTTP 状态或耗时。未发现这条路径能把旧译文插入 Timeline。
> - **极致改造方案**：给内存路由加 `generation`，保持四字段诊断对象不变。在宿主锁内对照当前代际，策略切换清对应 ProviderHealth。
> - **回归验收用例**：暂停旧诊断回调，更新策略并写入新状态后释放。旧诊断不得覆盖新面板，普通外观变更不清空健康值。

> **[SPEC-24] 补行使用视觉顺序，规格仍要求 Seq 递增**｜级别：`P3`｜类型：`架构债`
>
> - **精准定位**：`docs/superpowers/specs/2026-12-10-ow-translator-design.md:102-105`；`src/OwTranslator.Core/Pipeline/TimelineAligner.cs:541-559` Append；`src/OwTranslator.Core/Models/ChatMessage.cs:33-34` DisplayOrder；`src/OwTranslator.Core/Pipeline/OverlayLineBuffer.cs:27-35` Add
> - **根因与触发路径**：1）先确认上下两行 → 2）中间补行取得 Seq=3 和位置 1.5 → 3）按 DisplayOrder 展示得到 1、3、2。
> - **影响评估**：探针 insert_order=1,3,2。PipelineCoordinatorTests.cs:56-75 明确要求屏幕顺序。旧规格会把正确补行误报为乱序。
> - **极致改造方案**：保留不可变提交 ID，更新验收为 `DisplayOrder[i] < DisplayOrder[i+1]`，同时校验 Seq 唯一、补行不改变最新说话人。
> - **回归验收用例**：两种回包顺序及容量为 1、2、3 的补行，均断言最高视觉位置保留。

> **[SPEC-25] 隐私说明与解析矩阵需要统一口径**｜级别：`P3`｜类型：`架构债`
>
> - **精准定位**：`README.md:43,137`；`src/OwTranslator.App/UI/PrivacyNoticeWindow.xaml:36-40`；`src/OwTranslator.Core/Parsing/OwChatParser.cs:23-51` Parse；`tests/OwTranslator.Core.Tests/ParserTests.cs:215-224` FilterMatrix；`src/OwTranslator.Core/Translation/ProxyHttpClientFactory.cs:11-25` ValidateApiBase
> - **根因与触发路径**：1）用户根据首启说明理解传输范围 → 2）实际存在明文 HTTP 本机回环例外，解析矩阵也对强残留、歧义和系统行分别处理 → 3）README 用一条绝对承诺概括了不同分类。
> - **影响评估**：审查者无法从现有文档推出所有类别的期望状态。属于契约核对，没有实测敏感字段离机。
> - **极致改造方案**：以用户要求的严格边界为准，游戏残损行仅用于本地对齐，另设 `MayTranslateRemotely` 与 `MayUseAsContext`，不依赖 Pending 代替授权。同步规格、隐私页及矩阵。
> - **回归验收用例**：用内存替身按类别断言本地保留、可译和可作上下文三个独立结果，核对回环与远端说明。保留完整玩家正文与匿名占位的显示契约。

**关键路径的正向核对与适用范围**

| 链路 | 代码证据 | 审查结论 |
|---|---|---|
| 策略锁和 CTS | `src/OwTranslator.Core/Translation/PolicyGate.cs:45-69,128-159,165-201,220-230,323-365`；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:627-661` | 写锁换快照，宿主退出两层锁后调用 retire。读锁内校验、链接、启动 SendAsync，锁外等待与诊断。outstanding 在取得客户端后增加，取消等待后由 Drain 等到真实任务结束再减。正常路径未发现旧 CTS 被提前释放的证据。同步建 handler、SendAsync 返回 Task 前及同步 Cancel 回调均能延长调用，不承诺无饥饿。永不完成的 handler 仍持有租约。用屏障分开测写锁等待、取消返回及真实释放。 |
| 双代际 | `src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs:105-140,144-185,224-251,296-304,319-380`；`src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:65-76,114-119,195-203` | 帧按实例、捕获代、Epoch、时序复核。解析可在锁外完成，提交仍检查预订帧和代际。队列出队、RunAsync 和接纳使用策略与 Epoch。F7 暂停只作废未确认帧，允许已提交翻译完成。若再强制每次回填匹配捕获代，会丢掉保留历史中的译文。清历史会清队列、上下文、历史与 HUD，运行槽等物理任务返回才释放。 |
| Worker | `src/OwTranslator.Ocr/OneOcr/JobObjectGuard.cs:53-108`；`src/OwTranslator.Ocr/OneOcr/WorkerHost.cs:43-70`；`src/OwTranslator.Ocr/OneOcr/WorkerClient.cs:94-168,278-330`；`src/OwTranslator.Ocr/OneOcr/PipeProtocol.cs:45-68,88-104` | 创建进程时绑定 Job。请求限 16 MiB、响应 2 MiB，先读完整包再丢弃错误 ID。取消时销毁流，EOF 后重听。重连持有唯一槽，连续两次强制替换会话降级，成功识别才清计数。500 ms 自重连任务开始算，不能理解为按键到子进程退出的硬上界。 |
| WinOCR | `src/OwTranslator.Ocr/WinOcr/WindowsMediaOcrEngine.cs:30-57,72-139`；`src/OwTranslator.Ocr/WinOcr/WinRtOcrBackend.cs:49-65`；`src/OwTranslator.Ocr/OcrRuntimeManager.cs:54-80` | 2 s 后启动取消，500 ms 同时等待任务与取消回调。若仍阻塞，busy 不释放，刷新只挂 pendingUpdate。切换另一实例可恢复；切回原实例仍停滞符合规格。未观察到同实例重入。 |
| 采集 | `src/OwTranslator.Ocr/Capture/BitBltScreenCapturer.cs:26-50`；src/OwTranslator.Ocr/Capture/Win32WindowMonitor.cs:12-47,77-104；`src/OwTranslator.Ocr/Capture/WindowOcclusionChecker.cs:22-74`；src/OwTranslator.Ocr/Capture/Win32CaptureDesktop.cs:8-34 | 前后台、进程、客户区、显示代及遮挡双检，显示器间空洞另验。DIB 顶向下，GDI 在 finally 恢复和释放。两次观测间短暂覆盖又撤销的 ABA 情况无法由两个相等快照排除，属规格 §3.2 已声明的桌面采集限制。测试仅用本地合成窗口，失配丢帧，不能证明绝对原子。 |
| 关闭 | `src/OwTranslator.App/UI/MainWindow.xaml.cs:224-257`；`src/OwTranslator.App/UI/TrayIconService.cs:117-125`；`src/OwTranslator.App/UI/ReplyBarWindow.xaml.cs:70-85`；`src/OwTranslator.App/Runtime/GlobalHotkeyManager.cs:245-265` | 关闭到托盘故意继续运行，真正退出才解绑消息、定时器、热键与托盘。热键注销返回码受检查，Dispose 没有保证所有 OS 调用必然成功。持续句柄趋势尚待测量。 |
| 自译与语言 | `src/OwTranslator.Core/Parsing/SelfEchoFilter.cs:22-80`；`src/OwTranslator.Core/Parsing/LanguageDetector.cs:63-95,120-135`；`src/OwTranslator.Core/Parsing/HeroNames.cs:53,66-70` | 同源单调时钟、闭区间 0–10,000 ms、FIFO 5 条、NFKC 折空白，gg/c9 保留。未绑定至少四个非空白字符；已绑定还接受辅音骨架，和规格字面精确匹配存在差异，已有 `SelfEchoFilterTests.cs:209` 契约。纯汉字「回復」默认按中文处理，不能把解析文本正确等同于翻译成功。「士兵:76」对照识别为 VoiceWheel。 |

**维度 5 的控制与验收证据**

| 范围 | 逐行核对到的实现 | 可签收范围与后续验收 |
|---|---|---|
| 数据去向 | `src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs:254-298,357-360,392-400`；`src/OwTranslator.Core/Translation/TranslationRequest.cs:8-20`；`src/OwTranslator.Core/Translation/OpenAiCompatibleTranslator.cs:87-105,122-141`；`src/OwTranslator.Core/Translation/HybridTranslator.cs:48-69` | 入站请求取 message.Body。历史记录与 AI 短上下文是两份集合。前者上限 100、内存保存，不序列化为请求；后者最多 3 条，每条 ≤512 个 UTF-16 单元，年龄严格小于 60 s，可含符合条件的玩家中文正文。免费回退清空上下文，LocalOnly 查完词典即停。截图在本机 Worker 管道内传递。手打人名仍属于正文。 |
| 网络与探测 | `src/OwTranslator.Core/Translation/ProxyHttpClientFactory.cs:11-59`；`src/OwTranslator.Core/Translation/PolicyGate.cs:128-155,302-320`；`src/OwTranslator.Core/Translation/HybridTranslator.cs:72-85`；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:733-741` | 自定义地址校验 HTTPS 或列明的本机 HTTP，回环关闭代理，禁自动跳转、禁通用 Cookie。Bing 有固定页面与 POST 路由，见 `src/OwTranslator.Core/Translation/EdgeFreeTranslator.cs:42-101,114-139`。草稿探测使用独立策略与宿主生命周期，内容固定，只测单一主通道。未验证 DNS、系统代理的实际出口、在线服务和第三方日志。 |
| 日志与异常 | `src/OwTranslator.Core/Translation/PolicyGate.cs:239-264`；`src/OwTranslator.Core/Translation/ITranslatorDiagnostics.cs:5-10`；`src/OwTranslator.Core/Translation/RemoteTranslator.cs:51-55`；`src/OwTranslator.App/App.cs:35-37` | 生产诊断只构造主机、白名单路径、状态、耗时，类型与结果在内存中路由。MyMemory、Google 的网络请求本身使用查询参数，诊断不复制查询串。生产 Trace 调用记录异常类型。不能由此证明系统及所有异常对象无敏感信息。 |
| 界面与测试数据 | `src/OwTranslator.App/UI/MainWindow.xaml.cs:1381,1392,1412,1502`；`src/OwTranslator.App/UI/CalibrationOverlayWindow.xaml.cs:202`；`tests/OwTranslator.Ocr.Smoke/LabeledReplay.cs:217-226,265-266` | 上述界面分支直接显示异常消息。建议统一为操作码和固定文案，隔离底层文本。回放工具会打印合成识别文本和坐标，仅适合合成夹具。未来真机验收另设只输出聚合计数、时延与误差分位的本地模式。 |
| 落盘与恢复 | `src/OwTranslator.Core/Models/AppConfig.cs:55-71,116`；`src/OwTranslator.Core/Storage/ConfigStore.cs:29-105,190-205,280-297,386-405`；`src/OwTranslator.Core/Storage/AtomicJsonFile.cs:13-76,191-205` | Key 和自定义端点按 CurrentUser 保护。无法解密时保留密文，Key 可为空，端点不可读时阻止 AI，允许的免费回退仍受配置控制。校验失败的配置走加密备份、回读核对再处置原件；超过 1 MiB 直接用默认值并提示。临时文件同目录独占新建、刷盘再移动。未现场量验目录 ACL。 |
| 词典与剪贴板 | `src/OwTranslator.Core/Translation/GlossaryStore.cs:91-126,146-169`；`src/OwTranslator.Core/Storage/AtomicJsonFile.cs:87-156`；`src/OwTranslator.App/Runtime/AppRuntimeHost.cs:796-803`；src/OwTranslator.App/Reply/Win32ReplyClipboard.cs:103-155 | 导入入口限制 2 MiB，整批校验，先存盘再换快照；导出核对规范路径、实际路径与托管区。剪贴板为四种格式放置四字节零值，记录回声与 Flush 成功分开。跨设备云同步效果未验证。 |
| 发布 | `scripts/publish-portable.ps1:24-59,61-96`；`scripts/audit-release.ps1:15-52,92-112,188-233,235-311,322-368`；`src/OwTranslator.App/Program.cs:8-12,28-36` | 发布锁、独立暂存、SHA-256 清单、ZIP 对照、依赖和调试表检查、通过后替换与异常回滚。两次复核均扫描索引与 20 个可达树。目录和 ZIP 相符，清单取自本机同一目录，可证明内部一致性。不能据此证明与 HEAD 来源一致、所有内容无密钥或私有组件分发资格。发布前另做独立来源核验与只报类别的内容合规检查。 |

特别保留规格差异记录。旧规格 §3.2 的过滤表与 README:43,137 对无前缀、系统消息和残损行的描述不同，以本轮红线为验收上限。热键以 `src/OwTranslator.Core/Models/AppConfig.cs:119-120` 和 README:81-84 一致的 F5 回话、F6 校准、F7 暂停、F8 显隐为准。

### 3. 端到端性能与延迟极致优化清单

只量化本轮读到的识别与时序路径。以下以 501×251、原图紧排列、1.5× 计算。字节数是数组有效载荷，不含对象头。冒烟夹具有 12 B 行填充，不能混用两个口径。

| 位置 | 当前分配 | 改造手法 | 预期收益与约束 |
|---|---|---|---|
| `src/OwTranslator.App/Runtime/AppRuntimeHost.cs:296-303,392-402`；`src/OwTranslator.Ocr/OcrPatrol.cs:28-35`；src/OwTranslator.Ocr/Capture/Win32CaptureDesktop.cs:10-33 | 先抓后判，宿主周期 50 ms，非每 250 ms 才抓。每次建 DC、DIB 和 503,004 B 数组 | 先做无图门禁，再以引擎独占租约复用 DIB 和定长缓冲；跨显示代销毁，释放线程与 GDI 所有者一致 | 连续空槽理论上限 20 次/s，单是托管像素约 9.59 MiB/s。真实频率受 OCR 占槽影响。不得移除前后双检 |
| `src/OwTranslator.Core/Models/CaptureFrame.cs:14-39`；`src/OwTranslator.Ocr/OneOcr/PipeProtocol.cs:27-42,45-67` | 请求头 32 B，收端再分配 stride×height，构造帧逐像素修正 Alpha | 先将所有权改成 `FrameLease + Memory<byte>[..validLength]`，热身后同尺寸复用。IPC 只写有效切片。不能把超长池数组直接传给现构造器 | 每个识别帧可省约 491 KiB 接收分配。最后一次异步读写、采色或原生操作完成后才可清零归还 |
| `src/OwTranslator.Ocr/Imaging/OcrImagePreprocessor.cs:24-61`；`src/OwTranslator.Ocr/OneOcr/NativeEngine.cs:96-129` | 每次生成 752×377×4 = 1,134,016 B 和横轴插值表 | 进程内按尺寸缓存插值表与一块工作图，解除固定后才复用。WinRT 卡死的工作图不归还 | 4 帧/s 时约 4.33 MiB/s 像素分配可移除。先逐字节对比输出 |
| `src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs:219-234`；`src/OwTranslator.Core/Pipeline/TimelineAligner.cs:686-701` | 同名未命中 40 行实测每轮 475,313 B | TIME-22 的逐行缓存、精确索引与惰性编辑比较 | 目标 ≤143 KiB/轮，仍需跑重复发言和错字回放 |
| `src/OwTranslator.Ocr/Imaging/ChannelColorSampler.cs:15-38`；`src/OwTranslator.Core/Pipeline/PixelDiffDetector.cs:8-24` | 计数栈分配，签名标量，循环未见大数组 | 保留基线，新加掩码按行计算 | 优化正确性，不能把这两项算成已经省下的 LOH |

**实测与目标**

| 数据源 | 当前结果 | 判断 |
|---|---|---|
| 本轮 Release 原生冒烟，501×251，10 次 | 启动 972.3 ms。纯 IPC P50/P95 为 0.181/1.310 ms。含 IPC、预处理与识别的 OneOCR 为 89.373/101.808 ms | 纯 IPC 已包含在第二项。样本少，最近秩 P95 就是最大值。未测 WPF 主程序工作集或游戏 FPS |
| 单次 Worker 被终止 | t_fault 23.4、t_ready 651.4、t_next_sent 652.1、t_next_returned 778.5 ms | 同一次故障的累计时标，不能相加。父进程退出联动通过 |
| 混合故障 | t_fallback_ready 629.1、t_fallback_returned 744.2 ms | 本次已降级并确认隔离指纹。上述数值均来自本机小样本 |
| 56 条 OneOCR，倍率 1/1.5/2 | 几何 P95 为 3.000/3.333/3.000 px。精确解析 55/56、56/56、56/56。频道均为 56/56 | 三档几何均失败。主门槛只看 1.5× |
| 56 条 WinOCR，相同倍率 | P95 为 101/71/48.5 px。精确解析 0/56、5/56、10/56。频道均为 56/56 | 只安装并选中 zh-Hans-CN。识别器每帧至多选前三个可用包，四包齐全后仍须轮换优先级 |

**几何误差的可复算样本。** 本轮 1.5× 四边有符号中位数为 L −2.000、T −2.333、R +1.333、B +0.667 px。第 3 帧（从 0 计）韩文行原生左侧两个顶点 x 均为 28，原图左边为 28/1.5 = 18.667，墨迹左边为 22，故左偏 3.333。两点同 x，该边无倾斜外接增量。不能把这例归咎于奇数尺寸、颜色采样取整或双重缩放。第 3、4、12 帧韩文和第 8 帧日文共四条达到 3.333，恰好覆盖第 54 名。原始误差见附录。

**延迟路径。** 从屏幕出现到开始采集的等待 W，与首证到终态的时钟分开记录。按 `src/OwTranslator.Core/Pipeline/AdaptivePatrolScheduler.cs:66-96` 和 `src/OwTranslator.Ocr/Capture/BitBltScreenCapturer.cs:35-48`，活跃态以 250 ms 为扫描间隔，空闲变动的亮带探测间隔 150 ms，未命中时约 750 ms 盲检。固定签名盲区见 OCR-07。引擎占槽、前台门禁、操作系统调度可进一步推迟。测量公式为

```text
画面出现至首个译文字形 ≈ W + max(首帧处理, 250 ms) + tick 对齐
                     + 确认帧处理 + 前驱等待 + 排队 + 翻译 + Dispatcher/呈现
```

首帧耗时和确认间隔重叠。两次处理都短于 250 ms 时，用本机单帧 P50 作演算，从首证到确认约 250 + 89 = 339 ms，另加抓屏、解析与调度。WPF 入口淡入 120 ms（`src/OwTranslator.App/UI/TranslationOverlayWindow.xaml.cs:236-249`），首个可见字形与完全不透明分开测。W、网络、排队和显示未实测，不能把分位数相加称为实测 P95。免费截止 4,000 ms，默认 AI 加免费回退 7,500 ms，剩余 ≤300 ms 不再派发。先消除 TIME-12 的秒级等待、OCR-07 的漏采，再测将确认间隔从 250 降至 200 ms 的实验，理想节约上限约 50 ms，代价是更多 OCR 和更高重复风险。以首证至本地命中 OneOCR ≤550 ms、WinOCR ≤700 ms 和远程 P50 ≤1.6 s、P95 ≤2.6 s 为待验目标。

### 4. 分阶段落地执行计划

| 阶段 | 前置条件与实施顺序 | 风险与通过条件 | 验证命令 |
|---|---|---|---|
| Phase 1 止血 | 固定基线与可控屏障，处理 UI-01/02/04、HUD-03、EPOCH-05、LIFE-13/14/15/20、OBS-23 和 SPEC-25 | 高。禁止跨 COM 持有宿主锁。旧回调零提交、可见 HUD 零交集、启动与降级有终态 | A、B、D |
| Phase 2 识别准确率 | Phase 1 后先修 TIME-12，再处理 OCR-06/07/08、TIME-09/10/11、LANG-16、GEOM-17、COLOR-18、PARSE-19、SPEC-24 | 高。逐项开关做同帧回放。对旧行、合法同句、系统行与多列计算混淆。保留原误差口径。AI 质量专项留到维度 3 | A、C |
| Phase 3 分配与延迟 | 冻结第 2 阶段输出，先做 TIME-22 和插值表，再引入帧租约与复用 DIB | 中高。取消后提前归还会破坏帧所有权。逐像素、逐 Seq、故障关闭与固定输入分配比较都要通过 | A、B、C、附录探针 |
| Phase 4 收尾与压测 | 完成 LIFE-21，再把 UI 快照投递、监控会话、行匹配分别抽成内部对象，保留原公开入口 | 中。8 小时本机记录线程、句柄、私有工作集和延迟分桶，覆盖暂停、重启、跨屏、重检与关闭。游戏和系统矩阵独立签收 | A 至 D，再做实机验收 |

以下各行从仓库根目录独立执行。A 在现有还原缓存上执行并构建当前代码；B、C 使用这次构建的 exe；D 检查既有两套包，未重新发布。

```powershell
# A
dotnet test OwTranslator.sln -c Release --no-restore --verbosity quiet
# B
./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe ./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe
# C
./tests/OwTranslator.Ocr.Smoke/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.Ocr.Smoke.exe --labeled-replay ./src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe
# D
pwsh -NoProfile -File scripts/audit-release.ps1 -ReleaseDir dist/OWTranslator-win-x64 -ZipPath dist/OWTranslator-win-x64.zip -ExpectedManifestPath dist/OWTranslator-win-x64/release-manifest.json
pwsh -NoProfile -File scripts/audit-release.ps1 -ReleaseDir dist/OWTranslator-win-x64-self-contained -ZipPath dist/OWTranslator-win-x64-self-contained.zip -ExpectedManifestPath dist/OWTranslator-win-x64-self-contained/release-manifest.json
```

### 5. 实际审阅文件清单与未覆盖盲区声明

先读规格与 README。逐行读完下列 92 个文件，其中包含本次 `rg --files src -g '*.cs'` 枚举的全部 80 个生产 C# 文件。列举仅表示已读，分析范围限于维度 1、2、5。

<details>
<summary>展开逐文件清单</summary>

```text
README.md
docs/superpowers/specs/2026-12-10-ow-translator-design.md
scripts/audit-release.ps1
scripts/publish-portable.ps1
src/OwTranslator.App/App.cs
src/OwTranslator.App/Overlay/DisplayWorkAreaProvider.cs
src/OwTranslator.App/Overlay/OverlayLayoutCalculator.cs
src/OwTranslator.App/OwTranslator.App.csproj
src/OwTranslator.App/Program.cs
src/OwTranslator.App/Reply/ReplyBarController.cs
src/OwTranslator.App/Reply/Win32ForegroundWindowService.cs
src/OwTranslator.App/Reply/Win32ReplyClipboard.cs
src/OwTranslator.App/Runtime/AppRuntimeHost.cs
src/OwTranslator.App/Runtime/GameWindowLocator.cs
src/OwTranslator.App/Runtime/GlobalHotkeyManager.cs
src/OwTranslator.App/Runtime/RuntimeStatus.cs
src/OwTranslator.App/Runtime/SingleInstanceGuard.cs
src/OwTranslator.App/Runtime/StartupRegistration.cs
src/OwTranslator.App/UI/CalibrationOverlayWindow.xaml.cs
src/OwTranslator.App/UI/MainWindow.xaml.cs
src/OwTranslator.App/UI/OwLogoMark.xaml.cs
src/OwTranslator.App/UI/PrivacyNoticeWindow.xaml
src/OwTranslator.App/UI/PrivacyNoticeWindow.xaml.cs
src/OwTranslator.App/UI/ReplyBarWindow.xaml.cs
src/OwTranslator.App/UI/ThemeManager.cs
src/OwTranslator.App/UI/TranslationOverlayWindow.xaml.cs
src/OwTranslator.App/UI/TrayIconService.cs
src/OwTranslator.App/UI/Win32WindowStyles.cs
src/OwTranslator.Core/Models/AppConfig.cs
src/OwTranslator.Core/Models/CaptureFrame.cs
src/OwTranslator.Core/Models/ChatMessage.cs
src/OwTranslator.Core/Models/RectD.cs
src/OwTranslator.Core/OwTranslator.Core.csproj
src/OwTranslator.Core/Parsing/ChatLinePrefixRecognizer.cs
src/OwTranslator.Core/Parsing/HeroNames.cs
src/OwTranslator.Core/Parsing/LanguageDetector.cs
src/OwTranslator.Core/Parsing/LineMerger.cs
src/OwTranslator.Core/Parsing/OwChatParser.cs
src/OwTranslator.Core/Parsing/SelfEchoFilter.cs
src/OwTranslator.Core/Parsing/SystemMessageFilter.cs
src/OwTranslator.Core/Pipeline/AdaptivePatrolScheduler.cs
src/OwTranslator.Core/Pipeline/MultiFrameConsensus.cs
src/OwTranslator.Core/Pipeline/OverlayLineBuffer.cs
src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs
src/OwTranslator.Core/Pipeline/PixelDiffDetector.cs
src/OwTranslator.Core/Pipeline/TimelineAligner.cs
src/OwTranslator.Core/Storage/AtomicJsonFile.cs
src/OwTranslator.Core/Storage/ConfigStore.cs
src/OwTranslator.Core/Translation/CircuitBreaker.cs
src/OwTranslator.Core/Translation/EdgeFreeTranslator.cs
src/OwTranslator.Core/Translation/FallbackFreeTranslator.cs
src/OwTranslator.Core/Translation/GlossaryEngine.cs
src/OwTranslator.Core/Translation/GlossaryStore.cs
src/OwTranslator.Core/Translation/GoogleFreeTranslator.cs
src/OwTranslator.Core/Translation/HybridTranslator.cs
src/OwTranslator.Core/Translation/ITranslatorDiagnostics.cs
src/OwTranslator.Core/Translation/LruCache.cs
src/OwTranslator.Core/Translation/MyMemoryTranslator.cs
src/OwTranslator.Core/Translation/OpenAiCompatibleTranslator.cs
src/OwTranslator.Core/Translation/PolicyGate.cs
src/OwTranslator.Core/Translation/ProxyHttpClientFactory.cs
src/OwTranslator.Core/Translation/RemoteTranslationSession.cs
src/OwTranslator.Core/Translation/RemoteTranslator.cs
src/OwTranslator.Core/Translation/TranslationRequest.cs
src/OwTranslator.Ocr/Capture/BitBltScreenCapturer.cs
src/OwTranslator.Ocr/Capture/IScreenCapturer.cs
src/OwTranslator.Ocr/Capture/Win32CaptureDesktop.cs
src/OwTranslator.Ocr/Capture/Win32WindowMonitor.cs
src/OwTranslator.Ocr/Capture/WindowOcclusionChecker.cs
src/OwTranslator.Ocr/IOcrEngine.cs
src/OwTranslator.Ocr/Imaging/BBoxNormalizer.cs
src/OwTranslator.Ocr/Imaging/ChannelColorSampler.cs
src/OwTranslator.Ocr/Imaging/OcrImagePreprocessor.cs
src/OwTranslator.Ocr/Imaging/TextPresenceHeuristic.cs
src/OwTranslator.Ocr/OcrPatrol.cs
src/OwTranslator.Ocr/OcrRuntimeManager.cs
src/OwTranslator.Ocr/OneOcr/JobObjectGuard.cs
src/OwTranslator.Ocr/OneOcr/NativeEngine.cs
src/OwTranslator.Ocr/OneOcr/PipeProtocol.cs
src/OwTranslator.Ocr/OneOcr/RuntimeLocator.cs
src/OwTranslator.Ocr/OneOcr/WorkerClient.cs
src/OwTranslator.Ocr/OneOcr/WorkerHost.cs
src/OwTranslator.Ocr/OneOcr/WorkerProcess.cs
src/OwTranslator.Ocr/OwTranslator.Ocr.csproj
src/OwTranslator.Ocr/WinOcr/IWinRtOcrBackend.cs
src/OwTranslator.Ocr/WinOcr/WinRtOcrBackend.cs
src/OwTranslator.Ocr/WinOcr/WindowsMediaOcrEngine.cs
src/OwTranslator.Ocr/WinOcr/WindowsOcrLineFusion.cs
tests/OwTranslator.Core.Tests/OwTranslator.Core.Tests.csproj
tests/OwTranslator.Ocr.Smoke/LabeledReplay.cs
tests/OwTranslator.Ocr.Smoke/OwTranslator.Ocr.Smoke.csproj
tests/OwTranslator.Ocr.Smoke/Program.cs
```

</details>

**局部查阅与待审范围。** 测试套件全量执行，未逐行读完全部测试。重点抽查了 PipelineCoordinatorTests 第 56–112 行的补行和静态慢帧、ParserTests 第 212–229 行矩阵，按测试名称核对 WorkerClientTests、WindowsMediaOcrTests、PolicyGateTests、AppRuntimeHostTests、ChatReplayTests、TimelineTests、WindowInteractionTests、ReplyBarControllerTests、SelfEchoFilterTests 等覆盖的场景。脚本 test-release-audit.ps1 只查了部分断言，没有重跑 README 的 15 项负向夹具。旧 dist 回放日志只抽取统计行，本报告数据以当前构建为准。

<details>
<summary>展开未完整阅读的测试源码与其他生产文件</summary>

```text
src/OwTranslator.App/Resources/app.ico
src/OwTranslator.App/Themes/DarkColors.xaml
src/OwTranslator.App/Themes/DarkTheme.xaml
src/OwTranslator.App/Themes/LightColors.xaml
src/OwTranslator.App/UI/CalibrationOverlayWindow.xaml
src/OwTranslator.App/UI/MainWindow.xaml
src/OwTranslator.App/UI/OwLogoMark.xaml
src/OwTranslator.App/UI/ReplyBarWindow.xaml
src/OwTranslator.App/UI/TranslationOverlayWindow.xaml
src/OwTranslator.App/app.manifest
src/OwTranslator.Core/Resources/ow-glossary.json
tests/OwTranslator.Core.Tests/AppRuntimeHostTests.cs
tests/OwTranslator.Core.Tests/ChatReplayTests.cs
tests/OwTranslator.Core.Tests/ConfigStoreTests.cs
tests/OwTranslator.Core.Tests/GeometryTests.cs
tests/OwTranslator.Core.Tests/GlobalHotkeyParserTests.cs
tests/OwTranslator.Core.Tests/GlossaryTests.cs
tests/OwTranslator.Core.Tests/LanguageDetectorTests.cs
tests/OwTranslator.Core.Tests/LineMergerTests.cs
tests/OwTranslator.Core.Tests/ManualTimeProvider.cs
tests/OwTranslator.Core.Tests/OcrImagingTests.cs
tests/OwTranslator.Core.Tests/OcrPatrolTests.cs
tests/OwTranslator.Core.Tests/OverlayLayoutCalculatorTests.cs
tests/OwTranslator.Core.Tests/ParserTests.cs
tests/OwTranslator.Core.Tests/PatrolTests.cs
tests/OwTranslator.Core.Tests/PipelineCoordinatorTests.cs
tests/OwTranslator.Core.Tests/PolicyGateTests.cs
tests/OwTranslator.Core.Tests/ReplayGateTests.cs
tests/OwTranslator.Core.Tests/ReplyBarControllerTests.cs
tests/OwTranslator.Core.Tests/RuntimeLocatorTests.cs
tests/OwTranslator.Core.Tests/ScaffoldSmokeTests.cs
tests/OwTranslator.Core.Tests/ScreenCaptureTests.cs
tests/OwTranslator.Core.Tests/SelfEchoFilterTests.cs
tests/OwTranslator.Core.Tests/TimelineTests.cs
tests/OwTranslator.Core.Tests/TranslationReplayTests.cs
tests/OwTranslator.Core.Tests/TranslatorTests.cs
tests/OwTranslator.Core.Tests/WindowInteractionTests.cs
tests/OwTranslator.Core.Tests/WindowsMediaOcrTests.cs
tests/OwTranslator.Core.Tests/WorkerClientTests.cs
tests/OwTranslator.Core.Tests/WorkerProtocolTests.cs
tests/OwTranslator.Ocr.Smoke/FaultSmoke.cs
tests/OwTranslator.Ocr.Smoke/FreeChainSmoke.cs
tests/OwTranslator.Ocr.Smoke/PipeBenchmark.cs
tests/OwTranslator.Ocr.Smoke/ProcessMetrics.cs
```

</details>

其余文档、图片、资源、Git 历史内容和第三方二进制未逐行审查。未进行真实 OW2 对局、8 小时压力、Win10 便携版、混合 DPI 设备、四语言包轮换、在线翻译、云剪贴板或系统级日志验证。未评估可利用漏洞及绕过路径。P0/P1 回归用例均已给出设计，未将其作为已通过的测试计数。

**附录 A · 离线探针**

以下为本轮实际执行的独立临时项目。复用测试友元程序集名称访问内部类，未替换仓库的测试项目。可在仓库外将两段分别保存为 Review.csproj 和 Program.cs，设置环境变量 OW_REVIEW_ROOT 为仓库绝对路径后执行 `dotnet run --project Review.csproj -c Release`。原执行使用同一项目的绝对引用，此处替换为可移植路径。探针只输出合成状态或数值，首轮慢启动用真实短时钟和手动屏障。耗时与分配只覆盖预建行后的共识调用，含每次创建的极小帧和过滤配置，预热 10 次、测量 30 次。

```xml
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0-windows10.0.19041.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><OutputType>Exe</OutputType><AssemblyName>OwTranslator.Core.Tests</AssemblyName><NuGetAudit>false</NuGetAudit></PropertyGroup><ItemGroup><ProjectReference Include="$(OW_REVIEW_ROOT)/src/OwTranslator.Ocr/OwTranslator.Ocr.csproj"/></ItemGroup></Project>
```

```csharp
using OwTranslator.Core.Models;
using OwTranslator.Core.Parsing;
using OwTranslator.Core.Pipeline;
using OwTranslator.Ocr.Imaging;
using OwTranslator.Ocr.Capture;
using OwTranslator.Ocr.WinOcr;
using OwTranslator.Ocr;
long now=0;
CaptureFrame F(long t,long epoch=0,long generation=0)=>new(1,1,4,new byte[4],t,generation,epoch);
ParsedMessage P(string body, int y=0, ChatChannel c=ChatChannel.Team, int x=0,string sender="Alpha")=>OwChatParser.Parse(new MergedChatLine(new($"[{sender}]: {body}",new(x,y,x+120,y+20),c,1)),new())!;
var m=new MultiFrameConsensus(()=>now);
IReadOnlyList<CommitResult> Feed(params ParsedMessage[] rows){
  now+=250;
  var f=F(now,m.Timeline.TimelineEpoch,m.CaptureGeneration);
  if (!m.BeginFrame(f)) throw new Exception();
  return m.CompleteFrame(f,rows,new(){DisplayName="Alpha"});
}
void Twice(params ParsedMessage[] rows){Feed(rows);Feed(rows);}
m.SelfEchoFilter.RecordCopiedReply("group up",0);
m.Reset(1);
Twice(P("group up"));
Console.WriteLine("echo_after_epoch="+m.Timeline.Messages.Single().Status);
m=new(()=>now);
for(int i=0;i<8;i++) Feed(P("push now",0,i%2==0?ChatChannel.Team:ChatChannel.Unknown,20*(i%2)));
Console.WriteLine("channel_x_jitter="+m.Timeline.Messages.Count);
m=new(()=>now);
for(int i=0;i<8;i++) Feed(P(i%2==0?"ㅈㅅ":"즈스"));
Console.WriteLine("jamo_first="+m.Timeline.Messages.Count);
m=new(()=>now);
Twice(P("heals"));
Twice(P("deals"));
Console.WriteLine("one_letter="+m.Timeline.Messages.Count);
m=new(()=>now);
var a=P("attack",0);var b=P("defend",30);var c=P("retreat",60);
Twice(a,c);Twice(a,b,c);
Console.WriteLine("insert_order="+string.Join(",",m.Timeline.Messages.Select(x=>x.Seq)));
m=new(()=>now);
Twice(a,c);Twice(a,P("集合",30),c);
Console.WriteLine("miss_local="+m.Timeline.Messages.Count);
m=new(()=>now);
var busy=new AdaptivePatrolScheduler();var engine=new object();
CaptureFrame Grid(int t)=>new(501,251,2004,new byte[501*251*4],t,0,0);
var orig=Grid(0);busy.TryBegin(engine,orig,false);busy.Finish(engine,orig);
int scans=0;
for(int t=50;t<=10000;t+=50){
  var g=Grid(t);
  for(int y=234;y<250;y++)for(int x=3;x<90;x+=4) g.BgraData.AsSpan(y*g.Stride+x*4,3).Fill(255);
  if(busy.TryBegin(engine,g,false)){scans++;busy.Finish(engine,g);}
}
Console.WriteLine("scans="+scans);
var color=Grid(0);
for(int i=0;i<100;i++){color.BgraData[i*4]=255;color.BgraData[i*4+1]=197;color.BgraData[i*4+2]=84;}
for(int i=100;i<300;i++){color.BgraData[i*4]=60;color.BgraData[i*4+1]=166;color.BgraData[i*4+2]=255;}
Console.WriteLine("channel="+ChannelColorSampler.Sample(color,new(0,0,300,1)));
var win=new WindowsMediaOcrEngine(["en"],new NoWin());
Console.WriteLine("selection="+CaptureSelection.IsSizeAllowed(501,251,win.MaxImageDimension));
var fusion=new WindowsOcrLineFusion();
fusion.AddLanguage("en",0,[new("[Alpha]: push",new(0,0,100,20))]);
fusion.AddLanguage("ko",1,[new("[Beta]: 고마워",new(500,0,620,20))]);
Console.WriteLine("two_columns="+fusion.Result().Count);
Console.WriteLine("mixed="+P("Ana 뒤에 있어").SourceLang+" primary="+LanguageDetector.Analyze("Ana 뒤에 있어").PrimaryLanguage);
var stalled=new TaskCompletionSource();
var entered=new TaskCompletionSource();
int calls=0;
using (var startup=new OwTranslator.Ocr.OneOcr.OneOcrWorkerClient(()=>{Interlocked.Increment(ref calls);entered.TrySetResult();stalled.Task.GetAwaiter().GetResult();return null;},()=>{},TimeSpan.FromMilliseconds(350),TimeSpan.FromSeconds(1))){
var task=startup.StartAsync();
await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
await task.WaitAsync(TimeSpan.FromSeconds(2));
Console.WriteLine($"blocked_launch={calls}/{startup.State}/{startup.NeedsStartup}");
stalled.TrySetResult();
}
using (var startup=new OwTranslator.Ocr.OneOcr.OneOcrWorkerClient(()=>throw new InvalidOperationException(),()=>{},TimeSpan.FromSeconds(2),TimeSpan.FromSeconds(1))){
try{await startup.StartAsync();}catch(InvalidOperationException){}
Console.WriteLine($"unexpected_launch={startup.State}/{startup.NeedsStartup}");
}
m=new(()=>now);
for (int i=0;i<20;i++) Feed(P("alpha",0),P(i%2==0?"one":"four",30),P("stable",60));
Console.WriteLine("starved_before="+m.Timeline.Messages.Count);
now+=500; m.CheckDeadline(new());
Console.WriteLine("starved_after="+m.Timeline.Messages.Count);
Console.WriteLine("stable_age="+(now-m.Timeline.Messages.Last().FirstObservedAtMs));
m=new(()=>now);
Twice(P("alpha",0),P("beta",30));
Twice(P("alpha",0),P("beta",30),P("beta",60));
Console.WriteLine("repeat_control="+m.Timeline.Messages.Count);

foreach(int size in new[]{5,40,120}){
var mm=new MultiFrameConsensus(()=>now);
var next=LoadRows(size);
var pair=LoadRows(size,1000);
void Cycle(int z){
  var f=F(now+=250);
  mm.BeginFrame(f);mm.CompleteFrame(f,z%2==0?next:pair,new());
}
for(int i=0;i<10;i++) Cycle(i);
long start=GC.GetAllocatedBytesForCurrentThread();
var timer=System.Diagnostics.Stopwatch.StartNew();
for(int i=0;i<30;i++) Cycle(i);
timer.Stop();
long alloc=GC.GetAllocatedBytesForCurrentThread()-start;
Console.WriteLine($"alternating_{size}={alloc/30}B/{timer.Elapsed.TotalMilliseconds/30:F3}ms");
}
ParsedMessage[] LoadRows(int n,int shift=0)=>Enumerable.Range(0,n).Select(i=>P($"hold line {i+shift}",i*30)).ToArray();
var sign = LineMerger.Merge([new("[Alpha]: hold", new(0,0,100,20),ChatChannel.Team,1),new("ON THE AIR",new(110,0,260,20),ChatChannel.Team,1)]);
Console.WriteLine("horizontal_sign_attached="+(sign.Count==1 && OwChatParser.Parse(sign[0],new())?.Body=="hold ON THE AIR"));
Console.WriteLine("wheel_control="+(ChatLinePrefixRecognizer.Recognize("[Alpha] (士兵:76): 你好").Kind));
class NoWin:IWinRtOcrBackend{
  public int MaxImageDimension=>0;
  public IReadOnlyList<string> AvailableLanguages=>[];
  public Task<IReadOnlyList<WindowsOcrLine>> RecognizeAsync(string language,ScaledOcrImage image,CancellationToken token)=>throw new NotSupportedException();
}
```

本轮最后一次输出如下。miss_local 是补入中文本地行的对照，FindMissingRows 仅恢复 Pending 玩家消息，不能计为外语漏译。repeat_control 检查同屏额外一次重复确实新增一条。

```text
echo_after_epoch=SuppressedSelfEcho
channel_x_jitter=0
jamo_first=0
one_letter=1
insert_order=1,3,2
miss_local=2
scans=0
channel=(All, 0.6666666666666666)
selection=False
two_columns=1
mixed=Mixed primary=Korean
blocked_launch=1/OcrUnavailable/False
unexpected_launch=Recovering/False
starved_before=1
starved_after=2
stable_age=5250
repeat_control=3
alternating_5=10985B/0.013ms
alternating_40=475313B/0.678ms
alternating_120=4130761B/5.495ms
horizontal_sign_attached=True
wheel_control=VoiceWheel
```

<details>
<summary>附录 B · 当前构建 OneOCR 1.5× 逐行有符号偏差，单位为原图像素</summary>

```csv
frame,script,left,top,right,bottom
0,EN,-1.000,-1.667,1.333,1.000
0,KO,-1.667,-2.000,1.667,0.333
0,JA,-1.667,-0.667,1.333,0.000
0,ZH,-2.333,-2.333,0.667,0.333
1,KO,-2.333,-3.000,1.667,2.000
1,JA,-1.667,-2.333,1.000,1.667
1,ZH,-3.000,-1.333,1.000,0.000
1,EN,-1.667,-2.000,2.667,0.667
2,JA,-2.333,-1.333,1.667,0.667
2,ZH,-2.000,-2.333,1.000,-0.333
2,EN,-1.333,-1.667,1.667,0.333
2,KO,-1.333,-2.667,1.000,1.000
3,ZH,-2.000,-2.000,0.000,-0.667
3,EN,-1.333,-2.667,1.667,0.667
3,KO,-3.333,-1.667,2.000,1.333
3,JA,-2.667,-1.000,1.667,0.333
4,EN,-1.333,-2.333,2.000,1.333
4,KO,-3.333,-2.667,1.000,1.667
4,JA,-3.000,-2.667,1.333,1.333
4,ZH,-2.333,-1.667,0.667,0.333
5,KO,-2.333,-3.000,2.667,1.333
5,JA,-2.333,-2.333,1.667,0.333
5,ZH,-1.667,-2.667,-0.333,-1.333
5,EN,-1.667,-2.000,2.333,1.000
6,JA,-2.333,-0.667,-0.333,0.000
6,ZH,-1.667,-2.333,-0.333,-0.333
6,EN,-1.667,-1.667,1.000,0.333
6,KO,-2.667,-2.667,2.333,1.667
7,ZH,-1.667,-2.667,2.333,0.000
7,EN,-1.333,-2.000,1.000,1.000
7,KO,-2.000,-2.333,3.000,1.333
7,JA,-2.667,-1.667,0.333,0.333
8,EN,-0.667,-1.667,0.667,0.333
8,KO,-1.333,-2.667,2.000,0.333
8,JA,-3.333,-2.000,0.333,1.333
8,ZH,-2.667,-2.333,3.000,0.333
9,KO,-2.000,-3.000,2.333,2.000
9,JA,-2.000,-3.000,0.667,1.667
9,ZH,-3.000,-2.000,1.000,0.000
9,EN,-1.667,-2.667,1.667,0.667
10,JA,-1.667,-1.333,0.333,0.667
10,ZH,-2.333,-2.333,0.333,-0.333
10,EN,-2.333,-1.667,2.000,0.333
10,KO,-1.667,-2.667,1.000,1.000
11,ZH,-2.333,-2.667,0.667,-0.667
11,EN,-1.667,-2.000,0.667,1.000
11,KO,-3.000,-2.333,1.667,1.333
11,JA,-1.333,-2.333,2.333,1.667
12,EN,-0.333,-2.333,2.000,0.333
12,KO,-2.667,-3.333,2.333,1.667
12,JA,-2.667,-2.000,1.333,1.333
12,ZH,-1.333,-2.333,0.000,0.333
13,KO,-2.667,-3.000,2.667,2.000
13,JA,-2.667,-2.333,0.000,-0.333
13,ZH,-2.667,-2.667,0.667,-0.667
13,EN,-1.333,-2.000,2.000,0.667
```

</details>
