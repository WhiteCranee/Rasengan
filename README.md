<div align="center">

# 🌀 Rasengan

**Ultra-fast, native Windows voice & vision desktop assistant powered end-to-end by Mistral AI.**

[![Build & Test](https://github.com/WhiteCranee/Rasengan/actions/workflows/ci.yml/badge.svg)](https://github.com/WhiteCranee/Rasengan/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/WhiteCranee/Rasengan?color=00b2ff&label=Download)](https://github.com/WhiteCranee/Rasengan/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D6?logo=windows)](https://github.com/WhiteCranee/Rasengan/releases/latest)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MITNC-1.0](https://img.shields.io/badge/License-MIT%20%2B%20NO%20CLAUDE%20(MITNC--1.0)-10B981.svg)](LICENSE)

*One floating 120 FPS procedural Rasengan orb. Two independent cursors. Local offline `"activate"` wake word. Zero pre-trigger recording or screenshots.*

**[⬇️ Download Latest Windows Release (`Rasengan-win-x64.zip`)](https://github.com/WhiteCranee/Rasengan/releases/latest)**

</div>

---

## ⚡ 10-Second Setup (No SDK Required)

1. **[Download `Rasengan-v1.0.0-win-x64.zip`](https://github.com/WhiteCranee/Rasengan/releases/latest)**, extract it anywhere, and double-click **`Rasengan.exe`**.
2. **The Rasengan orb expands into a glowing Setup Sphere** right at the top-center of your screen:
   - Click **`1. Get API Key at Mistral ↗`** → opens [console.mistral.ai/api-keys](https://console.mistral.ai/api-keys) (sign in with Google, GitHub, Microsoft, Apple, or email → **Create new key** → **Copy**).
   - Click **`Paste & Go`** *(or paste/type your key and press **Enter**)*.
3. Rasengan verifies your key live, auto-picks the fastest vision model available on your Mistral plan, encrypts your key locally with **Windows DPAPI**, and **morphs back down into the sleek click-through floating orb**.
4. Say **`"activate"`** (or hold **`Ctrl + Alt + Space`**) and talk naturally!

> **Power users:** Set `MISTRAL_API_KEY` in your environment variables before launching for zero-click startup. You can reopen the morphing Setup Sphere anytime via **System Tray → Quick Setup Guide (15s)…**.

---

## 🚀 Why Rasengan Beats Skydive & Typical Desktop AI Assistants

| Capability | 🌀 **Rasengan (Native .NET 10 + Mistral AI)** | Typical Cloud / Skydive-style Assistants |
|---|---|---|
| **Runtime & Footprint** | **Native C# / WPF / Win32 / DXGI** — 60–120 FPS zero-allocation orb, instant startup | Heavy Electron/Chromium wrappers consuming high RAM & CPU |
| **Dual Independent Cursors** | **Two separate cursors:** your physical mouse stays free while Mistral operates its own GPU-composited cyan **`M`** pointer. `0 ms` virtual moves, zero-steal `WM_MOUSEWHEEL` scroll, button-hold protection, and motion-delta cursor restore | Hijacks your single hardware cursor, cancels drags, fights your hand |
| **Wake-Word Privacy** | **100% offline Windows SAPI** (`"activate"`). **Zero** mic recording, storage, or screenshots before activation + manual `Ctrl+Alt+Space` Push-to-Talk fallback | Always-on cloud mic streaming or ambiguous background capture |
| **Uninterrupted Flow** | Ordinary mouse movement, clicks, typing, and `Esc` **never** pause it; executes directly without constant `"Should I proceed?"` interruptions (opt-in available) | Constantly pauses on mouse jiggle or interrupts every click with dialogs |
| **Speed & Token Efficiency** | Single latest `1024px @ Q64` frame, perceptual hash & UIA diff dedup, batched multi-action turns (`click + type + done` in 1 round-trip), `< 1 ms` batched typing, `< 5 ms` local OS reflex commands | Resends full high-res screenshots & giant DOM trees on every single click |
| **Visual Grounding** | Deep cached Windows UIA `FindAll` + in-memory `0..1000` cyan ruler grid + orange `[#N]` Set-of-Mark badges (never shown on your desktop) | Blind raw coordinate guessing that misses small buttons |
| **Streaming & Recording (OBS)** | **Visible in OBS Display Capture** (`WDA_NONE`) while **100% click-through** (`WS_EX_TRANSPARENT \| WS_EX_NOACTIVATE`) | Either invisible in recordings or blocks desktop clicks |
| **Cost & Key Ownership** | **BYOK direct to `api.mistral.ai`**, local Windows DPAPI encryption, built-in **Subscription-Only Guard** (`HTTP 402` protection + monthly token cap) | Extra subscription markup or cloud proxy handling your credentials |

---

## 🧠 Architecture & Stack

- **Vision & Tool-Calling Brain:** `mistral-5-flash` (default, `reasoning_effort: low`), `mistral-5-nano`, `mistral-large-4`, `mistral-small-latest`, `ministral-8b-latest` via streaming HTTP/2 SSE with automatic model-tier fallback and self-healing tool-call history.
- **Realtime Voice Input (STT):** `voxtral-mini-transcribe-realtime-3-1` over WebSocket (`wss://api.mistral.ai/v1/audio/transcriptions/realtime`), connected **only after** wake-word or Push-to-Talk activation and closed automatically once the turn completes.
- **Realtime Voice Output (TTS):** `voxtral-mini-tts-3-1` over WebSocket (`wss://api.mistral.ai/v1/audio/speech/realtime`, 24 kHz 16-bit WAV PCM) with instant barge-in audio flush.
- **Local Wake-Word Engine:** 100% offline Windows `System.Speech` recognizer with weighted `DictationGrammar` rejection filter (empirically rejects background speech and near-homophones while triggering crisply on `"activate"`).
- **Native Windows Engine:**
  - Hardware-accelerated **DXGI Desktop Duplication** (`unsafe Buffer.MemoryCopy`) with instant GDI fallback and Per-Monitor V2 DPI awareness.
  - Deep cached **Windows UI Automation (UIA)** interactive element scanner.
  - **Independent Dual-Cursor `Win32InputController`** with atomic micro-click + motion-delta restoration and kernel-batched Unicode typing.

---

## 🎛️ Controls

| Action | How |
|---|---|
| **Wake Word (default, offline)** | Say **`"activate"`** → orb flares & pulsing **`● LISTENING — SPEAK NOW`** pill appears |
| **Push-to-Talk Only** | Taskbar **Show hidden icons** → right-click Rasengan → **`Push-to-Talk Only`** (or Settings) → hold **`Ctrl + Alt + Space`** |
| **Continuous Listening (Always On)** | Taskbar **Show hidden icons** → right-click Rasengan → **`Continuous Listening (Always On)`** (or Settings → **Continuous**) — auto-sleeps after **12 s** of quiet (`0` usage) with instant 480 ms pre-roll voice wake |
| **Push-to-Talk (1-click anytime)** | System Tray → **Push-to-Talk Now (Listen Once)** or Settings → **Push-to-Talk Now** |
| **Open Morphing Setup** | System Tray → **Quick Setup Guide (15s)…** or Settings → **Setup Guide** |
| **Settings & Usage** | **`Ctrl + Shift + Space`** or double-click the System Tray icon |
| **Move / Re-center Orb** | System Tray → **Move Rasengan** / **Re-center Rasengan** |
| **Emergency Stop** | Say **`"stop"`** / **`"pause"`** / **`"cancel"`** or press **`Ctrl + Shift + Esc`** |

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
dotnet publish src/Rasengan.App/Rasengan.App.csproj -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o publish/Rasengan-win-x64
```

---

<div align="center">
Made with ⚡ for Windows + Mistral AI · Licensed under <a href="LICENSE">MIT + NO CLAUDE (MITNC-1.0)</a>
</div>
