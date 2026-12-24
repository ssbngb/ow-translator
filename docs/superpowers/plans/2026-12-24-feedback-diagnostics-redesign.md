# Feedback & Diagnostics Redesign (Plan A) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Redesign "日志与反馈" so Basic Log runs cleanly for 2 hours without 50ms poll noise, while Detailed Diagnostics streams to a user-controlled, disk-backed temporary session with smart keyframe screenshots, configurable capacity (64–512 MiB), and in-game / post-alt-tab moment marking.

**Architecture:** Extract `IFeedbackStore` in `OwTranslator.Core.Pipeline` so Basic Log continues using the zero-PII in-memory `FeedbackLog` (2-hour window, separated event/image trim flags) while Detailed Diagnostics uses a new `DiskFeedbackStore` streaming `session.jsonl` and `frames/*.png` into `%LocalAppData%\OWTranslator\Diagnostics\.sessions\<id>\` with automatic cleanup on revocation, clear, exit, and startup crash-recovery. Move screenshot sampling in `PipelineCoordinator` to post-OCR smart keyframe detection (`SmartKeyframe` default, `Periodic500ms` optional), retain the latest valid `CaptureFrame` for alt-tab-safe「标记此刻」, and bind a temporary `Ctrl+Alt+F9` Win32 hotkey while detailed recording is active.

**Tech Stack:** .NET 10, C# 14, WPF (`net10.0-windows10.0.19041.0`), xUnit, `System.IO.Compression`, Win32 `RegisterHotKey`.

**Spec:** [2026-12-24-feedback-diagnostics-redesign.md](file:///C:/Users/Admin/Desktop/OVERWATCH-TRANSLATOR/docs/superpowers/specs/2026-12-24-feedback-diagnostics-redesign.md)

## Global Constraints

- Target branch: `main` (general app capability; zero ONNX/RapidOCR references).
- `session.jsonl` exported from detailed sessions must remain 100% replayable via `RecordingReplay.Run(session, output) == 0`.
- Privacy redlines: zero API keys, proxy credentials, or `DisplayName` in any log; zero chat text/sender names in Basic Log or `summary.txt`; unchecking screenshots must immediately delete stored PNGs (memory and disk) and invalidate in-flight frames via `ImageGeneration`; unexported temp `.sessions\*` directories must be deleted on Clear, normal exit, and next startup crash sweep.
- Zero game hooks/injection; temporary marker hotkey uses standard Win32 `RegisterHotKey` on the app's own HWND only while detailed recording is active.
- Full verification before completion: `dotnet build OwTranslator.sln -c Release` (0 warnings, 0 errors), `dotnet test OwTranslator.sln -c Release --no-build` (all passing), `git diff --check`.

## Review Focus

1. **Orphaned temp session cleanup after crash**: If the process terminates abruptly while a detailed session is active, `%LocalAppData%\OWTranslator\Diagnostics\.sessions\<old>\` remains on disk; next startup must delete `.sessions\*` without touching exported `OWTranslator-*.zip` files (pinned in Task 4).
2. **Revoking screenshots mid-session with in-flight PNGs**: Unchecking「附带聊天选区截图」while PNG encoding tasks are queued must delete all PNGs already written to `<sessionDir>\frames\` AND reject any stale-generation frame that finishes encoding afterward (pinned in Task 2).
3. **Capacity rollover preserves marked frames and latest frames**: When `DiskFeedbackStore` exceeds its disk budget (e.g., 64–512 MiB), it must evict oldest *unmarked* PNGs first, keep `session.jsonl` intact and replayable, and never throw or stop recording (pinned in Task 2).
4. **Marking a moment after alt-tabbing out of OW2**: Clicking「标记此刻」when the game is no longer foreground (`ExternalForeground`) must still emit a `marker` event and persist the last valid captured game frame with its original capture timestamp, rather than failing or screenshotting the desktop (pinned in Task 4).
5. **Stopping monitoring or recalibrating during detailed recording**: Calling `StopMonitoring()` while detailed recording is active must NOT stop, clear, or overwrite the active detailed session; exporting after stop or continuing into the next match must still contain all recorded events and screenshots (pinned in Task 4).

---

### Task 1: Storage Abstraction (`IFeedbackStore`) & `FeedbackLog` Upgrade (2h Window, Separate Trim Flags, Marker Summary)

**Files:**
- Modify: `src/OwTranslator.Core/Pipeline/FeedbackLog.cs`
- Test: `tests/OwTranslator.Core.Tests/FeedbackLogTests.cs`

**Interfaces:**
- Produces:
  - `internal enum ScreenshotCaptureMode { SmartKeyframe, Periodic500ms }`
  - `internal readonly record struct FeedbackStoreStats(long Start, long EventBytes, int Images, long ImageBytes, long CapacityBytes, bool EventsTrimmed, bool ImagesCapped, int Markers)`
  - `internal interface IFeedbackStore : IDisposable` with:
    - `bool Detailed { get; }`
    - `bool Screenshots { get; }`
    - `int ImageGeneration { get; }`
    - `bool NeedsStart { get; }`
    - `string Version { get; }`
    - `FeedbackStoreStats Stats { get; }`
    - `void SetScreenshots(bool enabled);`
    - `void Append(long ms, string kind, object data);`
    - `void AddImage(int generation, long ms, string name, byte[] png, bool pinned = false);`
    - `string Export(string directory, long now, FieldRecording.Snapshot status);`
  - `internal sealed class FeedbackSummary` (shared by both `FeedbackLog` and `DiskFeedbackStore`, rendering `手动标记时刻` markers at the top when present)
  - `FeedbackLog` implements `IFeedbackStore`, default `WindowMs = 2 * 60 * 60 * 1000` (2 hours), constructor accepts optional `int windowMs = WindowMs`.

- [ ] **Step 1: Write failing tests in `tests/OwTranslator.Core.Tests/FeedbackLogTests.cs`**

Add tests verifying:
1. `BasicLogRetainsTwoHoursAndSeparatesEventTrimFromImageCap`: events spanning 90 minutes are NOT trimmed (only beyond 120 minutes), and capping images sets `ImagesCapped == true` while leaving `EventsTrimmed == false`.
2. `SummaryListsMarkedMomentsAtTopWithoutExposingChatText`: appending `kind: "marker"` with `{ note = "韩文漏翻", frameAgeMs = 1200, hasFrame = true }` outputs a `手动标记时刻` section in `summary.txt` with relative timestamp and note, without exposing chat bodies or sender names.

- [ ] **Step 2: Run targeted tests to verify RED**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~FeedbackLogTests" --logger "console;verbosity=minimal"`
Expected: FAIL (compile error or assertion failure because `FeedbackLog` still uses 30-minute `WindowMs` and lacks `EventsTrimmed`/`ImagesCapped`/`marker` summary).

