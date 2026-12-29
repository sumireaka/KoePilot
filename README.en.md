# KoePilot for Windows · Native Windows x64 Port

Real-time voice & vision autonomous desktop agent for Windows 10/11, built with **.NET Framework 4.8 + WPF + Win32 + Windows UI Automation + WebView2 + shared Rust safety kernel**. Zero extra runtime installation — extract and run.

[简体中文](README.md) | **English**

[![Releases](https://img.shields.io/github/v/release/sumireaka/KoePilot?include_prereleases&style=flat-square)](https://github.com/sumireaka/KoePilot/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-1D1D1F?style=flat-square)](#quick-start)
[![Runtime](https://img.shields.io/badge/Runtime-.NET%20Framework%204.8%20%2B%20Rust-F05138?style=flat-square)](#build--test-from-source)
[![License](https://img.shields.io/badge/License-Apache--2.0-blue?style=flat-square)](LICENSE)

> **Attribution**: Ported from [YuyanYYt/AirCue](https://github.com/YuyanYYt/AirCue) (Apache-2.0) and inspired by [Lenfaa/SayHand](https://github.com/Lenfaa/SayHand) (MIT) for non-exclusive pointer leasing, zoomed re-checking, and concurrent small-target voting. Because upstream is developing its own Windows version, this repository independently maintains the native .NET Framework 4.8 zero-runtime Windows implementation.

---

## Key Capabilities

- **Autonomous Goal-Driven Reasoning**: Handles open-ended and high-level requests without step-by-step instructions (system settings changes, multi-tab research, checklists, file organization), automatically choosing reversible routes and pausing at irreversible gates (login, API keys/credentials, payment, booking, messaging, deletion).
- **Synced with macOS `v0.6.1–v0.6.5` Safety & Tracking**:
  - Shared Rust safety kernel (`Core/`) synced to `v0.6.5`: two-tier irreversible label gating with Unicode evasion stripping, 5 GPU terminal guards, single keys / DOM aliases / `hold_ms`, and `follow` target tracking.
  - 14px ViT alignment, universal `Norm1000` / `ImagePixels` coordinate picker, per-step red crosshair annotation, and `SharedVisionKVSession` prefix caching.
  - Zero-RTT `VoiceOnsetSceneTimeline` (immediate RAM purge on screen lock / password vaults), deterministic `ArithmeticVerificationGuard`, 4-tier `AXSurfaceCapability`, 1:1 pixel `VisualCaretDetector`, strict R2 draft/send separation + 90s duplicate-send ledger, and 20 Hz owner-fenced `VisualTargetTracker`.
- **Visual Self-Correction & Summary Overlay**:
  - Ephemeral missed-click red-ring zoom (`PressedCrop`, zero KV cache mutation);
  - Concurrent zoomed small-target voting (`SecondLookVoter`, including `not_here` anti-short-circuit consensus);
  - Floating top-right dark checklist card with optional yellow screen highlight (`SummaryCardOverlay`, non-activating, excluded from capture).
- **Windows-Native Safeguards**: Local 3D-Speaker CAM++ owner voiceprint verification, standalone Mandarin ASR with microphone priority, non-exclusive pointer lease with low-level physical input takeover hook, Esc emergency stop, cost ledger & budgets, and DPAPI-encrypted local settings.

---

## Quick Start

1. Download the versioned **`KoePilot-Windows-<version>-x64.zip`** from [GitHub Releases](https://github.com/sumireaka/KoePilot/releases), verify `SHA256SUMS.txt`, and extract it to its own folder. The historical `v0.6.5-rc.2` release still uses `AirCue-Windows-*` archive names and `AirCue.exe`; do not mix its binaries with newer source.
2. Run `KoePilot.exe` (this release candidate is unsigned; click *More info → Run anyway* if SmartScreen appears).
3. Open Settings from the floating capsule, paste one Beijing-region Alibaba Cloud Model Studio API key and save. Expand Advanced Settings to pick separate models for vision, realtime voice, planning, grounding and transcription. More Settings retains individual endpoints, credentials, permissions and budgets.
4. Press `Alt + Space` for live voice or `Ctrl + Alt + Space` for text input; press **`Esc`** anytime to stop immediately.

See the [Windows User Guide (Chinese)](Windows/README.md), [macOS v0.6.5 Parity Report](docs/Windows-vs-macOS-v0.6.5.md), [rc.6 release notes](docs/RELEASE-NOTES-0.6.5-rc.6.md), [rc.5 release notes](docs/RELEASE-NOTES-0.6.5-rc.5.md), [rc.4 notes](docs/RELEASE-NOTES-0.6.5-rc.4.md), [rc.3 notes](docs/RELEASE-NOTES-0.6.5-rc.3.md) and [rc.2 notes](docs/RELEASE-NOTES-0.6.5-rc.2.md).

---

## Build & Test from Source

Requires Windows 10/11 x64, built-in .NET Framework 4.8 (`csc.exe`), Rust 1.85+ (MSVC toolchain), and Node.js.

```powershell
powershell -ExecutionPolicy Bypass -File .\Windows\build.ps1 -Test
powershell -ExecutionPolicy Bypass -File .\Windows\build.ps1 -Package
```

## License & Notices

Licensed under **[Apache-2.0](LICENSE)**. See [NOTICE](NOTICE), [Windows/SayHand-LICENSE.txt](Windows/SayHand-LICENSE.txt), and [Windows/Speaker-NOTICES.txt](Windows/Speaker-NOTICES.txt).
