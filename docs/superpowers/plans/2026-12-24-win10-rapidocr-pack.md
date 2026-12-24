# Win10 External RapidOCR Extension Pack & Isolated Worker (Phase 2) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Decouple ONNX Runtime out of `OwTranslator.Ocr`/`OwTranslator.App` into an external `OwTranslator.RapidOcrWorker` extension pack loaded inside an isolated `--rapidocr-worker` child process via `AssemblyLoadContext`, add atomic online/offline pack installation + SHA-256 verification, add per-engine Win10 patrol throttling (`500ms / 1000ms`), and upgrade `Auto` OCR priority and UI.

**Architecture:** `OwTranslator.Core` defines `IExternalOcrSession`, `ExternalOcrScanStats`, and `IPatrolCadenceProvider`. `src/OwTranslator.RapidOcrWorker` owns all ONNX Runtime code and implements `RapidOcrPackEntry : IExternalOcrSession`. `OwTranslator.Ocr` (now zero-ONNX) hosts `RapidOcrPipeProtocol`, `RapidOcrPackValidator`, `RapidOcrPackInstaller`, `RapidOcrWorkerHost` (using `AssemblyLoadContext` + `AssemblyDependencyResolver`), and `RapidOcrWorkerClient` (with `JobObjectGuard` + `500/1000ms` cadence). `scripts/publish-ocr-pack.ps1` packages the worker + 5 PP-OCRv5 models + `pack-manifest.json` into `OWTranslator-ocr-pack-win-x64.zip`.

**Tech Stack:** .NET 10, C# 14, WPF, `System.Runtime.Loader.AssemblyLoadContext`, `System.IO.Pipes`, `Microsoft.ML.OnnxRuntime 1.27.0` (worker project only), PowerShell.

