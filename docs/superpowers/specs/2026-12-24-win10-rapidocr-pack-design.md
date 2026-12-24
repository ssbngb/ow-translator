# Win10 External RapidOCR Extension Pack & Isolated Worker (Phase 2 Design)

**Date:** 2026-12-24
**Branch:** `experiment/rapidocr-korean` (rebased on `main` `cdac00a`)
**Status:** Approved by user

## Intent & Problem Statement

Windows 11 users have built-in OneOCR (isolated worker) with high accuracy across EN/KO/JA/ZH chat. Windows 10 users cannot redistribute private Microsoft OneOCR binaries and must fall back to `Windows.Media.Ocr`, which lacks Korean/Japanese packs by default and produces poor accuracy on Overwatch 2's outlined translucent fonts.

Phase 1 (`c2bfaee`) proved a pure-ONNX-Runtime PP-OCRv5 dual-model engine (`ch_PP-OCRv5` + `korean_PP-OCRv5`) with CTC colon-slice body routing and deterministic foreground-ink caching passes both hard gates (`177–188 ms` CPU/frame on 12-line dynamic translucent scroll, `13/16` mixed-script Korean jamo accuracy, zero `SkiaSharp`/`Clipper2Lib`/`RapidOcrNet`, clean `OwTranslator.Core`).

Phase 2 packages this engine into a **production-grade, optional Win10 OCR extension pack** that:
- Keeps the main release package at `~6.9 MiB` with **zero** `Microsoft.ML.OnnxRuntime` / `onnxruntime.dll` / model bloat and **zero** changes/relaxations to `scripts/audit-release.ps1`.
- Isolates ONNX Runtime native execution inside a child process (`OwTranslator.App.exe --rapidocr-worker`) guarded by a Win32 Job Object and named pipe, matching `--oneocr-worker`'s crash safety.
- Works identically on both framework-dependent portable builds and self-contained main builds by loading the extension pack via `AssemblyLoadContext` inside the main app's `--rapidocr-worker` child process.
- Cuts Win10 in-match CPU duty cycle further via per-engine patrol throttling (`500 ms` burst / `1000 ms` steady).
- Provides a seamless in-app installation experience (one-click online download with proxy + mirror fallback + SHA-256 verification, offline ZIP import, hot-reload without restart, and clean uninstall).

## Goals

1. **Zero ONNX in Main Projects**:
   - Move `RapidImageOps`, `RapidBoxDetector`, `RapidLineReader`, `RapidChatRecognizer`, `RapidFrameCache`, and `RapidOcrEngine` into a dedicated `src/OwTranslator.RapidOcrWorker` project (the sole project referencing `Microsoft.ML.OnnxRuntime`).
   - Remove `Microsoft.ML.OnnxRuntime` from `OwTranslator.Ocr.csproj` and `OwTranslator.App.csproj`.
2. **Isolated `--rapidocr-worker` Process via `AssemblyLoadContext`**:
   - Define a tiny shared contract `IExternalOcrSession` + `ExternalOcrScanStats` in `OwTranslator.Core.Pipeline`.
   - `OwTranslator.RapidOcrWorker.RapidOcrPackEntry` implements `IExternalOcrSession`.
   - `OwTranslator.App.exe --rapidocr-worker <pipeName> <packDir>` validates the installed pack (`pack-manifest.json` + SHA-256 + pinned model hashes), loads `OwTranslator.RapidOcrWorker.dll` and its managed/native dependencies (`Microsoft.ML.OnnxRuntime.dll`, `onnxruntime.dll`) from `<packDir>` via `AssemblyDependencyResolver`, and serves frames over a dedicated `RapidOcrPipeProtocol` carrying `CapturedAtMs`, `CaptureGeneration`, `TimelineEpoch`, and returning `OcrLine[]` + `ExternalOcrScanStats`.
   - `RapidOcrWorkerClient` manages lifecycle, Job Object auto-kill, `12s` startup timeout / `3.5s` frame timeout, single automatic crash recovery, and clean shutdown before pack uninstall/upgrade.
3. **Pack Packaging, Validation & Installation**:
   - `scripts/publish-ocr-pack.ps1` builds `OwTranslator.RapidOcrWorker`, bundles the 5 verified PP-OCRv5 model/dict files, emits `pack-manifest.json` (format 1, full SHA-256 list), and produces `dist/OWTranslator-ocr-pack-win-x64.zip` + `.sha256`.
   - `RapidOcrPackValidator` verifies manifest schema, safe relative paths, no reparse points/symlinks, max uncompressed size (`150 MiB`), per-file SHA-256, and pinned PP-OCRv5 model hashes.
   - `RapidOcrPackInstaller` supports:
     - **One-click online install**: respects `ProxyConfig`, tries GitHub Release `OWTranslator-ocr-pack-win-x64.zip` asset (plus optional configurable mirror URLs), reports progress, verifies SHA-256, and stages/swaps atomically into `%LocalAppData%\OWTranslator\ocr-pack\`.
     - **Offline ZIP import**: accepts a user-selected ZIP and runs the identical atomic verify-and-install pipeline.
     - **Clean uninstall**: stops active worker first to release native DLL locks, then removes `ocr-pack\`.
4. **Win10 `Auto` Priority & Patrol Throttling**:
   - `OcrRuntimeManager` `Auto` order: **`OneOCR (Ready/Recovering) → RapidOCR pack (Ready/Recovering) → Windows OCR`**.
   - `IPatrolCadenceProvider` interface in `OwTranslator.Core.Pipeline` lets `AdaptivePatrolScheduler` use **`500 ms` burst / `1000 ms` steady** for `RapidOcrWorkerClient` while keeping `250 ms / 750 ms` for OneOCR & Windows OCR.
   - UI updates in `PageGlossaryOcr` (extension pack management card: status, progress bar, one-click install, offline ZIP import, uninstall, recheck; updated mode label) and `PageDashboard` (guided Win10 upgrade prompt when running on Windows OCR without the pack installed).

## Non-Goals & Anti-Goals

- **No bundling of `onnxruntime.dll` or models in the main release ZIP**: `audit-release.ps1` rules remain untouched and strictly enforced.
- **No game hooks/injection**: Capture remains BitBlt-based; worker only processes BGRA chat crops over a `CurrentUserOnly` named pipe.
- **No silent auto-downloads**: Downloading the ~25–30 MiB OCR pack happens only on explicit user click.

## Approaches Considered

1. **Single All-In-One External Pack ZIP (`OWTranslator-ocr-pack-win-x64.zip`) + `AssemblyLoadContext` Worker Host (Selected)**:
   - One ZIP contains worker DLL + ORT + 5 models + `pack-manifest.json` (SHA-256). Works identically for online install and offline ZIP import, works for both portable and self-contained main builds without shipping a second .NET runtime, and avoids version drift between runtime and models.
2. **Split Runtime ZIP + Separate ModelScope Model Downloads (Rejected)**:
   - Adds version-matching complexity, partial-install failure states, and a multi-step offline install story.
