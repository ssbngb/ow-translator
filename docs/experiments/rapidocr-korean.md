# RapidOCR chat experiment

### December 24: Phase 2 external OCR pack & isolated worker (Win10 release architecture)

- **Main app is now 100% ONNX-free (`~6.9 MiB`)**: All ONNX Runtime code (`RapidImageOps`, `RapidBoxDetector`, `RapidLineReader`, `RapidChatRecognizer`, `RapidFrameCache`, `RapidOcrEngine`) moved to `src/OwTranslator.RapidOcrWorker` implementing `IExternalOcrSession` (`RapidOcrPackEntry`). Neither `OwTranslator.Ocr` nor `OwTranslator.App` references `Microsoft.ML.OnnxRuntime`, so `scripts/publish-portable.ps1` and `scripts/audit-release.ps1` pass unchanged with zero ONNX binaries in the main release.
- **Isolated `--rapidocr-worker` child process**: `OwTranslator.App.exe --rapidocr-worker <pipe> <packDir>` validates `%LocalAppData%\OWTranslator\ocr-pack\pack-manifest.json` (all file SHA-256 + pinned PP-OCRv5 model hashes), loads `OwTranslator.RapidOcrWorker.dll`, `Microsoft.ML.OnnxRuntime.dll`, `System.Numerics.Tensors.dll`, and `runtimes/win-x64/native/onnxruntime.dll` via `AssemblyLoadContext` + `AssemblyDependencyResolver`, and communicates over `RapidOcrPipeProtocol` (preserving `CapturedAtMs`, `CaptureGeneration`, `TimelineEpoch`, and `ExternalOcrScanStats` across the process boundary). Guarded by `JobObjectGuard` with `12s` startup timeout, `3.5s` frame timeout, and single automatic crash recovery.
- **Win10 `Auto` priority & patrol throttling**: `OcrRuntimeManager` `Auto` order is now `OneOCR → RapidOCR extension pack → Windows OCR`. `RapidOcrWorkerClient` implements `IPatrolCadenceProvider` (`500 ms` burst / `1000 ms` steady vs `250 / 750 ms` for OneOCR & Windows OCR).
- **In-app pack management & packaging**: `PageGlossaryOcr` includes one-click online install (proxy-aware + mirror fallback), offline ZIP import (`OWTranslator-ocr-pack-win-x64.zip`), recheck, and clean uninstall (stopping the worker before deleting DLLs, hot-swapping `OcrRuntimeManager` with no restart). Build the extension pack locally with:

```powershell
.\scripts\publish-ocr-pack.ps1
dotnet run --project tests/OwTranslator.Ocr.Smoke -c Release -- --rapidocr-worker-smoke "src/OwTranslator.App/bin/Release/net10.0-windows10.0.19041.0/OwTranslator.App.exe" "dist/OWTranslator-ocr-pack-win-x64.zip"
```

## PP-OCRv5 dual recognizer (local replay benchmarks)

Run both commands, restart the app, then choose **词典与 OCR → 实验 RapidOCR**.
If only the Korean model is installed, the original Korean path remains available.
Auto selection still prefers OneOCR with Windows OCR fallback.

```powershell
.\scripts\download-rapidocr-korean-model.ps1 -InstallForApp
.\scripts\download-rapidocr-chinese-model.ps1 -InstallForApp
dotnet run --project tests/OwTranslator.Ocr.Smoke -c Release -- --rapidocr-dual-replay "$env:LOCALAPPDATA/OWTranslator/rapidocr-korean" "$env:LOCALAPPDATA/OWTranslator/rapidocr-chinese"
dotnet run --project tests/OwTranslator.Ocr.Smoke -c Release -- --rapidocr-realistic-replay "$env:LOCALAPPDATA/OWTranslator/rapidocr-korean" "$env:LOCALAPPDATA/OWTranslator/rapidocr-chinese"
```

### December 24: Phase 1 pure-ORT refactor (Win10 track)