- [ ] **Step 3: Implement `IFeedbackStore`, `FeedbackStoreStats`, `ScreenshotCaptureMode`, `FeedbackSummary` marker support, and updated `FeedbackLog` in `src/OwTranslator.Core/Pipeline/FeedbackLog.cs`**

- Keep `FeedbackLog` constructor backwards-compatible (`FeedbackLog(bool detailed, bool screenshots, string version, int limit = 32 * 1024 * 1024, int imageLimit = 8 * 1024 * 1024, int windowMs = WindowMs)`).
- Change `WindowMs` from `30 * 60 * 1000` to `2 * 60 * 60 * 1000`.
- Track `eventsTrimmed` and `imagesCapped` separately; expose via `FeedbackStoreStats`.
- Extract `FeedbackSummary` as an internal helper type so `DiskFeedbackStore` reuses the exact same summary logic; observe `kind == "marker"` and emit `手动标记时刻（共 N 处）` in `WriteTo`.
- Update existing `TimeWindowExportsOneReplayableStartAndCanRetryAfterIoError` test to pass explicit `windowMs: 30 * 60 * 1000` (or advance 121 minutes) so the 2-hour window behavior is tested cleanly alongside the replay invariant.

- [ ] **Step 4: Run tests to verify GREEN**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~FeedbackLogTests" --logger "console;verbosity=minimal"`
Expected: PASS (all `FeedbackLogTests` green).

- [ ] **Step 5: Commit Task 1**

```bash
git add src/OwTranslator.Core/Pipeline/FeedbackLog.cs tests/OwTranslator.Core.Tests/FeedbackLogTests.cs
git commit -m "feat(diagnostics): extract IFeedbackStore, widen basic log to 2h, separate trim flags, and summarize markers"
```

