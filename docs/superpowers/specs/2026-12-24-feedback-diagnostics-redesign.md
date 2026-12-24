# Feedback & Diagnostics Redesign (Plan A)

**Date:** 2026-12-24
**Branch:** `main` (general capability for Win10 & Win11; `experiment/rapidocr-korean` will rebase onto `main` before Phase 2)
**Status:** Approved by user

## Intent & Problem Statement

Real-world gameplay diagnostics revealed two systemic flaws in the original "日志与反馈" feature:

1. **Too short & uncontrollable ("刚打完一两局就满了")**:
   - `FeedbackLog` hardcoded an in-memory rolling cap of `30 min` / `32 MiB` for events and `120 images` / `8 MiB` for screenshots.
   - `FieldRecording.Sample` captured a full PNG every `500 ms` on every OCR frame; translucent 3D game chat crops (~80–200 KiB each) hit the `8 MiB` / `120` limit within **1–2 minutes** of active gameplay, immediately setting the shared `trimmed` warning banner.
   - `AppRuntimeHost.Poll` logged `blocked` / `busy` / `unavailable` on every `50 ms` tick (20 events/sec), flooding event buffers.
   - Stopping monitoring automatically stopped detailed diagnostics, and re-enabling overwrote the previous detailed session.
2. **Incomplete screenshots ("详细记录里截图不全")**:
   - Screenshots were taken *before* OCR ran using a blind `500 ms` timer, unaware of whether chat text changed, a message committed, or an OCR/parse error occurred. Most quota was wasted on identical chat frames while critical error/new-message frames were skipped or evicted.
   - Users had no way to mark a problem moment in-game (alt-tabbing out to click a UI button loses game foreground and cannot capture the game live).

## Goals

- **Basic Log (always-on, zero-PII, in-memory)**:
  - Deduplicate repetitive `blocked` / `busy` / `unavailable` poll events (log on state change + 10s heartbeat).
  - Expand default rolling window from `30 min` to **`2 hours`** (32 MiB memory cap).
  - Separate event-trimming status from screenshot-capping status.