- **Removed `RapidOcrNet`, `SkiaSharp` (`libSkiaSharp.dll` ~10.9 MiB), `Clipper2Lib`, `[UnsafeAccessor]` reflection (RapidOCR), and `RapidJamoCrop`'s 6-word allowlist** across `OwTranslator.Ocr`, `OwTranslator.App`, and `OwTranslator.Ocr.Smoke`. `OwTranslator.Ocr` now depends directly on `Microsoft.ML.OnnxRuntime` 1.27.0 with pure-managed `RapidImageOps` (fused crop/resize/NCHW + Mitchell bicubic for recognition + channel-color foreground matting) and pure-managed DBNet connected-component postprocessing (`RapidBoxDetector`, including same-row fragment merging and trailing same-channel ink extension).
- **CTC colon-slice body routing**: `RapidLineReader.DecodeDetailed` emits per-token CTC timestep spans, locating the `[Sender]:` colon boundary and snapping to the post-colon ink gap so only the body slice is sent to `korean_PP-OCRv5`. Chinese/Japanese nicknames no longer dilute short Korean body confidence or disappear into `[]:...`.
- **Deterministic foreground-ink row cache + 2-thread CPU cap**: `RapidFrameCache.MatchBoxes` matches OW chat channel-colored foreground ink bitmasks (`BitOperations.PopCount`) sequentially before parallel recognition, surviving vertical scrolling and bright moving translucent backdrops with per-row TTLs (3.5s normal colored rows, 1.0s short/neutral rows) and deterministic staggered refresh (oldest expired row first, max 1/frame). Detector enables ORT arena/memory pattern for its fixed capture-region shape while dynamic-width recognizers keep them disabled; detector and recognition workers are capped at 2 threads.
- **Core cleanup**: Reverted the four RapidOCR-specific workarounds in `OwTranslator.Core` (`AllowLocalGlossary`, `MultiFrameConsensus` script conflict, `OcrRowMatch.IsKoreanStrokeJitter`, `TimelineAligner.IsDamagedNeighbor`). `OwTranslator.Core` now differs from `main` only by `OcrEngineMode.RapidOcr` and RapidOCR scan counters in `FeedbackLog`.

Benchmark comparison (same Win11 Ryzen 9 8945HX, Release, 1.5×; synthetic translucent dynamic backdrop — real Win10 gameplay screenshots still pending):

| Suite / Metric | Previous (`RapidOcrNet` + `SkiaSharp`) | Phase 1 (Pure ORT + Ink Cache + CTC Slice) |
| --- | ---: | ---: |
| Realistic 12-line translucent scroll — CPU ms/frame | 537.5 | **177.3–188.3** (-65% to -67%) |
| Realistic 12-line translucent scroll — Wall P50 / P95 (ms) | 184.2 / 215.2 | **86.7–89.5 / 122.1–126.5** |
| Realistic 12-line translucent scroll — Cache reuse | 0.0% (0/242) | **83.3% (200/240)** |
| Realistic 12-line translucent scroll — Korean rechecks | 80.2% (194/242) | **12.1% (29/240)** |
| Realistic 12-line translucent scroll — Peak WS (MiB) | 335.6 | **289.7–292.6** (-43 MiB) |
| Realistic 12-line translucent scroll — Exact body / full | 132/240 (55.0%) / 128/240 | **189/240 (78.8%) / 185/240** (205/240 semantic, 100% deterministic) |
| Realistic MixedJamo (16 hard cases) — Exact body / full | 4/16 (25.0%) / 3/16 | **13/16 (81.2%) / 12/16 (75.0%)** |
| Original 104 synthetic — Cold first frame / Peak WS | 698.9 ms / 230.3 MiB | **467.8 ms / 198.1 MiB** |
| Original 104 synthetic — Bodies (56 / 32 / 16) | 56/56, 32/32, 15/16 (103/104) | **56/56, 31/32, 16/16 (103/104)** |
| Original 4-line scrolling — P50 / CPU ms/frame | 60.7 ms / 94.9 ms | **47.4 ms / 74.8 ms** |

### December 21: Fix 3 review

Rows with a body of at most three characters and rows with a bracketed prefix
but no colon require identical crop pixels for cache reuse. The background
threshold could otherwise hide dim strokes visible to the short Korean recheck.
Unchanged frames and exactly matching scrolled crops still use the cache.
The damaged-neighbor rule also checks the anchor's original chat channel before
treating the two rows as history.

Release: 1,482 tests passed. The two December 20 recordings (2,069 and 1,809 OCR
frames) produced the same sequences as Fix 2 when replaying the recorded OCR
text. Reprocessing the 64 available screenshots from the later recording with
their original capture timestamps and backfilling the results also preserved
the Fix 2 outcome. A separate two-pass OCR benchmark on those 64 screenshots
produced identical text digests; crop reuse went from 20 to 14 of 526 detected
boxes. This sample does not establish a speed gain or live capture behavior.

### December 20: allocation, memory and field replay