---

### Task 2: Disk-Backed Streaming Session Store (`DiskFeedbackStore`)

**Files:**
- Create: `src/OwTranslator.Core/Pipeline/DiskFeedbackStore.cs`
- Test: `tests/OwTranslator.Core.Tests/DiskFeedbackStoreTests.cs`

**Interfaces:**
- Consumes: `IFeedbackStore`, `FeedbackStoreStats`, `FeedbackSummary`, `FieldRecording.Json`, `FieldRecording.Snapshot` from Task 1.
- Produces:
  - `internal sealed class DiskFeedbackStore : IFeedbackStore`
  - Constructor: `DiskFeedbackStore(string sessionDirectory, bool screenshots, string version, long capacityBytes = 128L * 1024 * 1024)`
  - Static helper: `internal static void CleanupOrphanedSessions(string diagnosticsDirectory)` (deletes subdirectories inside `<diagnosticsDirectory>\.sessions`, safely ignoring missing directory or locked files, never touching files outside `.sessions`).

- [ ] **Step 1: Write failing tests in `tests/OwTranslator.Core.Tests/DiskFeedbackStoreTests.cs`**

Cover:
1. `StreamsEventsAndImagesToDiskWithoutTimeTruncationAndExportsReplayableZip`: writes checkpoints and events across 3 hours (180 min) + screenshots, verifies zero event trimming, exports ZIP containing `session.jsonl`, `summary.txt`, and PNGs, and verifies `RecordingReplay.Run(session, output) == 0`.
2. `RollingCapacityEvictsOldestUnmarkedScreenshotsFirstAndPreservesPinnedMarkerFrames`: uses a tight `capacityBytes` (e.g., 4 KiB), writes 1 pinned marker PNG + several larger unmarked PNGs, verifies oldest unmarked PNGs are deleted from disk first, pinned marker PNG survives, `Stats.ImagesCapped == true`, `Stats.EventsTrimmed == false`, and export succeeds without error.
3. `RevokingScreenshotsDeletesPngFilesImmediatelyAndRejectsStaleGenerationFrames`: saves PNGs, calls `SetScreenshots(false)`, asserts `frames/` has 0 PNG files on disk and `Stats.Images == 0`, re-enables screenshots, calls `AddImage` with old `ImageGeneration` and asserts it is rejected on disk and in stats.
4. `DisposeRemovesSessionDirectoryAndCleanupOrphanedSessionsPreservesExportedZips`: creates a dummy exported `.zip` in `diagnosticsDirectory` and an orphan `.sessions\old-crash\session.jsonl`, calls `CleanupOrphanedSessions(diagnosticsDirectory)`, verifies `.sessions\old-crash` is gone while the exported `.zip` remains untouched.

- [ ] **Step 2: Run tests to verify RED**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~DiskFeedbackStoreTests" --logger "console;verbosity=minimal"`
Expected: FAIL (`DiskFeedbackStore` does not exist yet).

- [ ] **Step 3: Implement `DiskFeedbackStore` in `src/OwTranslator.Core/Pipeline/DiskFeedbackStore.cs`**

- Lazily create `<sessionDirectory>` and `<sessionDirectory>\frames` on first write (so an empty never-started session leaves no directory).
- Write each JSON line to `<sessionDirectory>\session.jsonl` (`FileStream` buffered, flushed before export); skip duplicate `"start"` checkpoints during export so only the first `"start"` is written into the ZIP's `session.jsonl` (preserving exact `RecordingReplay` compatibility).
- Write each PNG to `<sessionDirectory>\frames\<name>` and track metadata in an ordered list `(Ms, Name, FilePath, Length, Pinned)`.
- When `EventBytes + ImageBytes + png.Length > capacityBytes`, evict oldest unmarked PNGs first (deleting files from disk), then oldest marked PNGs if still over budget; set `imagesCapped = true`. If a single PNG exceeds `capacityBytes`, skip it and set `imagesCapped = true`.
- `SetScreenshots(false)` increments `imageGeneration`, deletes all files in `frames\`, clears the tracked image list and `imageBytes`.
- `Export` streams `session.jsonl` (computing `FeedbackSummary` line-by-line without loading the full file into memory), writes `end` line, copies each retained PNG from disk with `CompressionLevel.NoCompression`, writes `summary.txt`, atomically moves `.tmp` to final `.zip`.
- `Dispose` closes the writer stream and recursively deletes `<sessionDirectory>` (best-effort, swallowing `IOException`/`UnauthorizedAccessException`).

- [ ] **Step 4: Run tests to verify GREEN**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~DiskFeedbackStoreTests" --logger "console;verbosity=minimal"`
Expected: PASS (all 4 tests pass).

