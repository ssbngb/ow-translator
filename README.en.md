<div align="center">

# OW Translator

**Real-time Windows Chat Translator Companion for *Overwatch* International Servers**

Local ZH / EN / KO / JA OCR · 4-Side Click-Through HUD · Zero-Injection Reply Bar & Tactical Callouts

[简体中文](README.md) · **English**

[![Release](https://img.shields.io/github/v/release/ssbngb/ow-translator?style=flat-square&label=Release&color=0078D6)](https://github.com/ssbngb/ow-translator/releases/latest)
![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square)
![Runtime](https://img.shields.io/badge/.NET-10%20LTS-512BD4?style=flat-square)
![Anti-Cheat](https://img.shields.io/badge/Anti--Cheat-Zero%20Injection-FA9C1E?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-2EA043?style=flat-square)

[Download Latest Release](https://github.com/ssbngb/ow-translator/releases/latest) · [Screenshots](#screenshots) · [Quick Start](#quick-start) · [Translation & OCR](#translation-engines--local-ocr) · [Privacy & Anti-Cheat](#privacy-security--anti-cheat-boundary) · [Build & Audit](#build-test--audit)

</div>

---

## Screenshots

**Non-overlapping Click-Through HUD & `F5` Reply Bar** — anchors outside the calibrated chat region, preserves player names and channel color bars, and supports optional original-text comparison and tactical callouts:

![Click-through HUD overlay and F5 reply bar demo](docs/assets/overlay-reply-demo.png)

**Main Companion UI · Live Dark / Light Theme Switching** — runtime telemetry cards, live translation sandbox, and in-memory match history:

| Dark Mode (Default) | Light Mode |
| :---: | :---: |
| ![Main dashboard in Dark Mode](docs/assets/home-dark.png) | ![Main dashboard in Light Mode](docs/assets/home-light.png) |

---

## Highlights

- **4-Language Bidirectional Translation**: Translates incoming **English, Korean, and Japanese** chat into Simplified Chinese in real time. Press `F5` to open the Reply Bar, translate Chinese into **EN / KO / JA** (auto-matching the last foreign speaker by primary language, even on mixed-language lines), and paste manually in game with `Ctrl+V`.
- **Fast & Confident Reply Workflow**: Briefly echoes the copied translation after copying; optional **editable preview confirmation** lets you review or edit before pressing `Enter` a second time to copy; after a clipboard write failure, you can directly edit the draft or switch target language to retranslate. Includes **6 built-in offline tactical callouts** (customize up to 12 with JSON export/import & one-click default restore; trigger by click or `Alt+5–9` without overwriting typed drafts), plus `Ctrl+Tab` / `Alt+1–4` language switching.
- **4-Side Non-Overlapping Click-Through HUD**: Choose **Above, Below, Right, or Left** preference with post-move physical readback and zero-overlap verification (hiding safely if placement fails); Reply Bar placement actively avoids covering the floating HUD; automatically reflows on taskbar/work-area changes. Supports **fit-to-text** or **fixed-width** bars (`180–720 DIP`), optional **original-text subline**, idle auto-fade, and per-resolution capture region memory (up to 16 game client sizes).
- **In-Memory Match History**: Browse the latest **100** translated messages in the sidebar with keyword search, channel filters, and protected one-click copy for either the original body or translation (clipboard commits run outside the runtime host lock). Stored strictly in memory and cleared on reset or exit.
- **Strict Map-Text, System-Notice & Chinese Wheel Filtering**: Live game mode requires a recognized player chat prefix and **never accepts standalone unprefixed text by color alone**, preventing 3D map signs and HUD text behind the transparent chat box from being translated (with symmetric horizontal/vertical map-sign rejection). Filters hero-switch notices, voice-channel alerts, and Chinese-client communication wheel, ping wheel, respawn countdown, and directed interaction lines (including colon-containing hero names such as `士兵:76` and wrapped OCR splits). Even with the system filter unchecked, system notices, wheel lines, and ambiguous fragments stay strictly local and never leave the machine or enter AI context.
- **Anti-Starvation & Anti-Duplicate Timeline Alignment**:
  - Combines physical-row clustering, column-aware wrap merging, multi-frame consensus, visual-order gap recovery (`DisplayOrder`), and epoch-scoped self-echo suppression;
  - Tracks per-row blocking deadlines so an oscillating predecessor line cannot starve confirmed lines below it into timing out; augments fast grid diffing with bounded full-pixel checks so short strokes between grid rows are never missed;
  - Preserves committed sequence IDs across chat auto-fade/reappearance, scoreboard/killcam overlays, post-match chat repositioning, channel-icon horizontal shifts, `Team ↔ Unknown` color flicker, desaturated faded-gray replays, punctuation-spacing jitter (`really ?` ↔ `really?`), trailing `?` drops, and Hangul consonant OCR jitter—without hiding genuine new repeat messages at the bottom.
- **Burst-Resilient Queue & AI / Free-Chain Guardrails**:
  - Under heavy burst traffic, local glossary (L0) and eligible session-cache (L1; strictly skipped in Local-Only mode and context-bearing AI calls) hits resolve immediately without entering the remote queue, while the remote queue prioritizes fresher rows and skips doomed expired waves; visually recovered middle rows never append out of order to AI context;
  - Rejects echoed source text, single prompt fragments, near-duplicate history echoes, and anomalous multi-line/over-length outputs across both AI and free chains—without falsely rejecting valid short tactical translations, caching rejected outputs, or tripping circuit breakers;
  - Route/proxy changes release network-failure circuit breakers while strictly preserving server-imposed HTTP 429 `Retry-After` cooldowns (capped at 15 minutes to prevent extreme/skewed headers from locking out a provider for an entire session).
- **4,500+ Built-in Overwatch Glossary & Low-Allocation Hot Path**:
  - Covers all 55 heroes (official names & nicknames), abilities/ultimates, Perks, Korean consonant shorthand (`ㄱㄱ` / `ㅈㅅ` / `ㅅㄱ` / `정치`), and Japanese callouts (`ミリ` / `アンチピック` / `リグル`). Supports live UI editing, inline protection (full-width/space normalization, Korean particles, and targeted Chinese compound exclusions), version-1 UTF-8 JSON patch export/import (tracking built-in removals with explicit confirmation while staying backward-compatible with legacy arrays), and single-entry or full reset;
  - Hot-path allocation & SIMD optimizations: **-90.2%** on 40-row candidate matching, **-96.4%** on inline glossary protect/restore, batched glossary search, bit-exact SIMD alpha fill (**7.4×** faster) & AVX 4-channel 1.5× bilinear OCR scaling (**2.0×** faster), GDI memory DC/DIB surface reuse across captures, pooled OneOCR pipe framing, and a privacy-safe in-memory Dashboard health summary (OCR P95, local/remote hits, working set, and GDI handles).
- **Dual Local OCR, 3 Translation Modes & Low-Friction Automation**:
  - Prioritizes isolated-process **OneOCR** on Windows 11 (decoupled from WinRT dimension limits; recoverable frame rejections no longer prematurely downgrade the session) with native **Windows OCR** fallback across Windows 10/11 (column-aware multi-language fusion, balanced East Asian script scoring, and word-gap-aware CJK/Japanese space normalization);
  - Supports **zero-key Free mode**, **DeepSeek / OpenAI-compatible AI** (default `deepseek-flash` with thinking disabled, configurable timeout, and optional 60-second short context), and **Local-Only offline glossary** (draft-isolated so switching offline is never blocked by hidden AI/proxy drafts), plus `Direct`, `System`, `HTTP`, and `SOCKS5` proxies;
  - Direct hotkey recording (rejects bare letters/digits/Space; atomic rollback on conflict), optional current-user sign-in startup, start-minimized-to-tray, and automatic game monitoring. Zero injection, zero memory reading, zero simulated input, and DPAPI-encrypted credentials.

---

## Quick Start

### 1. Download a Portable Package (Pick One)

Download the latest archive from **[GitHub Releases](https://github.com/ssbngb/ow-translator/releases/latest)** and extract the full folder:

| Package | Size | Best For |
| :--- | :---: | :--- |
| **`OWTranslator-win-x64.zip`** | 6.91 MiB | Systems with [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) installed (recommended) |
| **`OWTranslator-win-x64-self-contained.zip`** | 79.41 MiB | Ready to run out of the box without installing .NET 10 |

### 2. Prerequisites

- **Game Display**: Run *Overwatch* in **Borderless Windowed** or **Windowed** mode with standard **SDR** (HDR disabled).
- **OS**: Windows 11 x64 (verified with both OCR backends and all four OCR language packs); Windows 10 x64 shares the build 19041+ API baseline, with target-machine unpackaged portable verification still pending sign-off.
- **Game Client Language**: Designed primarily for **Simplified / Traditional Chinese client** players on international servers (Simplified Chinese UI and incoming translation output, with wheel/ping/respawn filtering tuned for Chinese client phrasing).

### 3. Three Steps to Start

1. **Launch & Review**: Run `OwTranslator.App.exe` and accept the first-launch privacy notice.
2. **Calibrate Chat Box (`F6`)**: In game, press `F6`, drag over the chat box, and confirm. Monitoring starts automatically and saves the region for the current game resolution. To try **Demo Mode** on the desktop, select foreign text such as `hold the point` in black on white or white on black. No player name is required.
3. **Read & Reply**: Translations float outside the chat region (and remain searchable in the in-memory **Match History** panel). Press **`F5`** → type Chinese or click a tactical callout → paste the copied translation in game with `Ctrl+V` and send manually.

### About & Updates

Open **关于与更新 (About & Updates)** in the sidebar to view the installed version, read release notes, or check GitHub Releases manually. By default, the app checks once in the background on each startup. Available updates appear in a persistent window banner and a clickable tray notification when the app is in the background. Failed checks show an error and can be retried manually.

The download button opens the project's release page in your browser. Download the appropriate portable archive, exit the app, and extract the new version. Configuration remains in your Windows user profile. The app does not download, install, or replace files automatically.

Checks use the saved translation proxy settings and send no chats, screenshots, API keys, or recordings. Prerelease builds also check prereleases, while stable builds check stable releases. Update checks run independently of translation mode. For fully offline use, disable the startup check and avoid manual checks.

### Hotkeys Reference

Global hotkeys can be recorded directly in **Overlay & Filters** (`Backspace` / `Delete` restores the saved binding; sidebar and tray tooltips stay synchronized), with a one-click **Reset to Defaults** button (preserving your API key, capture regions, and custom glossary; if a hotkey conflict occurs during reset, appearance, filters, and hotkeys roll back atomically):

| Shortcut | Scope | Action |
| :---: | :---: | :--- |
| `F5` | Global (customizable) | Open the Reply Bar |
| `F6` | Global (customizable) | Calibrate chat region (saved per client resolution; auto-starts monitoring) |
| `F7` | Global (customizable) | Pause / resume monitoring while keeping current history |
| `F8` | Global (customizable) | Show / hide the floating translation HUD |
| `Enter` / `Esc` | Reply Bar | Translate & copy (or preview first, release & press again to copy when confirmation is enabled); `Esc` cancels before clipboard reservation |
| `Ctrl+Tab` / `Alt+1–4` | Reply Bar | Cycle target languages or jump directly to Auto / EN / KO / JA (retranslates in Preview or ClipboardFailed state) |
| `Alt+5–9` | Reply Bar | Trigger the first 5 tactical callouts (preserving any typed draft) |

> The table lists default global hotkeys; active bindings are shown live in the tray tooltip and dashboard footer. Single letters, digits, and Space require a modifier key (`Ctrl` / `Alt` / `Shift`) to avoid capturing in-game typing.

> [!TIP]
> **Streamer Mode ("Hide My Name")**: Because *Overwatch* assigns a random anonymous BattleTag, disable **Self-Echo Suppression** (or leave your display name blank) in **Overlay & Filters** to avoid rare accidental name collisions.

---

## Translation Engines & Local OCR

### Translation Modes

Switch strategies anytime on the **Translation Engine** page (section-isolated draft validation ensures hidden AI/proxy drafts never block switching to **Local Only**):

| Mode | Pipeline & Data Recipients | Best For |
| :--- | :--- | :--- |
| **Free (`Free`)** | Local glossary → session cache → **Microsoft Bing Web** (`cn.bing.com`) → **MyMemory**; reserves budget for **Google** when a non-direct proxy is set or Google fallback is explicitly enabled. | Zero-config out-of-the-box use (best-effort free chain) |
| **AI (`Ai`)** | Uses the configured OpenAI-compatible endpoint (default preset: DeepSeek `deepseek-flash`, thinking disabled by default, timeout defaults to 5000 ms, configurable 1500–8000 ms; optional up-to-3 filtered bodies within 60 s as reference context). Built-in source-echo, prompt-fragment, and history-echo validation rejects anomalous responses without caching or tripping the circuit breaker. Optional fallback uses the remaining request budget. | Natural game-chat phrasing & configurable reliability |
| **Local Only (`LocalOnly`)** | Exact local glossary matching only. **No remote cache lookup and zero network traffic.** | Offline use or strict zero-egress environments |

![Translation engine and proxy settings](docs/assets/translation-engine.png)

<details>
<summary><strong>Free-Chain Quotas & Verification Notes (Click to expand)</strong></summary>

- **MyMemory Anonymous API**: 500-byte per-request limit and an advertised 5,000-character daily anonymous quota; shared exit IPs frequently hit HTTP 429 rate limits.
- **Bing Web Sessions**: Session cookies live strictly in memory and are sent only with same-origin translation POST requests—never persisted or logged. Concurrent requests sharing a failed page refresh count as a single breaker strike.
- **Stability Tip**: Direct Bing Web generally serves best-effort casual use well, while shared exit IPs can rate-limit MyMemory. For sustained stability and natural callout phrasing, configure an AI endpoint.

</details>

### Local OCR Setup

- **Windows 11 (Recommended `Auto` Mode · OneOCR)**: Ensure **Microsoft Snipping Tool** is installed and up to date. The app discovers local runtime files automatically, caches them under `%LocalAppData%\OWTranslator\oneocr\versions\`, and runs inference in an **isolated Job-guarded worker process** (auto-reclaimed and falling back to Windows OCR on repeated crashes or hangs). Click **Redetect** on **Glossary & OCR** after updating Snipping Tool.
- **Windows 10 (Optional · Local RapidOCR Extension Pack)**: The main portable archive stays lightweight and contains zero ONNX binaries. For high-accuracy Korean/Chinese/English chat OCR on Windows 10, import or install the separate `OWTranslator-ocr-pack-win-x64.zip` pack from the **词典与 OCR** page (installed to `%LocalAppData%\OWTranslator\ocr-pack\`, verified with SHA-256, run in an isolated `--rapidocr-worker` child process, with one-click uninstall). In `Auto` mode, priority is **OneOCR → RapidOCR pack → Windows OCR**.
- **Windows 10 / 11 (Windows OCR Fallback)**: Install OCR language capabilities for the languages you need (display language packs alone may omit OCR; the app warns explicitly when required foreign OCR packs are missing). Window occlusion detection uses DWM extended frame bounds and reports the occluding process to avoid invisible Win10 shadow false positives. Install via `Settings → Time & language → Language & region → Language options`, or via elevated PowerShell:

```powershell
# List available OCR language capabilities
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*' | Select-Object Name, State

# Install English, Korean, and Japanese OCR capabilities
Add-WindowsCapability -Online -Name 'Language.OCR~~~en-US~0.0.1.0'
Add-WindowsCapability -Online -Name 'Language.OCR~~~ko-KR~0.0.1.0'
Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'
```

---

## Privacy, Security & Anti-Cheat Boundary

| Area | Guarantee & Implementation Boundary |
| :--- | :--- |
| **Anti-Cheat Boundary** | Uses only standard Windows desktop APIs (BitBlt screen capture, read-only window metadata, external topmost windows, system clipboard). **Zero DLL injection, zero game memory reading, zero graphics API hooking, and zero simulated keyboard/mouse input.**<br>*Disclaimer: These describe how the tool operates; final compliance and enforcement decisions belong solely to the game operator.* |
| **Transport & Clipboard Commit** | Remote endpoints require HTTPS. Only explicit `localhost`, `127.0.0.1`, and `[::1]` loopback endpoints allow HTTP and bypass the proxy. Closing the window or clearing history cannot revoke a clipboard write once reserved on the clipboard STA thread. |
| **Local vs. Remote Data** | Screenshots, capture coordinates, the 100-item in-memory match history, and parsed **player sender name fields** stay local (history is never written to disk and clears on reset or exit). In live game mode, unprefixed map/HUD text, damaged prefixes and ambiguous parenthetical lines (`Ambiguous`), system notices, and voice/ping wheel lines **never leave the machine or enter AI context**—even when the system filter checkbox is disabled. Incoming AI requests can optionally include up to 3 filtered message bodies from the same timeline within the last 60 seconds (enabled after privacy consent on fresh installs; existing users upgrading from prior versions keep single-message requests until opted in). Rejected outputs are never shown or cached. Names typed inside the message body remain part of the body. |
| **Credentials, Files & Registry** | API keys, custom API endpoints, and unreadable configuration backups are encrypted with current-user **Windows DPAPI** in `%AppData%\OWTranslator\config.json`. If a custom endpoint cannot be decrypted, AI dispatch is hard-blocked to prevent sending keys to the default endpoint. Glossary export blocks overwriting app-managed config/glossary files. Optional sign-in startup writes only to current-user `HKCU\...\Run` and reconciles on startup. Diagnostics record only redacted `Host`, allowlisted `Path`, `HTTP Status`, and elapsed milliseconds, and UI feedback never exposes raw exception messages—**never chat text, context, query strings, keys, tokens, or cookies**. |
| **Clipboard Privacy** | Replies, tactical callouts, and match history copies all carry 4 Windows exclusion flags for clipboard history, cloud sync, and clipboard monitors (DWORD `0`), while remaining ready for manual `Ctrl+V` pasting. |
| **Zero Proprietary Redistribution** | Microsoft Snipping Tool binaries (`oneocr.dll`, `oneocr.onemodel`, `onnxruntime.dll`) are OS-local components and are **strictly excluded** from Git history and all release archives (enforced automatically by `audit-release.ps1`). |

---

## Logs and feedback

Open **日志与反馈** before quitting. Export a ZIP (clicking "Open folder" highlights the exported archive in Explorer), review its contents, and include the time and steps that triggered the issue. Nothing uploads automatically.

- **Basic logging** starts with game monitoring and retains the last **2 hours** (up to `32 MiB`) in memory with deduplication for repeated occlusion/busy/capture-error noise. It records environment, engine settings, queue and request timing, retries and error codes, and excludes player names, chat text and screenshots.
- **Detailed diagnostics** stream to a temporary disk session (`%LocalAppData%\OWTranslator\Diagnostics\.sessions`) with configurable capacity (`64 / 128 / 256 / 512 MiB`, default `128 MiB`), survive pausing/resuming monitoring, and also work in Demo Mode. The replayable `session.jsonl` includes OCR text, final translations in terminal events keyed by timelineEpoch and seq, player names, geometry, channels, up to 40 earlier chat entries and pending messages.
- **Smart screenshots & moment markers**: Screenshots are optional and default to event-driven keyframes (`SmartKeyframe`, with optional `500 ms` periodic mode), rolling over older unmarked images when capacity is reached. Use **Mark moment** or the optional temporary in-game hotkey **`Ctrl+Alt+F9`** to pin the latest game chat frame and list the timestamp in `summary.txt`. Turning screenshots off clears stored session images, and closing/clearing or exiting cleans up temporary session files while leaving exported ZIPs intact.
- Logs exclude API keys, proxy credentials, request bodies, raw provider responses and clipboard data. The advanced `OWTRANSLATOR_RECORD` environment variable still enables the legacy file recorder with screenshots.

## Current Beta Verification Status

The December 17 update-check implementation is included in the v0.3.3 Beta packages. The About & Updates page was checked in both themes at the minimum window size. Live API validation reached GitHub's access/rate limit, so successful responses were verified with HTTP fixtures. See the [update-check verification report](docs/superpowers/verification/2026-12-17-update-check.md) for those checks and the [packaging verification report](docs/superpowers/verification/2026-12-17-v0.3.3-packaging.md) for the final artifacts and remaining limitations.

The current build is **v0.3.6beta**.

- **Duplicate translation fixes**: stronger history, scroll, neighboring-row, channel-change and OCR-jitter matching prevents the same chat line from being submitted twice while preserving genuine repeated messages.
- **Korean OCR and game terminology fixes**: improved short jamo recognition such as ㄴㅇㅅ, ㅈㅈ, ㄹㅇ and ㅈㅂ, corrected map, nickname and Korean game-chat misreads, and expanded the built-in glossary.
- **Diagnostics improvement**: detailed terminal events now include the final translation, allowing OCR input to be traced to the displayed result by timelineEpoch and seq.

- **Windows 10 Optional Local RapidOCR Extension Pack**: The main portable ZIP stays lightweight (~7 MiB, zero ONNX binaries). Windows 10 users can one-click download or offline-import `OWTranslator-ocr-pack-win-x64.zip` from **词典与 OCR** to run dual-model Korean/Chinese/English OCR in an isolated `--rapidocr-worker` child process (`Auto`: **OneOCR → RapidOCR pack → Windows OCR**). Also fixes Win10 DWM invisible-shadow false occlusion alerts and warns explicitly when Windows OCR lacks foreign language packs.
- **Live-Match OCR & Deduplication Hardening**: Leading OW2 channel-icon trimming, channel-aware horizontal merge and white HUD color isolation, Chinese system-suffix protection (preventing Korean nicknames on system rows from leaking into player bodies), Hangul `[Sender]` recheck, CN voice-channel/ultimate-ready filtering, and `ㅈㅈ ↔ 지지` / `[[举报]](report)` jitter deduplication.
- **Redesigned Diagnostics**: 2-hour deduplicated basic logs; disk-backed streaming detailed sessions (`64–512 MiB`, default `128 MiB`, persists across pause) with `SmartKeyframe` screenshots and temporary in-game `Ctrl+Alt+F9` moment markers.

### Verification for v0.3.3 and earlier builds

- **Automated Tests & Release Audit** — After removing build caches, the Release build completed with **0 warnings / 0 errors** and **1,420 / 1,420** tests passing (0 failed, 0 skipped). Both v0.3.3 Beta packages passed release audits, native Worker smoke **10/10**, all six simulated patrol scenarios, and extracted-ZIP self-tests. All **15/15** negative release audit fixtures were rejected. See the [packaging verification report](docs/superpowers/verification/2026-12-17-v0.3.3-packaging.md) for package sizes, hashes, and verification boundaries. Earlier source audits are available in [Dimensions 1/2/5](docs/superpowers/verification/2026-12-13-ow-translator-audit-1-2-5.md) and [Dimensions 3/4/6/7](docs/superpowers/verification/2026-12-13-ow-translator-audit-3-4-6-7.md).
- **Live *Overwatch* Verification**: Hardened across multi-round audits, live punctuation-spacing & faded-gray replay deduplication, and JP-server cross-script East Asian sender recovery (e.g. `[てんい]` misread as `[Tht]`/`[Thl]`/`[Thti]`), channel-badge prefix parsing, and full-pipeline multi-jitter deduplication.
- **Dual-OCR Labeled Replay (56 synthetic 4-language labels)**: At the default 1.5× scale, both engines exceed the raw bounding box error limits and Windows OCR falls below the exact parsing target.
  - **OneOCR 1.5×**: **56/56** channel and exact parsing (0 missed, split, or extra lines), shadow InkBox P95 = **`1.000 px`** (raw native box P95 = `3.333 px`; boundary conventions to be harmonized against annotated real game frames);
  - **Windows OCR 1.5× (default runtime scale)**: With enclosed cross-language sub-fragment pruning and bracketed single-ASCII join, split lines dropped to **`0/56`** (`0/56` row errors), channel reached **`56/56`**, and exact parsing rose to **`41/56`** (EN `13/14`, KO `11/14`, JA **`14/14`**);
  - **Windows OCR 2× (all 4 OCR packs installed)**: With word-gap CJK space normalization and anti-hijack multilingual fusion scoring, BBox P95 improved to **`0.500 px`** (≤ 2 px pass), row errors **`0/56`**, channel **`56/56`**, and exact parsing jumped from `18/56` to **`40/56`** (EN `12/14 → 13/14`, KO `6/14 → 10/14`, JA **`0/14 → 14/14`**).
- **Ongoing Beta Sign-Offs**: Unpackaged portable verification on Windows 10 x64, 60-second CPU/FPS benchmarks & 8-hour handle/memory soak, mixed-DPI multi-monitor & real Chinese IME edge cases, cross-device clipboard sync, and live Windows sign-in startup.

---

## Build, Test & Audit

Install the **.NET 10 SDK** on Windows x64 and run from the repository root:

```powershell
# 1. Release build and full test suite
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# 2. Build portable packages (generates release-manifest.json and runs release audit automatically)
.\scripts\publish-portable.ps1                                                         # Framework-dependent (6.91 MiB)
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained  # Self-contained (79.41 MiB)

# 3. Run standalone release audit & 15 negative security audit fixtures
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip -ExpectedManifestPath .\dist\OWTranslator-win-x64\release-manifest.json
.\scripts\test-release-audit.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -SelfContainedReleaseDir .\dist\OWTranslator-win-x64-self-contained
```

The updater identifies the installed release using the `GitHubReleaseTag` assembly metadata. Existing beta releases use numeric tags such as `v0.3.2`, so the default removes the prerelease suffix from `Version` and adds `v`. When publishing a suffixed tag, pass the matching value such as `-p:GitHubReleaseTag=v0.4.0-beta.1` during build or publish. See the [update-check verification report](docs/superpowers/verification/2026-12-17-update-check.md) for the scope and limitations of this verification.

- **Design Spec**: [docs/superpowers/specs/2026-12-10-ow-translator-design.md](docs/superpowers/specs/2026-12-10-ow-translator-design.md)
- **Verification Reports**: [Win11 Verification Report](docs/superpowers/verification/2026-12-10-win11-verification.md) · [2026-12-13 Fix Verification Report](docs/superpowers/verification/2026-12-13-ow-translator-fix-verification.md)
- **License**: Licensed under the **MIT License** — see [LICENSE](LICENSE).