The experimental ZIP includes both recognizers under `models/v5`. Choose **实验 RapidOCR**.
Local development runs can still use the installation scripts above. For a field replay,
run the download scripts **without** `-InstallForApp` to populate the two dist folders.

```powershell
dotnet run --project tests/OwTranslator.Ocr.Smoke -c Release -- --rapidocr-field <png-directory> dist/field.csv 2
```

The command reads sorted PNGs recursively, advances capture time by 350 ms per image and
resets the capture generation between passes. It measures OCR after decoding and logs text
digests rather than chat content. No translation requests are made. Treat the CSV as local
diagnostic data. For comparisons, use the same input order, build configuration and machine.

December 17 gameplay captures, Windows 11, 602 × 530, 1.5×, Release. December 20's basic
log had no screenshots. Same 100 dense frames twice (12.52 returned lines/frame), cold start
included. Every ordered OCR text digest matched the original engine. This is an equivalence
check; the real images have no independent labels.

| First 200 frames | Previous | Optimized |
| --- | ---: | ---: |
| Mean OCR time (ms) | 391.4 | 332.6 |
| Median OCR time (ms) | 386.8 | 325.7 |
| CPU ms/frame across threads | 1085.5 | 911.1 |
| Managed allocation per OCR call (MiB) | 634.1 | 0.85 |
| Gen 2 collections in replay process | 242 | 39 |
| Mean process working set sampled after each frame (MiB) | 505.2 | 359.2 |

Third optimized pass mean working set 393.9 MiB vs 394.5 MiB on pass two. The optimized
process peaked at 461 MiB across three passes. These are replay-process measurements, not
the full application during a match. In 55 additional mixed frames 14 low-detail frames
skipped detection (mean 0.74 ms), with no changed text vs the same recognizer before the
low-detail shortcut. Synthetic 1.5× accuracy remained 103/104 bodies and 98/104 full.

Detection now uses one reusable input tensor and the existing RapidOcrNet 3.0.0 box
postprocessor. The adapter binds version-specific members and falls back to the public
detector on missing members. Recheck allocation and output digests on dependency upgrades.
The dynamic-width recognizers use pooled input, disabled CPU arenas/memory patterns and
direct CTC decoding. Before resize, exact matches bypass inference. Empty detection allows
brief skips of low-detail scenes; a changed bright pixel invalidates approximate row reuse.
The next scan after one second forces a recheck of approximations. Real row reuse is
conservative (87/3846 detected boxes in the dense replay). Basic log summaries now include
these counters and sampled peak working set. AI defaults and the DeepSeek preset use 5000 ms;
explicit saved timeout and thinking settings are preserved until edited.

### Previous results: numeric recheck and frame reuse

The Korean recognizer trims about 1/12 of the detected crop height on each side vertically.
The general recognizer also requests a second reading for digits alone and digit-led text
containing Han characters. A confident numeric result requires the same digits in a Korean
expansion. A numeric-only candidate cannot replace a confident nonnumeric body.

The cache keeps one snapshot in memory. Unchanged frames bypass inference. After scrolling,
only text with matching original pixels across both crop bounds plus a margin is reused;
boxes always come from the current detection. Changes in capture generation, timeline, image
dimensions, stride or scaled dimensions invalidate the snapshot.

Win11 Release, 1.5×, synthetic WPF images. All three sets informed tuning:

| Set | Body | Body + sender + channel |
| --- | --- | --- |
| Original | 56/56 | 52/56 |
| Additional names and sizes | 32/32 | 31/32 |
| Numeric controls | 15/16 | 15/16 |

The body mismatch was `궁 80퍼` → `궁80퍼`. Four Genji and one Iris nickname errors remain.
Cold first frame 696.9 ms; peak process working set through the full-change timing run 280.2 MiB.

| 14 timed frames | P50 ms | P95 ms | Process CPU ms/frame |
| --- | ---: | ---: | ---: |
| All rows replaced | 105.3 | 124.1 | 270.1 |
| Scroll up three rows, append one | 70.9 | 106.4 | 120.5 |
| Identical frame | 0.77 | 1.61 | 1.1 |

Before caching, the same scrolling benchmark measured 103.8 ms P50 and 276.8 CPU ms/frame.
The scrolling and static runs measure latency only. The synthetic background is solid;
moving scenery behind translucent chat can eliminate cache hits. No Win10 or game capture yet.

### Previous dual-model baseline