- [ ] **Step 5: Commit Task 2**

```bash
git add src/OwTranslator.Core/Pipeline/DiskFeedbackStore.cs tests/OwTranslator.Core.Tests/DiskFeedbackStoreTests.cs
git commit -m "feat(diagnostics): add DiskFeedbackStore with streaming session, rolling image cap, and crash cleanup"
```

---

### Task 3: Event-Driven Smart Keyframe Screenshots & Moment Marking in `FieldRecording` and `PipelineCoordinator`

**Files:**
- Modify: `src/OwTranslator.Core/Pipeline/FieldRecording.cs`
- Modify: `src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs`
- Test: `tests/OwTranslator.Core.Tests/FieldRecordingTests.cs`

**Interfaces:**
- Consumes: `IFeedbackStore`, `FeedbackStoreStats`, `ScreenshotCaptureMode` from Task 1.
- Produces:
  - `FieldRecording` constructor accepts `IFeedbackStore? feedback = null, ScreenshotCaptureMode screenshotMode = ScreenshotCaptureMode.SmartKeyframe`.
  - Extended `FieldRecording.Snapshot` includes `long Bytes, long CapacityBytes, bool EventsTrimmed, bool ImagesCapped, int Markers` (preserving existing fields/properties cleanly or updating all callers).
  - `FieldRecording.ScreenshotMode` property (`get`/`set`).
  - `FieldRecording.RememberFrame(CaptureFrame frame)` — retains a cloned reference to the latest valid captured game frame (only when `Detailed && !Legacy`, zero PNG encode on the hot path).
  - `FieldRecording.SampleOcrOutcome(CaptureFrame frame, IReadOnlyList<OcrLine>? lines, bool hasNewCommit, bool isError)` — implements `SmartKeyframe` (saves only on text-signature change, new commit, OCR/parse error, new `CaptureGeneration`, or first frame) vs `Periodic500ms`.
  - `FieldRecording.MarkMoment(CaptureFrame? liveFrame = null, string? note = null)` — writes `kind: "marker"` with `{ note, frameCapturedAtMs, frameAgeMs, hasFrame }` and queues a pinned PNG from `liveFrame ?? lastRememberedFrame` (if screenshots are enabled).
  - `FieldRecording` increases `pendingImages` bound from `4` to `16` and implements `IDisposable` to dispose its underlying `IFeedbackStore`.
  - `PipelineCoordinator.TryBeginOcr` allows `Detailed` recording in `DemoMode` (only stopping non-detailed basic log in `DemoMode`), calls `Trace?.RememberFrame(frame)`, and keeps `Trace?.Sample(frame, true)` only for legacy env-var recordings; `CompleteOcr` and `CancelOcr`/parse-error invoke `Trace?.SampleOcrOutcome(...)`.

- [ ] **Step 1: Write failing tests in `tests/OwTranslator.Core.Tests/FieldRecordingTests.cs`**

Cover:
1. `SmartKeyframeModeSkipsIdenticalOcrFramesAndCapturesChangesCommitsAndErrors`: runs 5 OCR completions through `PipelineCoordinator` with `DiskFeedbackStore` + `SmartKeyframe` (frame 0 text A → saved; frame 1 identical text A with moving background pixels → skipped; frame 2 text B → saved; frame 3 identical text B with new commit → saved; frame 4 `CancelOcr`/parse error → saved), verifying exact saved PNG count (4 instead of 5, and frame 1 skipped even if >500ms elapsed).
2. `DetailedRecordingWorksInDemoModeWhileBasicLogDoesNot`: verifies `TryBeginOcr` with `DemoMode: true` does not stop a `Detailed` recording, while still stopping a non-detailed Basic Log.
3. `MarkMomentSavesLastRememberedGameFrameEvenWithoutLiveFrame`: calls `RememberFrame(frameAtT1000)`, advances clock to `t=4200`, calls `MarkMoment(liveFrame: null, note: "测试标记")`, exports ZIP and verifies `summary.txt` contains the marker and the ZIP contains the pinned PNG for `t=1000`.

