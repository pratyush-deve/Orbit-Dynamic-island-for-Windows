# PROJECT ORBIT 2.0 — Native Windows Desktop Companion

> **High-Performance, Always-On-Top Windows Companion built with .NET 10, C# 14, WPF, and Native Win32 APIs.**

### 🚀 Completed Features & Modes

- ✅ **CTRL Mode (System Controls)**: Compact, equal-sized horizontal card strip providing live status detection and controls for Microphone (global Windows capture mute), Wi-Fi (adapter state & connected network SSID), Bluetooth (radio state & connected devices), Master Volume slider with auto-mute at 0% / auto-unmute above 0% and direct icon quick-mute toggle, and native Windows Settings access (`ms-settings:`).
- ✅ **DEV Mode (Developer Workspace Launcher)**: Streamlined developer workspace launcher with automatic tool discovery, independent detection and branding for both **Antigravity** and **Antigravity IDE**, Android Studio, and Google Chrome (with ChatGPT). Includes Manage Apps configuration with collapsible search, invisible smooth scrolling, selection persistence, and one-click workspace activation.
- ✅ **AI Mode (Antigravity AI Agent Hub, Observer & Interactive Chat)**:
  - Real-time read-only observation of **Antigravity** and **Antigravity IDE** agent sessions via SQLite WAL queries and transcript streaming.
  - Interactive Material 3 conversational chat powered by Antigravity CLI ACP (Agent Control Protocol).
  - Strict database namespace isolation between Windows and Mobile conversations.
  - Granular permission response engine with auto-approval for Mobile sessions and safe manual confirmations for Desktop sessions.
- ✅ **Mobile Companion Integration (ORBIT Windows ↔ Android LAN Server)**:
  - Built-in lightweight HTTP/WebSocket LAN server (`MobileLanServer`) running on port `8765`.
  - Secure QR-code pairing with HMAC-SHA256 authenticated sessions.
  - Live phone telemetry: battery percentage, charging state, health, temperature, Wi-Fi link speed, Bluetooth status, and storage usage.
  - Bidirectional real-time clipboard synchronization (text, URLs, and image payloads).
  - Low-latency remote trackpad with cursor movement, tap-to-click, two-finger scrolling, and hardware button simulation via Win32 `SendInput`.
  - High-throughput chunked universal file transfer supporting arbitrary files (`.xlsx`, `.csv`, `.docx`, `.pdf`, `.zip`, `.jpg`, `.mp4`, etc.) with SHA-256 chunk integrity verification.
  - Embedded receiving panel with image thumbnails and in-interface dynamic preview overlay (resolution, size, Save As, and image carousel navigation without opening external windows).
- ✅ **Dynamic Responsive Sizing & Z-Order Management**: Downward-expanding popup anchored to the top screen edge, smoothly animating height according to active screen content. Native Win32 WinEvent foreground hooks prevent Z-order loss to keep ORBIT consistently accessible.

All source code, solution files, and test projects are located in [`ORBIT-WPF/`](ORBIT-WPF/).

See the comprehensive [ORBIT-WPF README](ORBIT-WPF/README.md) for architecture, design specifications, and API documentation.

### Quick Commands

Build solution:
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" build ORBIT-WPF\Orbit.sln
```

Run test suite:
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" test ORBIT-WPF\Orbit.sln
```

Run application:
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project ORBIT-WPF\Orbit\Orbit.csproj
```