The C# engine detects horizontal text once (640 px maximum side, unclip ratio 1.35).
Up to four lines run concurrently, with one ONNX thread per recognition call. The general
model reads each crop first. Confidence below 0.95, an empty body or a bracketed prefix
missing its colon triggers a Korean second pass. Prefer nonempty bodies above the score
floor, then compare average character confidence. This heuristic can miss confident
partial readings; the scores are not calibrated across models.

Win11 CPU Release replay at 1.5×, same WPF renderer and parser:

| Set | EN | KO | JA | ZH | Exact body | Including sender and channel |
| --- | --- | --- | --- | --- | --- | --- |
| Tuning, 14 frames | 14/14 | 12/14 | 14/14 | 14/14 | 54/56 | 49/56 |
| Validation, 8 new frames | 8/8 | 7/8 | 8/8 | 8/8 | 31/32 | 31/32 |

No split or missing rows at 1.5×. Validation varies names, messages and font sizes (16–22);
it still uses a synthetic solid background. The failure was `궁 90퍼` read as `90`.
No Win10 or live game measurements yet. The tuning set at 2× scored 55/56 bodies, 51/56 full.

First frame 659.9 ms including model loading; warmed P50/P95 102.9/123.7 ms on the
14 tuning frames (P95 is the maximum). CPU time averaged 262.5 ms/frame across threads
including one additional warm-up. Peak working set through timing was 273.7 MiB for the
whole replay process. The detector, two recognizers and dictionaries total 33.4 MiB;
this excludes native libraries and unused bundled models. The first dual prototype
ran both recognizers sequentially on every crop and took 188.6 ms P50 (49/56 bodies).

## Original Korean experiment

This branch adds an opt-in PP-OCRv5 Korean OCR mode for live testing. `Auto`, OneOCR, and Windows OCR keep their existing selection behavior. The experimental mode uses RapidOcrNet 3.0.0 with a Korean recognition model, while the detector and orientation model come from the NuGet package.

The Korean model is kept outside the application package. From the repository root, install it into the current user's local application data with:

```powershell
.\scripts\download-rapidocr-korean-model.ps1 -InstallForApp
```

With only the Korean model installed, select **词典与 OCR → 实验 RapidOCR**. Enable original-text display to distinguish OCR mistakes from translation errors.

The reproducible local benchmark command is:

```powershell
dotnet run --project tests/OwTranslator.Ocr.Smoke/OwTranslator.Ocr.Smoke.csproj -- --rapidocr-ko-replay src/OwTranslator.App/bin/Debug/net10.0-windows10.0.19041.0/OwTranslator.App.exe "$env:LOCALAPPDATA/OWTranslator/rapidocr-korean"
```

The recorded run used Windows 11 Home build 26300 and 14 generated Korean chat lines rendered in Malgun Gothic on a dark background. At 1.5× scale, RapidOCR parsed all 14 bodies, with one line-box split and 13/14 channel labels. Its cold first frame took 609 ms including model loading, then warmed recognition measured 132.4 ms median and 150.2 ms P95. OneOCR parsed 14/14 with no row splits at that scale, with 73.0 ms median and 78.2 ms P95. Windows OCR parsed 5/14, with 32.4 ms median and 37.5 ms P95. Results at 1× and 2× are saved in the ignored local file `dist/rapidocr-ko-labeled.log`.

These fixtures establish that the Korean model can run through the application pipeline. They do not represent Overwatch's outlined font, translucent chat background, compression, or live capture timing. Use the new mode in a real match or training range before drawing a quality conclusion. RapidOCR currently runs in-process and uses CPU inference, so the experiment can increase frame latency and OCR work may finish after cancellation.

The model files are pinned to RapidOCR model release `v3.10.0`; the recognition model and dictionary are SHA-256 checked by the download script. RapidOcrNet and its ONNX runtime dependency are referenced by the app only on this branch.

## Multilingual PP-OCRv6 follow-up

To check whether one third-party model can replace Windows OCR across game locales, the branch also adds a PP-OCRv6 small replay path. Install its model files with:

```powershell
.\scripts\download-rapidocr-multilingual-model.ps1 -InstallForApp
```

Run the mixed-language fixture with:

```powershell
dotnet run --project tests/OwTranslator.Ocr.Smoke/OwTranslator.Ocr.Smoke.csproj -- --rapidocr-multilingual-replay src/OwTranslator.App/bin/Debug/net10.0-windows10.0.19041.0/OwTranslator.App.exe "$env:LOCALAPPDATA/OWTranslator/rapidocr-v6-multilingual"
```