- [ ] **Step 2: Run tests to verify RED**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~FieldRecordingTests" --logger "console;verbosity=minimal"`
Expected: FAIL (missing `RememberFrame`, `SampleOcrOutcome`, `MarkMoment`, `ScreenshotCaptureMode`).

- [ ] **Step 3: Update `FieldRecording.cs` and `PipelineCoordinator.cs`**

- Update `FieldRecording` to accept `IFeedbackStore?` and `ScreenshotCaptureMode` (default `SmartKeyframe`), bump `pendingImages` limit to `16`, implement `RememberFrame`, `SampleOcrOutcome`, `MarkMoment`, and `Dispose`.
- Keep `Sample(CaptureFrame, bool)` working for legacy recordings and existing unit tests (when `ScreenshotMode == Periodic500ms` or called directly by existing tests).
- Update `PipelineCoordinator.TryBeginOcr` (`if (permit.DemoMode && Trace is { Detailed: false }) Trace.Stop();`), call `Trace?.RememberFrame(frame)`, call `Trace?.SampleOcrOutcome(frame, recorded, commits.Count > 0, isError: false)` in `CompleteOcr`, and call `Trace?.SampleOcrOutcome(frame, null, hasNewCommit: false, isError: true)` on parse error / OCR drop.

- [ ] **Step 4: Run Core tests to verify GREEN**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~FieldRecordingTests|FullyQualifiedName~FeedbackLogTests|FullyQualifiedName~DiskFeedbackStoreTests" --logger "console;verbosity=minimal"`
Expected: PASS.

- [ ] **Step 5: Commit Task 3**

```bash
git add src/OwTranslator.Core/Pipeline/FieldRecording.cs src/OwTranslator.Core/Pipeline/PipelineCoordinator.cs tests/OwTranslator.Core.Tests/FieldRecordingTests.cs
git commit -m "feat(pipeline): add post-OCR smart keyframe screenshots, demo-mode detailed capture, and moment markers"
```

---

### Task 4: Runtime Lifecycle, Poll Noise Deduplication, Crash Cleanup, and Marker Capture in `AppRuntimeHost`

**Files:**
- Modify: `src/OwTranslator.App/Runtime/AppRuntimeHost.cs`
- Test: `tests/OwTranslator.Core.Tests/AppRuntimeHostTests.cs`

**Interfaces:**
- Consumes: `DiskFeedbackStore`, `ScreenshotCaptureMode`, `FieldRecording.MarkMoment`, `FieldRecording.Snapshot` from Tasks 1–3.
- Produces on `AppRuntimeHost`:
  - `internal long DetailedCapacityBytes { get; }` (default `128L * 1024 * 1024`)
  - `internal ScreenshotCaptureMode DetailedScreenshotMode { get; }` (default `ScreenshotCaptureMode.SmartKeyframe`)
  - `internal string? LastExportedFeedbackPath { get; }`
  - `internal void SetDetailedOptions(long capacityBytes, ScreenshotCaptureMode mode)`
  - `internal void SetDebugRecording(bool enabled, bool screenshots = false)` — creates a `DiskFeedbackStore`-backed `FieldRecording` under `<diagnosticsDirectory>\.sessions\<id>` using `DetailedCapacityBytes` and `DetailedScreenshotMode`; `StopMonitoring()` does **not** stop an active detailed recording!
  - `internal bool MarkDiagnosticMoment(string? note = null)` — when detailed recording is active, attempts a quick live capture if OW2 is currently foreground and valid (otherwise passes `null` so `FieldRecording.MarkMoment` saves the last valid remembered game frame), returns whether a marker was recorded.
  - Startup calls `DiskFeedbackStore.CleanupOrphanedSessions(diagnosticsDirectory)`.
  - `ClearFeedback()` and `Dispose()` cleanly stop and dispose any active `DiskFeedbackStore` (removing its temp session folder).
  - Deduplicates `blocked` / `busy` / `unavailable` trace writes in `Poll()` so identical consecutive states are logged at most once every `10_000 ms`.

- [ ] **Step 1: Write failing tests in `tests/OwTranslator.Core.Tests/AppRuntimeHostTests.cs`**

