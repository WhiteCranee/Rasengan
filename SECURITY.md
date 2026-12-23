# Security & Privacy Policy

## Local Credential Protection
- **No bundled secrets:** This repository contains zero API keys, tokens, user settings, or logs.
- **Windows DPAPI encryption:** When a user connects their Mistral account, their API key is encrypted locally at `%LOCALAPPDATA%\Rasengan\mistral-api-key.dpapi` using `ProtectedData` (`DataProtectionScope.CurrentUser`), bound to the local Windows user profile.
- **Direct-to-Mistral only:** Credentials are sent strictly to `https://api.mistral.ai` and `wss://api.mistral.ai` over TLS — never to any third-party proxy or telemetry server.
- **One-click Sign Out:** Clicking **Sign Out** in Settings deletes the local encrypted `.dpapi` file immediately.

## Pre-Trigger Audio & Screen Privacy
- Continuous listening is **disabled by default** (`WakeWordOnly` mode).
- Before the local offline wake word (`"activate"`) or manual Push-to-Talk (`Ctrl + Alt + Space`), Rasengan performs **zero** audio recording, storage, or transmission and **zero** screenshot capture or transmission.
- Wake-word detection runs 100% locally via Windows offline SAPI (`System.Speech`).

## Reporting a Vulnerability
If you discover a security issue, please open a private security advisory on GitHub rather than posting exploit details or credentials publicly.