The PP-OCRv6 small model files occupy 29.79 MiB on disk. On the same 14 synthetic frames (56 total chat rows, four rows per frame), at 1.5× scale RapidOCR parsed 42/56 rows: English 14/14, Japanese 14/14, Chinese 14/14, and Korean 0/14. The model misses Korean because its multilingual language set does not include it. OneOCR parsed 56/56; Windows OCR parsed 41/56 on this machine, which had English, Korean, and Japanese recognizers installed but no Chinese recognizer selected. Warmed median/P95 per frame was 581.8/602.3 ms for RapidOCR, 93.7/106.8 ms for OneOCR, and 76.8/95.3 ms for Windows OCR. Pinning RapidOCR to two ONNX threads slowed the median to 961.5 ms without changing accuracy, so the replay keeps the library default.

For this mixed-script fixture, PP-OCRv6 is not a practical replacement: it misses Korean and is slower than both existing engines. A broader experiment would need explicit language-family model routing (including the Korean PP-OCRv5 recognizer) and real in-game screenshots before changing the default OCR mode.

## PP-OCRv5 Chinese and Tesseract follow-up

RapidOCR's [PP-OCRv5 model list](https://github.com/RapidAI/RapidOCR/blob/v3.10.0/python/rapidocr/default_models.yaml) provides a separate Chinese recognizer. Its files can be downloaded with:

```powershell
.\scripts\download-rapidocr-chinese-model.ps1
```

On the same 56 generated EN/KO/JA/ZH chat rows at 1.5× scale, PP-OCRv5 Chinese produced 37/56 exact parsed rows, with 12 split rows and a warmed median/P95 of 205.7/234.6 ms per frame. The per-script exact counts were EN 13/14, KO 0/14, JA 14/14, and ZH 10/14. This model is another language-specific option, not a single multilingual replacement.

