# OW Translator

> Real-time Windows chat translator companion for *Overwatch 2* international servers — local ZH / EN / KO / JA OCR, non-overlapping click-through HUD, and zero-injection reply workflow.

[简体中文](README.md) · **English**

![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=flat-square)
![Runtime](https://img.shields.io/badge/.NET-10%20LTS-512BD4?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-2EA043?style=flat-square)
![Anti-Cheat](https://img.shields.io/badge/Game%20Boundary-Zero%20Injection-FA9C1E?style=flat-square)

**Contents**: [Screenshots](#screenshots) · [Highlights](#highlights) · [Quick Start](#quick-start) · [Default Hotkeys](#default-hotkeys) · [Translation Modes](#translation-modes) · [Platform Support](#platform-support) · [Local OCR Setup](#local-ocr-setup) · [Privacy & Anti-Cheat](#privacy-security--anti-cheat-boundary) · [Build, Test & Package](#build-test--package)

---

## Screenshots

> **Non-overlapping Click-Through HUD & `F6` Reply Bar** — anchors cleanly outside the calibrated chat region, preserves original player names & channel color bars, and filters system events automatically:

![Click-through HUD overlay and F6 reply bar demo](docs/assets/overlay-reply-demo.png)

> **Main Companion UI · Live Dark / Light Theme Switching** — telemetry cards, instant translation sandbox, and floating control dock:

| Dark Mode (Default) | Light Mode |
| :---: | :---: |
| ![Main dashboard in Dark Mode](docs/assets/home-dark.png) | ![Main dashboard in Light Mode](docs/assets/home-light.png) |

---

## Highlights

- **4-Language Bidirectional Translation**: Translates incoming **English, Korean, and Japanese** chat into Simplified Chinese in real time. Press `F6` to open the reply bar, translate Chinese into **EN / KO / JA** (or auto-match the last non-Chinese speaker), and copy the result to paste manually in game.
- **Non-Overlapping Click-Through HUD**: Anchors **above, below, to the left, or to the right** of the in-game chat box without covering original messages or channel colors. It changes sides or hides when space is tight and can fade when idle.
- **Smart Chat Filtering**: Focuses on player-typed Team, Match (All), Group, and Whisper channels while filtering hero switches, join/leave notices, and voice wheel lines. Includes line merging, multi-frame consensus, and self-echo suppression.
- **4,400+ Built-in Overwatch Glossary Entries**: Covers all 55 heroes (official names & nicknames), core abilities/ultimates, Perks, Korean consonant chat shorthand (`ㄱㄱ`, `ㅈㅅ`, `ㅅㄱ`, `정치`), and Japanese server callouts (`ミリ`, `アンチピック`, `リグル`), with live hot-editing in the UI.
- **Flexible Translation & Proxy Modes**: Choose between **zero-key Free mode**, **DeepSeek / OpenAI-compatible AI**, or **Local-Only offline glossary**, with built-in proxy options (`Direct`, `System`, `HTTP`, `SOCKS5`).
- **Dual Local OCR & Light/Dark UI**: Prioritizes isolated-process **OneOCR** on Windows 11 with native **Windows OCR** fallback across Windows 10/11. Features instant **Dark / Light theme** switching, a **Demo Mode** for desktop testing, and a live **Translation Sandbox**.

---

## Quick Start

### Prerequisites

- **Game Display**: Run *Overwatch 2* in **Borderless Windowed** or **Windowed** mode with standard **SDR** (HDR disabled).
- **Runtime**:
  - **Framework-dependent portable package**: requires **.NET 10 Desktop Runtime (x64)**.
  - **Self-contained portable package**: bundles the runtime; extract and run directly.

### 3 Steps to Start

1. **Extract & Launch**
   Extract the full archive to a local folder, run `OwTranslator.App.exe`, and review the first-launch privacy notice.
2. **Calibrate the Chat Box (`F7`)**
   In game (or switch to **Demo Mode** on the home page to test any desktop text), press `F7` and drag over the chat area.
   - Game selections are saved relative to the game client area and follow window movement.
   - Demo selections use separate absolute desktop coordinates.
3. **Monitor & Reply**
   Monitoring starts when you confirm the `F7` selection. Translations appear outside the chat region. To reply, press **`F6`** → type Chinese and press `Enter` → paste the copied translation with `Ctrl+V` in game and send it manually.

> [!TIP]
> **Streamer Mode ("Hide My Name")**: Because *Overwatch 2* replaces your visible name with a random anonymous BattleTag, disable **Self-Echo Suppression** (or leave your display name blank) in **Overlay & Filters** to avoid rare accidental name collisions.

---

## Default Hotkeys

All hotkeys can be customized on the **Overlay & Filters** page:

| Default Key | Action | Notes |
| :---: | :--- | :--- |
| `F6` | Open Reply Bar | Press `Enter` to translate & copy; `Esc` to cancel |
| `F7` | Calibrate Capture Region | Select the game chat box (or Demo capture box) |
| `F8` | Pause / Resume Monitoring | Temporarily suspends capture while keeping history |
| `F9` | Toggle Translation Overlay | Quickly show or hide the floating HUD |

> Capture automatically pauses if the game is minimized, resized out of bounds, or occluded, resuming once restored or recalibrated with `F7`.

---

## Translation Modes

Switch strategies anytime on the **Translation Engine** page:

| Mode | Pipeline & Data Recipients | Best For |
| :--- | :--- | :--- |
| **Free (`Free`)** | Local glossary → session cache → **Microsoft Bing Web** (`cn.bing.com`) → **MyMemory**; may also try **Google** if a non-direct proxy is configured or Google fallback is explicitly enabled. | Zero-config out-of-the-box use (best-effort free chain) |
| **AI (`Ai`)** | Sends text to your configured OpenAI-compatible endpoint (preset: DeepSeek `deepseek-flash` with thinking mode disabled by default). If **Allow AI Fallback** is enabled, failed requests fall back to eligible free providers within the remaining budget. | Highest translation quality, context awareness & reliability |
| **Local Only (`LocalOnly`)** | Exact local glossary phrase matching only. **No remote cache lookup and zero network traffic.** | Offline use or strict no-egress setups |

![Translation engine and proxy settings](docs/assets/translation-engine.png)

<details>
<summary><strong>Free-Chain Live Test Notes & Quotas (Click to expand)</strong></summary>

- **MyMemory Anonymous API**: 500-byte per-request cap and an advertised 5,000-character daily anonymous allowance; shared exit IPs frequently hit HTTP 429 rate limits.
- **2026-12-10 Local Verification** (direct connection, no proxy, Google OFF, 2 cold-session runs / 6 requests total):
  - **5/6 succeeded**: Run 1 translated KO→ZH, JA→ZH, and ZH→EN via Bing Web; Run 2's ZH→EN timed out at the 3.0s chain deadline.
  - Standalone MyMemory probes returned HTTP 429 on this IP.
- Bing session cookies remain strictly in memory and are sent only with the same-origin translation POST.

</details>

---

## Platform Support

The API compilation baseline is **Windows build 19041 (x64)**. Microsoft OS/.NET servicing windows and this app's hardware qualification are tracked separately:

| Tier | Scope | Status & Conditions |
| :--- | :--- | :--- |
| **Tier A · Serviced Platforms** | `.NET 10 LTS` on currently serviced x64 editions:<br>• Win11 25H2+ / 24H2 Enterprise & Education / LTSC 2024<br>• Win10 Enterprise LTSC 2021 / IoT LTSC 2021 | Both the installed runtime and the exact Windows edition/release must be in service. |
| **Tier B · v1 Release Qualification** | • Win11 x64: live-tested with OneOCR & Windows OCR<br>• Target Win10 x64: live-tested with **unpackaged portable EXE** + Windows OCR | **Win11 verified**;<br>**Windows 10 portable support is unverified pending a target-machine test.** |
| **Tier C · Community Best Effort** | Other build 19041+ x64 systems (including EOL Win10 2004–22H2, Win11 21H2–23H2, and Win11 24H2 Home/Pro) | Same API baseline; best-effort compatibility without servicing guarantees. |

> [!IMPORTANT]
> **Windows 10 Qualification Notice**: Unpackaged portable execution of `Windows.Media.Ocr` on a target Windows 10 x64 machine has **not yet been signed off**. Treat Win10 portable support as pending target-machine verification.

---

## Local OCR Setup

### 1. Windows 11 (Recommended `Auto` Mode · OneOCR)

- Ensure **Microsoft Snipping Tool** is installed and up to date.
- In **Auto** mode, the app discovers compatible components from the local `Microsoft.ScreenSketch` package, caches them under `%LocalAppData%\OWTranslator\oneocr\versions\`, and runs inference inside an **isolated worker process** (auto-reclaimed and automatically falling back to Windows OCR on repeated crash/timeout).
- After updating Snipping Tool, click **Redetect** on the **Glossary & OCR** page.

### 2. Windows 10 / 11 (Windows OCR Fallback)

Ensure the OCR capability for each desired language is installed (installing only a display language may omit OCR):

- **Settings UI**: Go to `Settings → Time & language → Language & region` → add English / Korean / Japanese / Simplified Chinese → open **Language options** and install optional typing/OCR features. Check active languages and priority order on the app's **Glossary & OCR** page.
- **Elevated PowerShell**:

```powershell
# 1. List available OCR language capabilities and their install state
Get-WindowsCapability -Online | Where-Object Name -like 'Language.OCR*' | Select-Object Name, State

# 2. Install the required capability by its exact name (example: Japanese)
Add-WindowsCapability -Online -Name 'Language.OCR~~~ja-JP~0.0.1.0'
```

---

## Privacy, Security & Anti-Cheat Boundary

### Data Handling & Privacy

- **Stays Local**: Screenshots, pixel buffers, capture coordinates, and parsed **sender name fields** never leave your machine.
- **Sent Remotely**: Only message bodies (with player prefixes stripped) and Reply Bar input are transmitted when remote translation is enabled and local glossary/cache misses.
  - OCR lines with an ambiguous player prefix stay local.
  - Note: Names typed inside free text (e.g., `heal Kim99`) are part of the message body and will be transmitted.
  - The home page **Translation Sandbox** follows your active translation policy; in **Demo Mode**, any recognized text inside the capture box follows the same policy.
- **Credentials & Redacted Diagnostics**:
  - API keys and custom API endpoints are encrypted with current-user **Windows DPAPI** inside `%AppData%\OWTranslator\config.json`. Unreadable configurations are backed up with the same protection.
  - Diagnostic entries record only `Host`, allowlisted `Path`, `HTTP Status`, and elapsed milliseconds — **chat text, query strings, API keys, tokens, and cookies are never logged**.
  - `Direct` proxy mode bypasses system proxies; loopback endpoints (`localhost` / `127.0.0.1`) always connect directly.
- **Reply Clipboard**: Replies carry the Windows flags that exclude them from clipboard history and device sync. Paste with Ctrl+V and send manually.

### Anti-Cheat & Game Interaction Boundary

- Uses only standard Windows desktop primitives: **desktop BitBlt**, **read-only window metadata**, **external topmost windows**, and the **system clipboard**.
- **Zero Intrusion**: No DLL injection, no game memory reading, no DirectX/graphics hooking, and no simulated keyboard/mouse input (you paste and send every reply yourself).
- *Disclaimer: These constraints describe how the app operates; final compliance and enforcement decisions belong solely to the game operator.*

---

## Build, Test & Package

Install the **.NET 10 SDK** on Windows x64 and run from the repository root:

```powershell
# Release build & full unit test suite
dotnet build OwTranslator.sln -c Release
dotnet test OwTranslator.sln -c Release

# Build default framework-dependent portable package (runs release audit automatically)
.\scripts\publish-portable.ps1

# Run source, staging, and ZIP security audit manually
.\scripts\audit-release.ps1 -ReleaseDir .\dist\OWTranslator-win-x64 -ZipPath .\dist\OWTranslator-win-x64.zip

# Build a self-contained package bundling the .NET runtime:
.\scripts\publish-portable.ps1 -Configuration Release -Runtime win-x64 -SelfContained
```

- **Outputs**: `dist/OWTranslator-win-x64/` and `dist/OWTranslator-win-x64.zip`.
- **Verification Report**: See [Win11 Verification Report](docs/superpowers/verification/2026-12-10-win11-verification.md) for machine specs, IPC/OCR benchmarks, memory telemetry, fault recovery metrics, and remaining release sign-offs.

---

## License & Third-Party Notice

- Source code is licensed under the **MIT License** — see [LICENSE](LICENSE).
- Microsoft Snipping Tool binaries (`oneocr.dll`, `oneocr.onemodel`, `onnxruntime.dll`) are local OS-provided components and are **strictly excluded** from source control and release archives (enforced by `audit-release.ps1`).
