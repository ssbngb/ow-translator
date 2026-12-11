<div align="center">

# OW Translator

**Real-time Windows Chat Translator Companion for *Overwatch* International Servers**

Local ZH / EN / KO / JA OCR · Non-Overlapping Click-Through HUD · Zero-Injection Reply Workflow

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

**Non-overlapping Click-Through HUD & `F6` Reply Bar** — anchors outside the calibrated chat region, preserves player names and channel color bars, and filters system events automatically:

![Click-through HUD overlay and F6 reply bar demo](docs/assets/overlay-reply-demo.png)

**Main Companion UI · Live Dark / Light Theme Switching** — runtime telemetry cards and built-in live translation sandbox:

| Dark Mode (Default) | Light Mode |
| :---: | :---: |
| ![Main dashboard in Dark Mode](docs/assets/home-dark.png) | ![Main dashboard in Light Mode](docs/assets/home-light.png) |

---

## Highlights

- **4-Language Bidirectional Translation**: Translates incoming **English, Korean, and Japanese** team chat into Simplified Chinese in real time. Press `F6` to open the Reply Bar, translate Chinese into **EN / KO / JA** (auto-matching the last non-Chinese speaker by default), and paste manually in game with `Ctrl+V`.
- **Non-Overlapping Click-Through HUD**: Anchors **above, below, to the left, or to the right** of the chat box without covering original messages or channel colors. Supports **fit-to-text** or **fixed-width** bars (`180–720 DIP`), automatic side fallback/hiding when space is tight, and idle auto-fade.
- **Smart Chat Filtering & Consensus**: Focuses on player Team, Match (All), Group, and Whisper channels while filtering hero switches, join/leave notices, and voice wheel lines. Includes wrapped-line merging, multi-frame consensus, and self-echo suppression.
- **4,480+ Built-in Overwatch Glossary Entries**: Covers all 55 heroes (official names & nicknames), abilities/ultimates, Perks, Korean consonant shorthand (`ㄱㄱ` / `ㅈㅅ` / `ㅅㄱ` / `정치`), and Japanese callouts (`ミリ` / `アンチピック` / `リグル`), with live UI editing and opt-in inline protection for custom terms.
- **Dual Local OCR & 3 Translation Modes**: Prioritizes isolated-process **OneOCR** on Windows 11 with native **Windows OCR** fallback across Windows 10/11. Supports **zero-key Free mode**, **DeepSeek / OpenAI-compatible AI**, and **Local-Only offline glossary**, plus built-in proxy configuration (`Direct`, `System`, `HTTP`, `SOCKS5`).
- **Portable & Privacy-First**: Zero DLL injection, zero memory reading, zero simulated input. API keys and custom endpoints are encrypted with current-user Windows DPAPI, and copied replies include Windows clipboard history and cloud-sync exclusion flags.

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

### 3. Three Steps to Start

1. **Launch & Review**: Run `OwTranslator.App.exe` and accept the first-launch privacy notice.
2. **Calibrate Chat Box (`F7`)**: In game (or enable **Demo Mode** on the home page to test any desktop text), press `F7`, drag over the chat box, and confirm. Monitoring starts automatically upon confirmation; game selections follow window movement via client-relative coordinates.
3. **Read & Reply**: Translations appear outside the chat region. Press **`F6`** → type Chinese and press `Enter` → paste the copied translation in game with `Ctrl+V` and send manually.

### Default Hotkeys

All hotkeys can be customized on **Overlay & Filters**, alongside a one-click **Reset to Defaults** button (which preserves your API key, capture region, and custom glossary):

| Default Key | Action | Notes |
| :---: | :--- | :--- |
| `F6` | Open Reply Bar | `Enter` to translate & copy; `Esc` cancels anytime (including during translation/copy) |
| `F7` | Calibrate Chat Region | Select the game chat box (or Demo region); starts monitoring once confirmed |
| `F8` | Pause / Resume Monitoring | Temporarily suspends capture while keeping history |
| `F9` | Toggle Translation Overlay | Quickly show or hide the floating HUD |

> [!TIP]
> **Streamer Mode ("Hide My Name")**: Because *Overwatch* assigns a random anonymous BattleTag, disable **Self-Echo Suppression** (or leave your display name blank) in **Overlay & Filters** to avoid rare accidental name collisions.