Tesseract was tested separately using the [UB Mannheim Windows build 5.4.0.20240606](https://github.com/UB-Mannheim/tesseract/releases/tag/v5.4.0.20240606) with the official [`tessdata_fast`](https://github.com/tesseract-ocr/tessdata_fast) and [`tessdata_best`](https://github.com/tesseract-ocr/tessdata_best) model sets for English, Korean, Japanese, and Simplified Chinese. The test exported the same 14 labeled frames and called Tesseract once per frame with `--psm 6` and all four languages enabled. `tessdata_fast` returned 41/56 exact rows, 2.65% character error rate after whitespace normalization, and 462.7/486.6 ms P50/P95 per frame. The larger `tessdata_best` files returned 37/56 exact rows, 4.42% character error rate, and 710.9/866.0 ms. Here, the CLI timing includes starting a Tesseract process for each frame, so it represents this simple integration path rather than raw in-process inference time.

The Tesseract replay can be reproduced after exporting the fixtures and obtaining Tesseract plus its language data:

```powershell
dotnet run --project tests/OwTranslator.Ocr.Smoke/OwTranslator.Ocr.Smoke.csproj -- --export-tesseract-replay dist/tesseract-fixtures
.\scripts\benchmark-tesseract.ps1 -TesseractExe 'C:\path\to\tesseract.exe' -DataDirectory 'C:\path\to\tessdata_fast'
```

The local fixture scores do not establish which OCR engine is universally best. Across the tested mixed-script synthetic replay, OneOCR remains the strongest result at 56/56 exact rows and about 85 ms median per frame; Tesseract and PP-OCRv5 each lose rows, and PP-OCRv6 also misses Korean. These fonts and backgrounds are generated rather than captured from Overwatch, and this experiment ran on Windows 11, so validate on real game chat and Windows 10 before choosing a default.

## EasyOCR and PaddleOCR CPU replay

Windows 11, Ryzen 9 8945HX, Python 3.13 x64. Four inference threads requested. The same 14 WPF frames
(600 × 180, 4 messages per frame) are resized 1.5× with OpenCV. Each configuration gets one warm-up frame.
Times include resizing, detection, recognition and per-box selection, excluding image file I/O, imports, model
loading, JSON and the C# scorer. P50/P95 are nearest rank (P95 is the slowest of only 14 frames).
The C# replay uses the same color sampler, line merger and chat parser as the OneOCR benchmark.
Body counts require an unambiguous parsed row and exact body including spaces. Full also requires sender
and channel. Read this as an integration test, not a general OCR accuracy ranking or a Win10 test.

| Configuration | EN | KO | JA | ZH | Bodies | Full | P50 ms | P95 ms |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| easy-ch_sim-1.5x-4t | 13/14 | 0/14 | 1/14 | 12/14 | 26/56 | 26/56 | 946.7 | 1013.9 |
| easy-ja-1.5x-4t | 2/14 | 0/14 | 5/14 | 1/14 | 8/56 | 4/56 | 563.5 | 988.1 |
| easy-ko-1.5x-4t | 12/14 | 9/14 | 0/14 | 0/14 | 21/56 | 21/56 | 860.8 | 983.8 |
| easy-ko+ja+ch_sim-1.5x-4t | 10/14 | 9/14 | 5/14 | 11/14 | 35/56 | 32/56 | 1229.5 | 1424.2 |
| paddle-ch-1.5x-4t | 14/14 | 0/14 | 14/14 | 12/14 | 40/56 | 38/56 | 849.1 | 994.3 |
| paddle-ko-1.5x-4t | 14/14 | 13/14 | 0/14 | 0/14 | 27/56 | 26/56 | 838.2 | 1066.6 |
| paddle-ko+ch-1.5x-4t-body | 14/14 | 13/14 | 13/14 | 10/14 | 50/56 | 47/56 | 1465.8 | 1589.0 |
| paddle-ko+ch-1.5x-4t-mkldnn-322-body | 14/14 | 13/14 | 13/14 | 10/14 | 50/56 | 47/56 | 164.0 | 220.1 |
| paddle-ko+ch-1.5x-4t-mkldnn-322 | 14/14 | 12/14 | 11/14 | 7/14 | 44/56 | 41/56 | 156.8 | 194.4 |
| paddle-ko+ch-1.5x-4t | 14/14 | 12/14 | 11/14 | 7/14 | 44/56 | 41/56 | 1507.9 | 1829.0 |

EasyOCR uses one CRAFT detector with its Korean, Japanese and Simplified Chinese readers, each with English.
PaddleOCR uses its native PP-OCRv5 mobile detector with horizontal bounding crops, the Korean and default
mobile recognizers and batches of up to six. MKLDNN is off unless indicated. The default PaddlePaddle 3.3.1 runtime failed on oneDNN
ConvertPirAttribute2RuntimeAttribute during warm-up. The -322 rows use PaddlePaddle 3.2.2 instead.
The -body variant first deprioritizes candidates with nothing after a colon, then ranks by confidence.
This heuristic was developed on these samples and is not a held-out result.
Model weights only: EasyOCR 132.1 MiB (.pth); PaddleOCR 32.9 MiB (.pdiparams). Excludes Python and native runtimes.
The initial unaccelerated and individual reader timings may overlap background setup; compare approximate magnitudes only. Rows with + share a detection
pass and choose the highest reported confidence for each box. Scores are not calibrated between models.
These are custom combinations, not stock automatic language detection. Neither engine sees the reference text.
The earlier OneOCR worker scored 56/56 full at 84.9 ms P50 (94.5 ms P95), using the app's own resize and IPC.
Tesseract's earlier CLI figures ignore spaces and include process startup; they are not the same metric.

From the repository root in PowerShell (models download on first use, all benchmark outputs under dist):

~~~powershell
python -m venv dist/ocrpy
$py = 'dist/ocrpy/Scripts/python.exe'
& $py -m pip install easyocr==1.7.2 torch==2.8.0 torchvision==0.23.0 paddlepaddle==3.3.1 paddleocr==3.4.0 paddlex==3.4.3 'numpy==2.2.6' 'opencv-python-headless<5'
dotnet run --project tests/OwTranslator.Ocr.Smoke -- --export-ocr dist/ocr-fixtures
& $py -X utf8 scripts/benchmark-python-ocr.py easy
& $py -X utf8 scripts/benchmark-python-ocr.py paddle
& $py -X utf8 scripts/benchmark-python-ocr.py paddle --mixed-only --prefer-body
& $py -m pip install --no-deps --target dist/ocrpy/paddle322 paddlepaddle==3.2.2
& $py -X utf8 scripts/benchmark-python-ocr.py paddle --mixed-only --mkldnn --paddle322 --prefer-body
& $py -X utf8 scripts/benchmark-python-ocr.py paddle --mixed-only --mkldnn --paddle322
foreach ($report in Get-ChildItem dist/ocr-bench -Filter '*.json') {
    dotnet run --project tests/OwTranslator.Ocr.Smoke --no-build -- --score-ocr $report.FullName
}
~~~