Cover:
1. `StopMonitoringDoesNotTerminateOrOverwriteActiveDetailedSession`: starts monitoring, enables detailed recording, runs a frame, calls `StopMonitoring()`, verifies `host.DebugRecording.Enabled` stays `true`, restarts monitoring, runs another frame, exports ZIP and verifies both frames are present.
2. `PollDeduplicatesRepeatedBlockedEventsToStateChangesAndTenSecondHeartbeat`: ticks `Poll` 20 times in 1 second while blocked (`ExternalForeground`), exports basic log and verifies `blocked` appears once instead of 20 times; advances 11 seconds and verifies a heartbeat entry is written.
3. `MarkDiagnosticMomentRecordsMarkerAndSavesLastGameFrameAfterAltTab`: starts detailed recording with screenshots, captures a valid game frame, simulates alt-tab (`ExternalForeground`), calls `host.MarkDiagnosticMoment("漏翻")`, stops & exports ZIP, verifies `summary.txt` lists the marker and the ZIP contains the pre-alt-tab game frame PNG.
4. `StartupSweepsOrphanedTempSessionsAndDisposeCleansActiveSession`: creates a stale `.sessions\crash-old\session.jsonl` + an exported `OWTranslator-detailed-keep.zip`, constructs `AppRuntimeHost`, asserts `crash-old` is deleted and `keep.zip` remains; starts detailed recording, disposes host, asserts `.sessions` has no leftover session folder.

- [ ] **Step 2: Run tests to verify RED**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~AppRuntimeHostTests" --logger "console;verbosity=minimal"`
Expected: FAIL.

- [ ] **Step 3: Implement changes in `src/OwTranslator.App/Runtime/AppRuntimeHost.cs`**

- Call `DiskFeedbackStore.CleanupOrphanedSessions(this.diagnosticsDirectory)` in the constructor.
- Wire `CreateLog(detailed: true, ...)` to instantiate `DiskFeedbackStore(Path.Combine(diagnosticsDirectory, ".sessions", sessionId), screenshots, AppRelease.CurrentVersion, detailedCapacityBytes)` and pass `detailedScreenshotMode` to `FieldRecording`.
- Update `StopMonitoring()` so it only stops `basicLog` (not an active `detailedLog`)!
- Update `SampleDiagnostics` so it runs during `DemoMode` when `log.Detailed` is true.
- Add `WriteDedupedPollTrace(string kind, string stateKey, object payload)` with 10-second throttle for `blocked`, `busy`, and `unavailable`.
- Add `SetDetailedOptions`, `MarkDiagnosticMoment`, and track `LastExportedFeedbackPath` on successful `ExportFeedbackAsync`.
- Ensure `ClearFeedback()` and `Dispose()` stop and dispose `detailedLog` (cleaning its temp `.sessions` directory).

- [ ] **Step 4: Run tests to verify GREEN**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~AppRuntimeHostTests" --logger "console;verbosity=minimal"`
Expected: PASS.

- [ ] **Step 5: Commit Task 4**

```bash
git add src/OwTranslator.App/Runtime/AppRuntimeHost.cs tests/OwTranslator.Core.Tests/AppRuntimeHostTests.cs
git commit -m "feat(runtime): stream detailed diagnostics to disk, deduplicate poll noise, persist across pause, and add marker capture"
```

---

### Task 5: Updated「日志与反馈」UI, Temporary In-Game Hotkey (`Ctrl+Alt+F9`), and Explorer File Selection

**Files:**
- Modify: `src/OwTranslator.App/UI/MainWindow.xaml` (lines 800–854 `PageDebug`)
- Modify: `src/OwTranslator.App/UI/MainWindow.Debug.cs`
- Modify: `src/OwTranslator.App/UI/MainWindow.xaml.cs` (dispatch temporary marker hotkey ID `0x2F01` in `WndProc`, unregister on exit)
- Test: `tests/OwTranslator.Core.Tests/WindowInteractionTests.cs`