**Spec:** [2026-12-24-win10-rapidocr-pack-design.md](file:///C:/Users/Admin/Desktop/OVERWATCH-TRANSLATOR/docs/superpowers/specs/2026-12-24-win10-rapidocr-pack-design.md)

## Global Constraints

- `OwTranslator.App.csproj` and `OwTranslator.Ocr.csproj` MUST have zero `Microsoft.ML.OnnxRuntime` references.
- `scripts/audit-release.ps1` MUST pass unchanged on a clean publish of `OwTranslator.App`.
- `RapidOcrPipeProtocol` MUST transmit `CapturedAtMs`, `CaptureGeneration`, and `TimelineEpoch` so `RapidFrameCache` foreground-ink TTLs and generation invalidations work identically across the process boundary.
- Pack installation/uninstallation MUST stop any running RapidOCR worker before mutating `%LocalAppData%\OWTranslator\ocr-pack\`, verify every file SHA-256 + pinned PP-OCRv5 model hashes, reject path traversal / symlinks / oversized archives (`> 150 MiB`), and hot-reload `OcrRuntimeManager` without restarting the app.
- Full verification before completion: Release build (0 warnings, 0 errors), full test suite, end-to-end `--rapidocr-worker` IPC test with a freshly published local OCR pack, and clean `publish-portable.ps1` + `audit-release.ps1` check.

## Review Focus

1. **Corrupted or tampered offline ZIP import**: Importing a ZIP with a bad SHA-256, `../` path traversal, wrong model file, or missing manifest must fail cleanly without disturbing any previously installed working pack (pinned in Task 3).
2. **Process-boundary frame cache & generation invalidation**: Sending frames with advancing `CapturedAtMs` and changing `CaptureGeneration` through `RapidOcrWorkerClient` must preserve foreground-ink cache reuse (`Reused > 0`) and invalidate when `CaptureGeneration` bumps (pinned in Task 4).
3. **Worker crash isolation & recovery**: If the `--rapidocr-worker` child process exits unexpectedly mid-frame, `RapidOcrWorkerClient` must drop only that frame, recover once automatically, and never crash the main host (pinned in Task 4).
4. **Uninstall / Upgrade while worker holds native DLL lock**: Calling uninstall or importing an updated pack while `onnxruntime.dll` is loaded in the child worker must terminate the worker cleanly first so file deletion/swap succeeds without `UnauthorizedAccessException` / `IOException` (pinned in Task 5).
5. **Win10 `Auto` fallback and hot-swap**: When OneOCR is unavailable, `OcrRuntimeManager` in `Auto` mode must use `WindowsOcr` before pack install, automatically switch to `RapidOcr` immediately after pack install, and fall back to `WindowsOcr` immediately after uninstall (pinned in Task 5).

---

### Task 1: Core Contracts (`IExternalOcrSession`, `ExternalOcrScanStats`, `IPatrolCadenceProvider`) & Per-Engine Patrol Throttling

**Files:**
- Create: `src/OwTranslator.Core/Pipeline/ExternalOcrContracts.cs`
- Modify: `src/OwTranslator.Core/Pipeline/AdaptivePatrolScheduler.cs`
- Test: `tests/OwTranslator.Core.Tests/AdaptivePatrolSchedulerTests.cs` (or new `ExternalOcrContractsTests.cs`)

**Interfaces:**
- Produces in `OwTranslator.Core.Pipeline`:
  - `public readonly record struct ExternalOcrScanStats(string Path, int Boxes, int Reused, int Korean);`
  - `public interface IExternalOcrSession : IDisposable { IReadOnlyList<OcrLine> Recognize(CaptureFrame frame, double scaleOverride, out ExternalOcrScanStats? stats, CancellationToken cancellationToken = default); }`
  - `public interface IPatrolCadenceProvider { int BurstIntervalMs { get; } int SteadyIntervalMs { get; } }`
- `AdaptivePatrolScheduler.TryBegin` reads `(burstMs, steadyMs)` from `engine as IPatrolCadenceProvider` (defaulting to `(250, 750)`), applying `burstMs` to burst/candidate/retry cadence and `steadyMs` to steady pixel-change cadence and comparison interval.

- [ ] **Step 1: Write failing unit test verifying `AdaptivePatrolScheduler` honors custom `(500, 1000)` cadence while default engines keep `(250, 750)`**
- [ ] **Step 2: Run test to verify RED**
- [ ] **Step 3: Create `ExternalOcrContracts.cs` and update `AdaptivePatrolScheduler.cs`**
- [ ] **Step 4: Run tests to verify GREEN and commit**

---

### Task 2: Extract `OwTranslator.RapidOcrWorker` Project & Remove ONNX from `OwTranslator.Ocr`

**Files:**
- Create: `src/OwTranslator.RapidOcrWorker/OwTranslator.RapidOcrWorker.csproj`
- Create: `src/OwTranslator.RapidOcrWorker/RapidOcrPackEntry.cs` (implements `IExternalOcrSession`)
- Move: `RapidImageOps.cs`, `RapidBoxDetector.cs`, `RapidLineReader.cs`, `RapidChatRecognizer.cs`, `RapidFrameCache.cs`, `RapidOcrEngine.cs` from `src/OwTranslator.Ocr/` to `src/OwTranslator.RapidOcrWorker/` (keep namespace `OwTranslator.Ocr` or `OwTranslator.RapidOcrWorker` — using `OwTranslator.RapidOcrWorker` cleanly separates assemblies; update `OcrPatrol.cs` to read `ExternalOcrScanStats` via an interface `IScanStatsProvider` in `OwTranslator.Ocr` instead of casting to `RapidOcrEngine`!)
- Modify: `src/OwTranslator.Ocr/OwTranslator.Ocr.csproj` (REMOVE `Microsoft.ML.OnnxRuntime`!)
- Modify: `src/OwTranslator.Ocr/OcrPatrol.cs` (use `IScanStatsProvider`)
- Modify: `OwTranslator.sln`, `tests/OwTranslator.Core.Tests/OwTranslator.Core.Tests.csproj`, `tests/OwTranslator.Ocr.Smoke/OwTranslator.Ocr.Smoke.csproj`
- Update: `src/OwTranslator.App/Runtime/AppRuntimeHost.cs` (temporarily pass `null` or placeholder until Task 4/5 wires `RapidOcrWorkerClient`)

- [ ] **Step 1: Create `OwTranslator.RapidOcrWorker` project and `RapidOcrPackEntry : IExternalOcrSession`, move RapidOCR engine files, add to `OwTranslator.sln`, and remove `Microsoft.ML.OnnxRuntime` from `OwTranslator.Ocr.csproj`**
- [ ] **Step 2: Verify `OwTranslator.Ocr` and `OwTranslator.App` build cleanly with ZERO `Microsoft.ML.OnnxRuntime` dependency in `bin/Release`**
- [ ] **Step 3: Run `RapidOcrOptimizationTests` (now testing `OwTranslator.RapidOcrWorker`) and verify all pass; commit**

---

### Task 3: Pack Manifest, SHA-256 Validator & Atomic Online/Offline Installer (`RapidOcrPackManager`)

**Files:**
- Create: `src/OwTranslator.Ocr/RapidOcr/RapidOcrPackManifest.cs` (manifest DTO + pinned PP-OCRv5 model SHA-256 constants + `PackInstallProgress` + `RapidOcrPackStatus`)
- Create: `src/OwTranslator.Ocr/RapidOcr/RapidOcrPackValidator.cs` (validates ZIP entries & installed directory: safe paths, no symlinks, <= 150 MiB, SHA-256 of every file, pinned model hashes)
- Create: `src/OwTranslator.Ocr/RapidOcr/RapidOcrPackInstaller.cs` (atomic stage-and-swap install from local ZIP or HTTP/GitHub Release + mirror URLs with `ProxyConfig` & progress reporting, plus clean uninstall)
- Test: `tests/OwTranslator.Core.Tests/RapidOcrPackTests.cs`

**Interfaces:**
- Produces:
  - `RapidOcrPackValidator.ValidateInstalledPack(string packDirectory)` → `RapidOcrPackStatus`
  - `RapidOcrPackInstaller.InstallFromZipAsync(string zipPath, string targetDirectory, IProgress<PackInstallProgress>? progress, CancellationToken ct)`
  - `RapidOcrPackInstaller.DownloadAndInstallAsync(HttpClient client, IReadOnlyList<Uri> candidateUrls, string targetDirectory, IProgress<PackInstallProgress>? progress, CancellationToken ct)`
  - `RapidOcrPackInstaller.Uninstall(string targetDirectory)`

- [ ] **Step 1: Write failing tests in `tests/OwTranslator.Core.Tests/RapidOcrPackTests.cs`** covering valid pack install/validate, corrupted SHA-256 rejection preserving prior pack, path-traversal ZIP rejection, missing/wrong model hash rejection, online download via fake `HttpMessageHandler` with fallback to mirror #2, and clean uninstall.
- [ ] **Step 2: Run tests to verify RED**
- [ ] **Step 3: Implement `RapidOcrPackManifest.cs`, `RapidOcrPackValidator.cs`, `RapidOcrPackInstaller.cs`**
- [ ] **Step 4: Run tests to verify GREEN and commit**

---

### Task 4: Isolated `--rapidocr-worker` Protocol, `AssemblyLoadContext` Host & Resilient Worker Client

**Files:**
- Create: `src/OwTranslator.Ocr/RapidOcr/RapidOcrPipeProtocol.cs` (binary header carrying `CapturedAtMs`, `CaptureGeneration`, `TimelineEpoch` + JSON response with `Lines` + `Stats`)
- Create: `src/OwTranslator.Ocr/RapidOcr/RapidOcrWorkerHost.cs` (`AssemblyLoadContext` + `AssemblyDependencyResolver`, `SetErrorMode`, `NamedPipeServerStream`, `--rapidocr-worker --self-test`)
- Create: `src/OwTranslator.Ocr/RapidOcr/RapidOcrWorkerClient.cs` (implements `IOcrEngine`, `IPatrolCadenceProvider` (`500ms / 1000ms`), `IScanStatsProvider`, `IAsyncDisposable`, `IDisposable`, uses `JobObjectGuard`, `12s` startup / `3.5s` frame timeout, single auto-recovery)
- Modify: `src/OwTranslator.App/Program.cs` (dispatch `--rapidocr-worker`)
- Create: `scripts/publish-ocr-pack.ps1` (builds `OwTranslator.RapidOcrWorker`, bundles 5 verified PP-OCRv5 models, writes `pack-manifest.json`, zips to `dist/OWTranslator-ocr-pack-win-x64.zip` + `.sha256`)
- Test: `tests/OwTranslator.Core.Tests/RapidOcrWorkerTests.cs`

- [ ] **Step 1: Write failing tests in `tests/OwTranslator.Core.Tests/RapidOcrWorkerTests.cs`** covering:
  - `RapidOcrPipeProtocol` round-trip preserving `CapturedAtMs`, `CaptureGeneration`, `TimelineEpoch`, `OcrLine[]`, and `ExternalOcrScanStats`.
  - `RapidOcrWorkerClient` exposes `BurstIntervalMs == 500`, `SteadyIntervalMs == 1000`, handles crash recovery once and marks unavailable after repeated crashes.
  - End-to-end isolated child worker test (`OwTranslator.App.exe --rapidocr-worker --self-test` + pipe session round-trip).
- [ ] **Step 2: Run tests to verify RED**
- [ ] **Step 3: Implement `RapidOcrPipeProtocol.cs`, `RapidOcrWorkerHost.cs`, `RapidOcrWorkerClient.cs`, wire `Program.cs`, and create `scripts/publish-ocr-pack.ps1`**
- [ ] **Step 4: Run tests to verify GREEN and commit**

---

### Task 5: `OcrRuntimeManager` Auto Priority, `AppRuntimeHost` Hot-Swap, UI Pack Management & End-to-End Verification

**Files:**
- Modify: `src/OwTranslator.Ocr/OcrRuntimeManager.cs` (`Auto` order: `OneOCR → RapidOCR → WindowsOcr`; add `ReplaceRapidOcr(IOcrEngine? replacement)`)
- Modify: `src/OwTranslator.App/Runtime/AppRuntimeHost.cs` (wire `RapidOcrWorkerClient` backed by `%LocalAppData%\OWTranslator\ocr-pack\`, add `GetRapidOcrPackStatus()`, `InstallRapidOcrPackFromZipAsync(...)`, `DownloadAndInstallRapidOcrPackAsync(...)`, `UninstallRapidOcrPackAsync()`, `RefreshRapidOcrPack()` — all cleanly stopping/disposing the worker before disk mutations and hot-swapping `OcrRuntimeManager`; surface `RuntimeStatusSnapshot.RapidOcrPackInstalled` / Win10 install prompt)
- Modify: `src/OwTranslator.App/Runtime/RuntimeStatus.cs`
- Modify: `src/OwTranslator.App/UI/MainWindow.xaml` (rename combo item to「增强 OCR（Win10 扩展包，隔离进程）」, add「Win10 增强 OCR 扩展包」management card in `PageGlossaryOcr` with status, progress bar, 一键下载安装, 导入离线 ZIP, 卸载, 重新检测; add dashboard install hint when running Windows OCR without pack)
- Modify: `src/OwTranslator.App/UI/MainWindow.xaml.cs` (pack UI handlers + status updates)
- Test: `tests/OwTranslator.Core.Tests/OcrRuntimeManagerTests.cs`, `tests/OwTranslator.Core.Tests/AppRuntimeHostTests.cs`, `tests/OwTranslator.Core.Tests/WindowInteractionTests.cs`

- [ ] **Step 1: Write failing tests** for:
  - `OcrRuntimeManager` `Auto` priority (`OneOCR > RapidOCR > WindowsOcr`) and `ReplaceRapidOcr` hot-swap.
  - `AppRuntimeHost` pack install/uninstall lifecycle (stops worker, installs pack, auto-switches engine, uninstalls pack, falls back to Windows OCR).
  - `WindowInteractionTests` verifying the new pack card controls and labels render cleanly in Dark/Light themes.
- [ ] **Step 2: Run targeted tests to verify RED**
- [ ] **Step 3: Implement changes in `OcrRuntimeManager.cs`, `AppRuntimeHost.cs`, `RuntimeStatus.cs`, `MainWindow.xaml`, `MainWindow.xaml.cs`**
- [ ] **Step 4: Run full Release build + full test suite + `scripts/publish-ocr-pack.ps1` end-to-end real worker test + `scripts/publish-portable.ps1` & `scripts/audit-release.ps1` verification**
- [ ] **Step 5: Commit Task 5 and update `docs/experiments/rapidocr-korean.md`**