- **Detailed Diagnostics (user-controlled, disk-backed streaming session)**:
  - Stream events and screenshots to `%LocalAppData%\OWTranslator\Diagnostics\.sessions\<session-id>\` rather than holding them in RAM.
  - Remove the hardcoded 30-minute truncation; enforce a user-selectable total disk budget (`64 MiB`, **`128 MiB` default**, `256 MiB`, `512 MiB`). When screenshots reach budget, roll off the oldest unmarked PNGs first so the most recent session remains complete.
  - Lifecycle strictly controlled by user Start / Stop / Clear / App Exit; stopping monitoring or recalibrating does **not** automatically terminate or overwrite an active detailed session.
  - Allow detailed diagnostics in **Demo Mode** as well as Game Mode (basic log stays Game Mode only).
- **Event-Driven Smart Keyframe Screenshots (default)**:
  - Move screenshot decision to **after OCR completion / error** instead of blind pre-OCR polling.
  - Default **Smart Keyframe** mode saves a frame PNG only when:
    1. OCR line text signature differs from the previous saved screenshot, OR
    2. A player message was committed on this frame, OR
    3. An OCR / parse / dropped-frame error occurred, OR
    4. First frame of a new `CaptureGeneration` (or first frame of session), OR
    5. User triggers "标记此刻".
  - Retain optional **Periodic (500 ms)** mode for low-level frame-sequence debugging.
  - Increase bounded PNG encoding queue depth from `4` to `16` to avoid silent drops during bursts.
- **Mark Moment ("标记此刻") — In-Game & After Alt-Tab**:
  - Keep a single latest valid captured game `CaptureFrame` in memory while detailed recording is active (~1 MiB).
  - Clicking「标记此刻」after alt-tabbing writes a `marker` event and saves that last valid game frame (with its original capture timestamp and age) instead of failing or capturing the desktop.
  - Register a temporary global hotkey (`Ctrl+Alt+F9`) **only while detailed recording is active** (immediately unregistered on stop/exit, graceful degradation if occupied by another app) so the player can mark and capture live in-game without alt-tabbing or stealing focus.
  - List all marked moments prominently at the top of `summary.txt`.
- **Usability & Export**:
  - Track the latest exported ZIP path; clicking「打开反馈文件夹」opens Explorer selecting that file (`/select,<zip>`) when present, otherwise opens the folder.
  - Preserve 100% `session.jsonl` replay compatibility with `RecordingReplay`.

## Non-Goals & Anti-Goals

- **No auto-upload / telemetry**: All logs and screenshots remain strictly local until the user explicitly exports and shares a ZIP.
- **No permanent unexported sensitive files on disk**: Unchecking screenshots immediately deletes all PNGs in the active temp session folder and advances `ImageGeneration`; Clear Cache and normal shutdown delete the temp session folder; startup sweeps any orphaned `.sessions\*` folders left by a prior crash. Exported `OWTranslator-*.zip` files are never deleted automatically.
- **No PII in Basic Log or `summary.txt`**: API keys, proxy credentials, `DisplayName`, chat bodies, and player names never enter Basic Log or `summary.txt`.
- **No game hooks / injection**: Temporary hotkey uses standard Win32 `RegisterHotKey` on the app's own HWND.

## Approaches Considered

1. **Plan A (Selected) — Noise Deduplication + Smart Keyframe Screenshots + Disk-Backed Controllable Session**:
   - Trades modest refactoring (`IFeedbackStore` + `DiskFeedbackStore` + post-OCR screenshot trigger + temp session cleanup) for solving *both* duration/memory limits and missing-screenshot completeness permanently.
2. **Plan B (Rejected) — In-Memory Limit Bump Only**:
   - Raising memory limits (e.g., 2h / 64 MiB) is smaller, but still spikes resident RAM by 64–96 MiB during Overwatch 2 gameplay and keeps the uncontrollable stop-on-pause / sliding-window lifecycle.

## Architecture Decisions (Builder Calls)

- **Storage abstraction (`IFeedbackStore` in `OwTranslator.Core.Pipeline`)**:
  - `FeedbackLog` implements `IFeedbackStore` (in-memory ring buffer, default `WindowMs = 2 * 60 * 60 * 1000` ms, configurable constructor parameter for fast unit tests).
  - `DiskFeedbackStore` implements `IFeedbackStore` for detailed sessions under `<diagnosticsDir>\.sessions\<id>\`, writing `session.jsonl` sequentially and storing PNGs under `frames\`. Rolling eviction deletes oldest unmarked PNGs first when total disk usage exceeds `capacityBytes`, keeping `session.jsonl` intact and replayable (single initial `start` checkpoint exported).
- **Screenshot trigger (`FieldRecording.SampleOcrOutcome` + `RememberFrame` + `MarkMoment`)**:
  - `ScreenshotCaptureMode { SmartKeyframe, Periodic500ms }` enum in `OwTranslator.Core.Pipeline`.
  - `PipelineCoordinator` remembers the latest valid frame on `TryBeginOcr` (and still feeds legacy env-var recordings), then invokes `SampleOcrOutcome` in `CompleteOcr` and `CancelOcr`/error paths.
- **State-change noise deduplication (`AppRuntimeHost`)**:
  - Track last logged `(kind, payloadSignature, timestampMs)` for `blocked` / `busy` / `unavailable`; only emit when state changes or `>= 10_000 ms` elapsed.
- **Temporary in-game marker hotkey (`MainWindow.Debug.cs`)**:
  - Dedicated Win32 `RegisterHotKey` ID `0x2F01` (`Ctrl+Alt+F9`, `MOD_NOREPEAT`) registered only while detailed recording is active, unregistered immediately on stop/clear/exit, never touching `GlobalHotkeyManager`'s user-bound chords.