---

## Translation Engines & Local OCR

### Translation Modes

Switch strategies anytime on the **Translation Engine** page:

| Mode | Pipeline & Data Recipients | Best For |
| :--- | :--- | :--- |
| **Free (`Free`)** | Local glossary → session cache → **Microsoft Bing Web** (`cn.bing.com`) → **MyMemory**; may also try **Google** when a non-direct proxy is set or Google fallback is explicitly enabled. | Zero-config out-of-the-box use (best-effort free chain) |
| **AI (`Ai`)** | Sends text to your configured OpenAI-compatible endpoint (preset: DeepSeek `deepseek-flash` with thinking disabled by default). With **Allow AI Fallback** enabled, failures can fall back to eligible free providers within the remaining budget. | Highest accuracy, context awareness, and reliability |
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
| **Local vs. Remote Data** | Screenshots, capture coordinates, and parsed **player sender name fields** stay strictly local. Only stripped **message bodies** and **Reply Bar input** are sent when remote translation is enabled and local glossary/cache misses. Lines with ambiguous or damaged player prefixes stay local. *(Names typed inside free text, e.g. `heal Kim99`, are part of the message body; Demo Mode and the Translation Sandbox follow your active policy.)* |
| **Credentials & Diagnostics** | API keys, custom API endpoints, and unreadable configuration backups are encrypted with current-user **Windows DPAPI** in `%AppData%\OWTranslator\config.json`. If a custom endpoint cannot be decrypted, AI dispatch is hard-blocked to prevent sending keys to the default endpoint. Diagnostics record only redacted `Host`, allowlisted `Path`, `HTTP Status`, and elapsed milliseconds—**never chat text, query strings, keys, tokens, or cookies**. |
| **Reply Clipboard Privacy** | Copied replies carry Windows exclusion flags for clipboard history, cloud sync, and clipboard monitors (DWORD `0`), while remaining ready for manual `Ctrl+V` pasting. |
| **Zero Proprietary Redistribution** | Microsoft Snipping Tool binaries (`oneocr.dll`, `oneocr.onemodel`, `onnxruntime.dll`) are OS-local components and are **strictly excluded** from Git history and all release archives (enforced automatically by `audit-release.ps1`). |

---

## Current Beta Status & Pending Sign-Offs

OW Translator is currently in **v0.1.3 Beta**. The following items remain pending before removing the Beta label (see full metrics in the [Win11 Verification Report](docs/superpowers/verification/2026-12-10-win11-verification.md)):

- **OneOCR BBox Metric**: On the 56-item synthetic labeled replay at 1.5×, OneOCR achieves **56/56** channel accuracy and **56/56** exact parsing (0 missed/split/extra lines), with a BBox P95 of `3.333 px` (above the ≤ 1.5 px target due to native box vs. ink-box boundary definitions), pending evaluation on real annotated game frames;
- **Pending Hardware Sign-Offs**: Unpackaged portable verification on target Windows 10 x64, 60-second live *Overwatch* match CPU/FPS benchmarks, real game-frame replay with all four Windows OCR language packs installed, mixed-DPI multi-monitor live interaction, and cross-device clipboard sync testing.

---

## Build, Test & Audit

Install the **.NET 10 SDK** on Windows x64 and run from the repository root:

```powershell
# 1. Release build & full unit test suite (773 passing tests)
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# 2. Build portable packages (generates release-manifest.json and runs release audit automatically)
.\scripts\publish-portable.ps1                                              # Framework-dependent (~6.8 MB)
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained  # Self-contained (~79.3 MB)

# 3. Run standalone release audit & 15 negative security audit fixtures
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip -ExpectedManifestPath .\dist\OWTranslator-win-x64\release-manifest.json
.\scripts\test-release-audit.ps1 -ReleaseDir .\dist\OWTranslator-win-x64
```

- **Design Spec**: [docs/superpowers/specs/2026-12-10-ow-translator-design.md](docs/superpowers/specs/2026-12-10-ow-translator-design.md)
- **License**: Licensed under the **MIT License** — see [LICENSE](LICENSE).
