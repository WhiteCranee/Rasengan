<div align="center">

# 🌀 Rasengan

**Ultra-fast, native Windows voice & vision desktop assistant powered end-to-end by Mistral AI.**

[![Build & Test](https://github.com/WhiteCranee/Rasengan/actions/workflows/ci.yml/badge.svg)](https://github.com/WhiteCranee/Rasengan/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/WhiteCranee/Rasengan?color=00b2ff&label=Download)](https://github.com/WhiteCranee/Rasengan/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D6?logo=windows)](https://github.com/WhiteCranee/Rasengan/releases/latest)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MITNC-1.0](https://img.shields.io/badge/License-MIT%20%2B%20NO%20CLAUDE%20(MITNC--1.0)-10B981.svg)](LICENSE)

*One zero-clip, voice-morphing Rasengan orb. Two independent cursors. Apple-minimal floating answers. Local offline `"activate"` wake word. Zero pre-trigger recording or screenshots.*

**[⬇️ Download Latest Windows Release (`Rasengan-v1.1.0-win-x64.zip`)](https://github.com/WhiteCranee/Rasengan/releases/latest)**

</div>

---

## ⚡ 10-Second Setup (No SDK Required)

1. **[Download `Rasengan-v1.1.0-win-x64.zip`](https://github.com/WhiteCranee/Rasengan/releases/latest)**, extract it anywhere, and double-click **`Rasengan.exe`**.
2. **The Rasengan orb expands into a glowing Setup Sphere** right at the top-center of your screen:
   - Click **`1. Get API Key at Mistral ↗`** → opens [console.mistral.ai/api-keys](https://console.mistral.ai/api-keys) (sign in → **Create new key** → **Copy**).
   - Click **`Paste & Go`** *(or paste/type your key and press **Enter**)*.
3. Rasengan verifies your key live, auto-picks the fastest vision model available on your Mistral plan, encrypts your key locally with **Windows DPAPI**, and **morphs back down into the sleek click-through floating orb**.
4. Say **`"activate"`** (or hold **`Ctrl + Alt + Space`**) and talk naturally!

> **Power users:** Set `MISTRAL_API_KEY` in your environment variables before launching for zero-click startup. Reopen the morphing Setup Sphere anytime via **System Tray → Quick Setup Guide (15s)…**.

---

## 🚀 Why Rasengan Stands Apart

| Capability | 🌀 **Rasengan (Native .NET 10 + Multi-Provider AI)** | Typical Desktop AI Assistants |
|---|---|---|
| **Runtime & Footprint** | **Native C# / WPF / Win32 / DXGI** — zero-flicker pre-baked 48-frame 188×188 zero-clip orb, DWM TopMost z-order watchdog so it never drops behind apps, and hash-first DXGI capture skipping GDI/JPEG encoding on unchanged frames | Heavy Electron/Chromium wrappers consuming high RAM & CPU or flickering under GPU overlays |
| **Minimalist Floating HUD** | **Pure floating orb** that organically morphs shape while you talk or think — zero green bars, zero chat windows. Short answers type character-by-character (`~140 chars/s`) in clean background-less floating typography on the left-middle screen; **silent by default** (TTS toggleable) | Cluttered chat sidebars, noisy banners, and mandatory verbose voice chatter |
| **Dual Independent Cursors** | **Two separate cursors:** your physical mouse stays free while Rasengan operates its own tiny `112×72` click-through **`[MISTRAL]`** pointer. `0 ms` virtual moves, zero-steal `WM_MOUSEWHEEL` scroll, drift-proof click re-pinning with user motion-delta restore, hardware `SendInput` `drag` / multi-point `drag_path` freehand drawing, and mid-typing focus-steal protection | Hijacks your single hardware cursor, drifts mid-click, breaks WinUI/Paint drags, or dumps text into surprise popups |
| **Stateful Anti-Freeze UIA + Sniper Aiming** | 550 ms timeout-isolated **Windows UI Automation** scanning live popups/dropdowns, control values (`val="..."` / `[PWD]`), toggle/selection/expand states (`[on]`/`[off]`/`[selected]`/`[expanded]`), keyboard focus, automatic **duplicate-button sibling disambiguation** (`[near: ...]`), full-tree **`target_text` 1-pixel snap**, 22 px magnetic small-icon snap, 4-edge cyan `0..1000` grid, and global-ruler `zoom_region` | Blind coordinate guessing on compressed screenshots, hangs on frozen app trees, or misclicks repeated `"Edit"` / `"Add to cart"` buttons |
| **Smart Text-First Vision & Verification** | **Smart Text-First mode** skips redundant JPEG uploads on rich accessible apps (`2–3×` faster turns) while automatically attaching pixels on visual/canvas prompts, `< 8` controls, UIA timeouts, failures, or explicit `look()`. Every action runs **zero-model local post-action verification** (pure raw desktop pixel hash + substantive UIA fingerprint + Administrator/UIPI elevation detection), a **mid-batch popup/alert watcher**, and an always-on **accidental window-close guard** | Uploads heavy screenshots every step, blindly claims `"done"` after dead clicks or UIPI-dropped Admin clicks, and clicks straight through surprise error dialogs |
| **Instant Time-to-Action & Voice Barge-In** | **`100 ms` Voxtral Realtime STT** (`260 ms` endpointing, English-locked), hot screen/UIA pre-capture while speaking, live mid-speech cursor pre-aiming, speculative early launch on crystal-clear commands, **`< 15 ms` local OS reflexes** (app launch, window snap/min/max/close, media/volume, browser/edit shortcuts), and **instant cancellation of any active action the moment you speak** | Waits silently after every sentence and keeps clicking after you try to interrupt |
| **Wake-Word Privacy & Modes** | **3 one-click modes** in System Tray: **Wake Word** (`"activate"`, 100% offline Windows SAPI, zero pre-trigger mic/screenshots), **Push-to-Talk Only** (`Ctrl+Alt+Space`), or **Continuous Listening** (12 s quiet auto-sleep with `0` usage + 480 ms pre-roll) | Always-on cloud mic streaming or ambiguous background capture |
| **Multi-Provider & Key Ownership** | **Mistral AI 1-click default** plus built-in presets for **OpenRouter, OpenAI, DeepSeek, Groq, Ollama, LM Studio, and Custom** OpenAI-compatible endpoints (keyless for local loopback), local Windows DPAPI encryption, and built-in **Subscription-Only Guard** (`HTTP 402` protection + optional monthly token cap) | Locked to a single cloud vendor or proxy handling your credentials |

---

## 🧠 Architecture & Stack

- **Vision & Tool-Calling Brain:** Default **Mistral AI** (`mistral-5-flash`, `mistral-5-nano`, `mistral-large-4`, `mistral-small-latest`, `ministral-8b-latest`) plus OpenAI-compatible provider presets (**OpenRouter, OpenAI, DeepSeek, Groq, Ollama, LM Studio, Custom**) over streaming HTTP/2 SSE with Smart Text-First Vision + on-demand `look()`, stale UI-mark compaction, dual full-screen + zoom retention, and self-healing tool-call history (`code 3230 / 3240` immune).
- **Zero-Model Verification & Safety Layer:**
  - Local post-action verifier checks pure desktop `RawPixelHash`, substantive UIA fingerprints (ignoring dead-button focus noise), window transitions, and typed field readback — automatically deferring premature `done` calls and forcing a fresh screenshot on dead clicks.
  - Mid-batch popup & alert watcher halts queued actions immediately if a surprise modal dialog, focus steal, or new error banner appears.
  - Native Windows token elevation check detects Administrator/UIPI windows before input so clicks never vanish silently.
  - Always-on accidental window-close guard blocks unrequested frame `Close` / `Alt+F4` actions unless explicitly asked.
- **Realtime Voice Input (STT):** `voxtral-mini-transcribe-realtime-3-1` over WebSocket (`wss://api.mistral.ai/v1/audio/transcriptions/realtime`, `language: "en"`, `100 ms` streaming delay, `260 ms` silence endpointing).
- **Optional Realtime Voice Output (TTS):** **OFF by default** (zero TTS sockets or credits used). Toggle **Spoken Voice Replies (TTS)** anytime in Tray or Settings to enable `voxtral-mini-tts-3-1` (24 kHz 16-bit WAV PCM) with instant barge-in flush.
- **Local Wake-Word Engine:** 100% offline Windows `System.Speech` recognizer with weighted `DictationGrammar` rejection filter.
- **Native Windows Engine:**
  - Hardware-accelerated **DXGI Desktop Duplication** (with first-frame black-surface guard + GDI fallback), hash-first early exit skipping overlay/JPEG work on unchanged frames, dense `48×27` `LockBits` perceptual hashing, tight `1024px @ Q64` (`~70 KB`) captures, and Per-Monitor V2 DPI awareness.
  - Anti-freeze (`550 ms` timeout-isolated) **Windows UI Automation (UIA)** scanner with same-process popup/dropdown capture, live control values/states/focus, duplicate-button sibling disambiguation, 4-tier button-first priority, closed-menu ghost filtering, multi-monitor fallback, and full-tree `target_text` + magnetic small-icon snapping.
  - **Independent Dual-Cursor `Win32InputController`** with drift-proof exact-pixel clicks (`22/25/25 ms` 60 Hz browser-safe timing), hardware `SendInput` `drag` / `drag_path` freehand strokes, zero-steal scroll, mid-typing focus-steal protection, and instant local app/window/media controls.

---

## 🎛️ Controls

| Action | How |
|---|---|
| **Interrupt Active AI Action** | **Just say anything** — instantly cancels active clicks, drags, typing, or thinking while listening for your new instruction (ordinary mouse moves, clicks, and typing never interrupt) |
| **Wake Word (default, offline)** | Say **`"activate"`** → orb morphs dynamically as you speak |
| **Push-to-Talk Only** | System Tray → **`Push-to-Talk Only`** (or Settings) → hold **`Ctrl + Alt + Space`** |
| **Continuous Listening (Always On)** | System Tray → **`Continuous Listening (Always On)`** — auto-sleeps after **12 s** quiet (`0` usage) with instant 480 ms pre-roll voice wake |
| **Toggle Spoken Replies (TTS)** | System Tray or Settings → **`Spoken Voice Replies (TTS)`** (OFF by default) |
| **Toggle Left-Side Floating Answers** | System Tray or Settings → **`Show Side One-Liner`** (ON by default) |
| **Open Morphing Setup** | System Tray → **Quick Setup Guide (15s)…** or Settings → **Setup Guide** |
| **Settings & Usage** | **`Ctrl + Shift + Space`** or double-click the System Tray icon |
| **Bring to Front / Move / Re-center** | System Tray → **Show / Bring Rasengan to Front**, **Move Rasengan**, or **Re-center Rasengan** |
| **Emergency Stop** | Say **`"stop"`** / **`"cancel"`** or press **`Ctrl + Shift + Esc`** |

---

## 🔒 Privacy & Security

- **Zero bundled secrets:** This repo and its Releases contain zero API keys, user settings, or logs.
- **Windows DPAPI encryption:** Your Mistral key is stored encrypted at `%LOCALAPPDATA%\Rasengan\mistral-api-key.dpapi`, readable only by your Windows user account. Click **Sign Out** anytime to delete it.
- **Zero pre-trigger capture:** Before you say `"activate"` or press Push-to-Talk, zero audio is recorded/buffered/sent and zero screenshots are captured.
- See [SECURITY.md](SECURITY.md) for full details.

---

## 🛠️ Build from Source

Requires **Windows 10/11 (x64)** and the **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**:

```powershell
git clone https://github.com/WhiteCranee/Rasengan.git
cd Rasengan
dotnet test Rasengan.sln
dotnet run --project src/Rasengan.App/Rasengan.App.csproj -c Release
```

### Package a Standalone Self-Contained Windows Release
```powershell
dotnet publish src/Rasengan.App/Rasengan.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o publish/Rasengan-win-x64
```

---

<div align="center">
Made with ⚡ for Windows + Mistral AI · Licensed under <a href="LICENSE">MIT + NO CLAUDE (MITNC-1.0)</a>
</div>