**Interfaces:**
- Consumes: `AppRuntimeHost.DetailedCapacityBytes`, `DetailedScreenshotMode`, `SetDetailedOptions`, `MarkDiagnosticMoment`, `LastExportedFeedbackPath`, `DebugRecording`, `FeedbackStatus`.
- UI controls in `PageDebug`:
  - Basic Log card: `BasicLogCheck` ("自动记录基础日志（滚动保留最近 2 小时）"), `BasicLogStateText`, `BasicExportButton`.
  - Detailed Diagnostics card:
    - `DebugModeCheck` / toggle button ("开始详细录制" / "停止录制" — keep `DebugModeCheck` or paired primary button cleanly so existing bindings/tests stay crisp; use `DebugModeCheck` SwitchCheckBox + clear status text matching the app's existing Fluent card style, plus `ScreenshotModeCombo` (`SmartKeyframe` / `Periodic500ms`), `DetailedCapacityCombo` (`64 / 128 / 256 / 512 MiB`), `ScreenshotCheck`, `MarkMomentButton` ("标记此刻（Ctrl+Alt+F9）"), `DetailExportButton`, `DebugRecordingStateText`, `DebugRecordingDetailsText` showing `已用 X.X / 128 MiB · 截图 N 张 · 标记 M 处`).
  - Bottom action bar: `DebugOpenFolderButton` (if `host.LastExportedFeedbackPath` exists on disk, launches `explorer.exe /select,"<zip>"`; otherwise opens `host.DiagnosticsDirectory`), `ClearFeedbackButton`.
  - Updated「使用方法」and「记录内容与隐私」copy accurately reflecting 2-hour basic log, disk-backed detailed session, smart keyframe screenshots, `Ctrl+Alt+F9` in-game marking, and automatic cleanup on exit.

- [ ] **Step 1: Write failing WPF STA test in `tests/OwTranslator.Core.Tests/WindowInteractionTests.cs`**

Add assertions inside `ExerciseWindows` (or dedicated STA test matching existing harness) verifying:
- Selecting `256 MiB` and `Periodic500ms` updates `host.DetailedCapacityBytes` and `host.DetailedScreenshotMode`.
- Turning on `DebugModeCheck` enables `MarkMomentButton`, clicking `MarkMomentButton` increments `host.DebugRecording.Markers`, and `DebugRecordingDetailsText` renders the capacity and marker count.

- [ ] **Step 2: Run test to verify RED**

Run: `dotnet test tests/OwTranslator.Core.Tests -c Release --filter "FullyQualifiedName~WindowInteractionTests" --logger "console;verbosity=minimal"`
Expected: FAIL.

- [ ] **Step 3: Update `MainWindow.xaml`, `MainWindow.Debug.cs`, and `MainWindow.xaml.cs`**

- Update `PageDebug` layout with `ScreenshotModeCombo`, `DetailedCapacityCombo`, `MarkMomentButton`, clear capacity/screenshot/marker status, and updated usage/privacy copy.
- Implement temporary Win32 `RegisterHotKey` / `UnregisterHotKey` (`id = 0x2F01`, `Ctrl+Alt+F9 | MOD_NOREPEAT`) in `MainWindow.Debug.cs`, syncing whenever detailed recording transitions on/off and always unregistering on `ExitApplication` / `Closed`. If registration fails, display a non-blocking hint that the UI button still works with the last valid game frame.
- Wire `WM_HOTKEY` for `0x2F01` in `MainWindow.xaml.cs` to call `MarkMoment_Hotkey()` without activating or stealing focus from OW2.
- Update `DebugOpenFolder_Click` to highlight `host.LastExportedFeedbackPath` in Explorer via `/select,` when it exists.

- [ ] **Step 4: Run full Release build, full test suite, and release audit**

Run:
```powershell
dotnet clean OwTranslator.sln -c Release -v quiet && dotnet build OwTranslator.sln -c Release && dotnet test OwTranslator.sln -c Release --no-build --logger "console;verbosity=minimal" && git diff --check
```
Expected: 0 warnings, 0 errors, all tests passing, clean `git diff --check`.

- [ ] **Step 5: Commit Task 5**

```bash
git add src/OwTranslator.App/UI/MainWindow.xaml src/OwTranslator.App/UI/MainWindow.Debug.cs src/OwTranslator.App/UI/MainWindow.xaml.cs tests/OwTranslator.Core.Tests/WindowInteractionTests.cs
git commit -m "feat(ui): redesign feedback diagnostics page with capacity, smart screenshots, and Ctrl+Alt+F9 moment marker"
```
