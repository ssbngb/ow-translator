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

- **4-Language Bidirectional Translation**: Translates incoming **English, Korean, and Japanese** chat into Simplified Chinese in real time. Press `F5` to open the Reply Bar, translate Chinese into **EN / KO / JA** (auto-matching the last non-Chinese speaker by default), and paste manually in game with `Ctrl+V`.
- **Fast & Confident Reply Workflow**: Briefly echoes the copied translation after copying; optional **editable preview confirmation** lets you review or edit the translation before pressing `Enter` a second time to copy. Includes **6 built-in offline tactical callouts** (customize and reorder up to 12; trigger by click or `Alt+5–9` without overwriting typed drafts) plus `Ctrl+Tab` / `Alt+1–4` language switching.
- **4-Side Non-Overlapping Click-Through HUD**: Choose **Above, Below, Right, or Left** preference with automatic side fallback or hiding so original chat is never covered. Supports **fit-to-text** or **fixed-width** bars (`180–720 DIP`), an optional **original-text subline**, idle auto-fade, and per-resolution capture region memory (up to 16 game client sizes).
- **In-Memory Match History**: Browse the latest **100** translated messages in the sidebar with keyword search, channel filters, and protected one-click copy for either the original body or translation. Stored strictly in memory and cleared on reset or exit.
- **Strict Map-Text, System-Notice & Chinese Wheel Filtering**: Live game mode requires a recognized player chat prefix and **never accepts standalone unprefixed text by color alone**, preventing 3D map signs and HUD text behind the transparent chat box from being translated. Filters hero-switch notices, voice-channel alerts, and Chinese-client communication wheel, ping wheel, respawn countdown, and directed interaction lines (including colon-containing hero names such as `士兵:76` and wrapped OCR splits). Even with the system filter unchecked, system notices, wheel lines, and ambiguous fragments stay strictly local and never leave the machine or enter AI context.
- **Anti-Duplicate Timeline Alignment**: Combines physical-row clustering, column-aware wrap merging, multi-frame consensus, and self-echo suppression. Preserves committed message sequence IDs across chat auto-fade/reappearance, scoreboard/killcam overlays, post-match chat repositioning, channel-icon horizontal shifts, `Team ↔ Unknown` color flicker, transient window gaps, and single-character OCR jitter—without hiding genuine new repeat messages at the bottom.
- **AI Output Guardrails & Clean Fallback**: Blocks leaked or paraphrased system prompts, echoed history turns, and anomalous over-length responses. Rejected outputs are never displayed, never cached, and never count toward AI provider circuit-breaker trips while still allowing fallback chains to run.
- **4,480+ Built-in Overwatch Glossary Entries**: Covers all 55 heroes (official names & nicknames), abilities/ultimates, Perks, Korean consonant shorthand (`ㄱㄱ` / `ㅈㅅ` / `ㅅㄱ` / `정치`), and Japanese callouts (`ミリ` / `アンチピック` / `リグル`). Supports live UI editing, opt-in inline protection, UTF-8 JSON merge import/export, and single-entry or full built-in reset.
- **Dual Local OCR & 3 Translation Modes**: Prioritizes isolated-process **OneOCR** on Windows 11 with native **Windows OCR** fallback across Windows 10/11. Supports **zero-key Free mode**, **DeepSeek / OpenAI-compatible AI** (with configurable timeout and optional 60-second short context), and **Local-Only offline glossary**, plus built-in proxy support (`Direct`, `System`, `HTTP`, `SOCKS5`).
- **Low-Friction Automation & Portable Privacy**: Record hotkeys directly in focused fields (synced to the sidebar and tray tooltip), with optional current-user sign-in startup, start-minimized-to-tray, and automatic game monitoring (respecting manual stops). Zero injection, zero memory reading, zero simulated input, and DPAPI-encrypted credentials.

---

## Quick Start

### 1. Download a Portable Package (Pick One)

Download the latest archive from **[GitHub Releases](https://github.com/ssbngb/ow-translator/releases/latest)** and extract the full folder:

| Package | Size | Best For |
| :--- | :---: | :--- |
| **`OWTranslator-win-x64.zip`** | ~6.8 MB | Systems with [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) installed (recommended) |
| **`OWTranslator-win-x64-self-contained.zip`** | ~79.3 MB | Ready to run out of the box without installing .NET 10 |

### 2. Prerequisites

- **Game Display**: Run *Overwatch* in **Borderless Windowed** or **Windowed** mode with standard **SDR** (HDR disabled).
- **OS**: Windows 11 x64 (verified with both OCR backends); Windows 10 x64 shares the build 19041+ API baseline, with target-machine unpackaged portable verification still pending sign-off.
- **Game Client Language**: Designed primarily for **Simplified / Traditional Chinese client** players on international servers (Simplified Chinese UI and incoming translation output, with colonless wheel/ping/respawn filtering tuned for Chinese client phrasing).

### 3. Three Steps to Start

1. **Launch & Review**: Run `OwTranslator.App.exe` and accept the first-launch privacy notice.
2. **Calibrate Chat Box (`F6`)**: In game (or enable **Demo Mode** on the home page to test any desktop text), press `F6`, drag over the chat box, and confirm. Monitoring starts automatically and saves the region for the current game resolution.
3. **Read & Reply**: Translations float outside the chat region (and remain searchable in the in-memory **Match History** panel). Press **`F5`** → type Chinese or click a tactical callout → paste the copied translation in game with `Ctrl+V` and send manually.

### Hotkeys Reference

Global hotkeys can be recorded directly in **Overlay & Filters** (`Backspace` / `Delete` restores the saved binding; sidebar and tray tooltips stay synchronized), with a one-click **Reset to Defaults** button (preserving your API key, capture regions, and custom glossary):

| Shortcut | Scope | Action |
| :---: | :---: | :--- |
| `F5` | Global (customizable) | Open the Reply Bar |
| `F6` | Global (customizable) | Calibrate chat region (saved per client resolution; auto-starts monitoring) |
| `F7` | Global (customizable) | Pause / resume monitoring while keeping current history |
| `F8` | Global (customizable) | Show / hide the floating translation HUD |
| `Enter` / `Esc` | Reply Bar | Translate & copy (or preview first, release & press again to copy when confirmation is enabled); `Esc` cancels before clipboard acceptance |
| `Ctrl+Tab` / `Alt+1–4` | Reply Bar | Cycle target languages or jump directly to Auto / EN / KO / JA |
| `Alt+5–9` | Reply Bar | Trigger the first 5 tactical callouts (preserving any typed draft) |

The table lists the defaults. The tray and dashboard show active bindings. Letters, digits and Space require a modifier. A conflict during reset leaves the saved appearance, filters and hotkeys intact.

The glossary changes export is a version 1 JSON patch. Imports merge additions and updates by default. Removing built-in entries requires explicit confirmation. Legacy arrays still import as merges.

> [!TIP]
> **Streamer Mode ("Hide My Name")**: Because *Overwatch* assigns a random anonymous BattleTag, disable **Self-Echo Suppression** (or leave your display name blank) in **Overlay & Filters** to avoid rare accidental name collisions.

---

## Translation Engines & Local OCR

### Translation Modes

Switch strategies anytime on the **Translation Engine** page:

| Mode | Pipeline & Data Recipients | Best For |
| :--- | :--- | :--- |
| **Free (`Free`)** | Local glossary → session cache → **Microsoft Bing Web** (`cn.bing.com`) → **MyMemory**; may also try **Google** when a non-direct proxy is set or Google fallback is explicitly enabled. | Zero-config out-of-the-box use (best-effort free chain) |
| **AI (`Ai`)** | Uses the configured OpenAI-compatible endpoint (default preset: DeepSeek `deepseek-flash`, thinking disabled by default, timeout defaults to 3500 ms, configurable 1500–8000 ms; optional up-to-3 filtered bodies within 60 s as reference context). Built-in prompt-leak and history-echo validation rejects anomalous responses without caching or tripping the circuit breaker. Optional fallback uses the remaining request budget. | Natural game-chat phrasing & configurable reliability |
| **Local Only (`LocalOnly`)** | Exact local glossary matching only. **No remote cache lookup and zero network traffic.** | Offline use or strict zero-egress environments |

![Translation engine and proxy settings](docs/assets/translation-engine.png)

<details>
<summary><strong>Free-Chain Quotas & Verification Notes (Click to expand)</strong></summary>

- **MyMemory Anonymous API**: 500-byte per-request limit and an advertised 5,000-character daily anonymous quota; shared exit IPs frequently hit HTTP 429 rate limits.
- **Bing Web Sessions**: Session cookies live strictly in memory and are sent only with same-origin translation POST requests—never persisted or logged.
- **Local Verification**: Across two direct cold-session runs on 2026-12-10 and 2026-12-11 (no proxy, Google OFF), Bing Web succeeded on 5/6 requests each round while standalone MyMemory probes were rate-limited on the test IP. For sustained stability, configure an AI endpoint.

</details>

### Local OCR Setup

- **Windows 11 (Recommended `Auto` Mode · OneOCR)**: Ensure **Microsoft Snipping Tool** is installed and up to date. The app discovers local runtime files automatically, caches them under `%LocalAppData%\OWTranslator\oneocr\versions\`, and runs inference in an **isolated Job-guarded worker process** (auto-reclaimed and falling back to Windows OCR on repeated crashes or hangs). Click **Redetect** on **Glossary & OCR** after updating Snipping Tool.
- **Windows 10 / 11 (Windows OCR Fallback)**: Install OCR language capabilities for the languages you need (display language packs alone may omit OCR). Install them via `Settings → Time & language → Language & region → Language options`, or via elevated PowerShell:

```powershell
# List available OCR language capabilities
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*' | Select-Object Name, State

# Install the required capability (example: Japanese)
Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'
```

---

## Privacy, Security & Anti-Cheat Boundary

| Area | Guarantee & Implementation Boundary |
| :--- | :--- |
| **Anti-Cheat Boundary** | Uses only standard Windows desktop APIs (BitBlt screen capture, read-only window metadata, external topmost windows, system clipboard). **Zero DLL injection, zero game memory reading, zero graphics API hooking, and zero simulated keyboard/mouse input.**<br>*Disclaimer: These describe how the tool operates; final compliance and enforcement decisions belong solely to the game operator.* |
| **Transport and copy** | Remote endpoints require HTTPS. Only explicit localhost, 127.0.0.1 and [::1] loopback endpoints allow HTTP and bypass the proxy. Closing or clearing history cannot revoke a clipboard write once the clipboard thread reserves it. |
| **Local vs. Remote Data** | Screenshots, capture coordinates, the 100-item in-memory match history, and parsed **player sender name fields** stay local (history is never written to disk and clears on reset or exit). In live game mode, unprefixed map/HUD text, damaged prefixes and ambiguous parenthetical lines (`Ambiguous`), system notices, and voice/ping wheel lines **never leave the machine or enter AI context**—even when the system filter checkbox is disabled. Incoming AI requests can optionally include up to 3 filtered message bodies from the same timeline within the last 60 seconds (enabled after privacy consent on fresh installs; existing users upgrading from prior versions keep single-message requests until opted in). Rejected AI outputs (prompt echoes, history echoes, etc.) are never shown or cached. Names typed inside the message body remain part of the body. |
| **Credentials, Files & Registry** | API keys, custom API endpoints, and unreadable configuration backups are encrypted with current-user **Windows DPAPI** in `%AppData%\OWTranslator\config.json`. If a custom endpoint cannot be decrypted, AI dispatch is hard-blocked to prevent sending keys to the default endpoint. Glossary export blocks overwriting app-managed config/glossary files. Optional sign-in startup writes only to current-user `HKCU\...\Run` and reconciles on startup. Diagnostics record only redacted `Host`, allowlisted `Path`, `HTTP Status`, and elapsed milliseconds—**never chat text, context, query strings, keys, tokens, or cookies**. |
| **Clipboard Privacy** | Replies, tactical callouts, and match history copies all carry Windows exclusion flags for clipboard history, cloud sync, and clipboard monitors (DWORD `0`), while remaining ready for manual `Ctrl+V` pasting. |
| **Zero Proprietary Redistribution** | Microsoft Snipping Tool binaries (`oneocr.dll`, `oneocr.onemodel`, `onnxruntime.dll`) are OS-local components and are **strictly excluded** from Git history and all release archives (enforced automatically by `audit-release.ps1`). |

---

## Current Beta Status & Pending Sign-Offs

Current release: **v0.2.1 (Beta)** (**1,156** automated tests passing; 15/15 negative release audit fixtures rejected). The latest hardening round addressed live-reported false-positive map/system/wheel translations, AI prompt-leakage and cache contamination, and duplicate re-translations across chat fade-out, post-match movement, channel color jitter, and Hangul consonant OCR jitter. The following items remain pending live sign-off (baseline details in the [Win11 Verification Report](docs/superpowers/verification/2026-12-10-win11-verification.md)):

- **Release blocked** by the [labeled replay results](docs/superpowers/verification/2026-12-13-ow-translator-fix-verification.md). With only Simplified Chinese installed, WinOCR parsed 5/56 labels exactly at 1.5× and had a raw box P95 error of 71 px.
- **OneOCR BBox Metric**: On the 56-item synthetic labeled replay at 1.5×, OneOCR scores **56/56** for channel and exact parsing, with zero missed, split, or extra lines. BBox P95 is `3.333 px` against the `≤ 1.5 px` target. Exact box-boundary conventions still need verification on independently annotated game frames.
- **Pending Hardware Sign-Offs**: Extended live *Overwatch* match re-verification of the latest portable build and 60-second CPU/FPS benchmarks, unpackaged portable verification on target Windows 10 x64, real game-frame replay with all four Windows OCR language packs installed, mixed-DPI multi-monitor and real Chinese IME candidate-window interaction, cross-device clipboard sync, live Windows sign-in startup, and authorized live AI key connectivity.

---

## Build, Test & Audit

Install the **.NET 10 SDK** on Windows x64 and run from the repository root:

```powershell
# 1. Release build and full test suite (1,156 tests)
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# 2. Build portable packages (generates release-manifest.json and runs release audit automatically)
.\scripts\publish-portable.ps1                                                         # Framework-dependent (~6.8 MB)
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained  # Self-contained (~79.3 MB)

# 3. Run standalone release audit & 15 negative security audit fixtures
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip -ExpectedManifestPath .\dist\OWTranslator-win-x64\release-manifest.json
.\scripts\test-release-audit.ps1 -ReleaseDir .\dist\OWTranslator-win-x64
```

- **Design Spec**: [docs/superpowers/specs/2026-12-10-ow-translator-design.md](docs/superpowers/specs/2026-12-10-ow-translator-design.md)
- **License**: Licensed under the **MIT License** — see [LICENSE](LICENSE).
