# ORBIT 2.0 — Native Windows Desktop Companion

> **High-Performance, Always-On-Top Windows Companion built with .NET 10, C# 14, WPF, and Native Win32 APIs.**

---

## 🌌 Overview

**ORBIT** is a minimal futuristic desktop companion designed specifically for Windows 11. It rests unobtrusively on your desktop as an animated pill with expressive vector eyes, reacts to cursor interactions, seamlessly expands into an island card on click, collapses automatically on loss of focus, supports drag-to-reposition across multi-monitor setups, and remains permanently recoverable via the Windows System Tray.

### ✨ Completed Capabilities & Modes

1. **CTRL Mode (System Controls)**:
   - Compact control strip with real-time hardware status detection.
   - **Microphone**: Live global Windows capture mute/unmute toggle.
   - **Wi-Fi**: Physical adapter enable/disable and real-time connected SSID detection.
   - **Bluetooth**: Radio toggle and connected Bluetooth device name/count reporting.
   - **System Volume**: Master volume slider with auto-mute at 0%, auto-unmute above 0%, and direct volume icon click for quick mute/unmute toggling.
   - **Settings**: Instant launch of native Windows Settings (`ms-settings:`).

2. **DEV Mode (Developer Workspace Launcher)**:
   - Dedicated development workspace launcher with automatic system discovery.
   - Distinct, decoupled detection and icons for both **Antigravity** (multicoloured logo) and **Antigravity IDE** (blue waveform logo).
   - One-click **ACTIVATE** button launching or foregrounding all selected development tools.
   - **Manage Apps View**: Collapsible search, invisible scrollbar with smooth mouse-wheel scrolling, independent selection toggles, and JSON persistence (`dev_workspace.json`).

3. **AI Mode (Antigravity AI Agent Hub, Observer & Interactive ACP Chat)**:
   - Non-intrusive, read-only observation of both **Antigravity** and **Antigravity IDE** agent sessions via SQLite WAL queries and transcript streaming.
   - Full Material 3 conversational chat powered by Antigravity CLI ACP (Agent Control Protocol).
   - Canonical SQLite conversation persistence with strict separation between Windows and Mobile namespaces (`origin` isolation).
   - Unrestricted auto-approval engine for Mobile-originated sessions with immutable desktop session isolation.
   - Real-time tool-call reconciliation, activity streaming, and dynamic mascot state synchronization (Working, Attention Needed, Error, Completed, Idle).

4. **Mobile Companion Integration (ORBIT Windows ↔ Android LAN Server)**:
   - High-performance built-in HTTP/WebSocket LAN server (`MobileLanServer`) on port `8765`.
   - Secure QR-code pairing protocol with nonce and HMAC-SHA256 session token verification.
   - Real-time mobile telemetry: battery level, charging status, health, temperature, Wi-Fi link speed, Bluetooth status, and phone storage.
   - Bidirectional real-time clipboard synchronization (plain text, formatted URLs, and base64 image data).
   - Low-latency remote trackpad with cursor translation, tap-to-click, two-finger scrolling, and hardware mouse button clicks via Win32 `SendInput`.
   - Universal chunked file transfer supporting arbitrary file formats (`.xlsx`, `.xls`, `.csv`, `.docx`, `.pptx`, `.pdf`, `.zip`, `.jpg`, `.mp4`, etc.) with SHA-256 chunk integrity verification.
   - In-interface received files panel with downsampled image thumbnails and embedded dynamic preview overlay (resolution dimensions, size, Save As dialog, and carousel navigation).

5. **Dynamic Responsive Layout & Z-Order Management**:
   - Screen-adaptive downward height expansion anchored to top screen position.
   - Smooth cubic easing transitions between Home, DEV, Manage Apps, CTRL, AI, and Mobile modes.
   - Native WinEvent foreground hooks preventing topmost Z-order loss on Windows 11.

---

## 🛠️ Architecture & Technology Stack

| Layer | Technology | Description |
| :--- | :--- | :--- |
| **Framework** | **.NET 10 (`net10.0-windows10.0.19041.0`)** | Built on .NET 10 runtime with C# 14 language features |
| **UI Engine** | **WPF + XAML** | Hardware-accelerated vector rendering with smooth double animations |
| **Native APIs** | **Win32 P/Invoke (`user32.dll`)** | Modular `SetWindowPos`, `MonitorFromPoint`, `GetMonitorInfo`, `RegisterHotKey`, `SendInput`, `SetWinEventHook` |
| **System Tray** | **Windows Forms `NotifyIcon`** | Native notification area icon with custom dark-themed context menu |
| **Concurrency & IPC** | **Named Mutex + Named Pipe** | Single-instance enforcement with cross-process restore signaling |
| **Mobile LAN Server** | **`HttpListener` + Sockets** | Local network pairing, telemetry, clipboard, trackpad, and file transfer |
| **AI Protocol** | **ACP (Agent Control Protocol)** | Process-managed stdin/stdout JSON-RPC communication with Antigravity CLI |
| **Local Persistence** | **SQLite + `System.Text.Json`** | SQLite conversation and message store with WAL journaling |
| **Dependency Injection** | **`Microsoft.Extensions.DependencyInjection`** | Clean separation between UI, domain services, and native platform |
| **Testing** | **xUnit** | 56 automated unit tests covering geometry, settings, AI persistence, ACP, and Mobile LAN protocol |

---

## 📂 Project Structure

```
ORBIT-WPF/
├── Orbit.sln
├── Orbit/
│   ├── App.xaml / App.xaml.cs          # Application bootstrapper, single-instance mutex & tray setup
│   ├── MainWindow.xaml / cs            # Transparent floating window, animation state machine, drag handler
│   ├── GlobalUsings.cs                 # Resolves WPF vs WinForms type collisions
│   ├── app.manifest                    # PerMonitorV2 DPI awareness & Windows 11 compatibility
│   ├── Core/
│   │   ├── OrbitApplication.cs        # DI Container builder & service registration
│   │   ├── OrbitState.cs              # Companion visual & operational states
│   │   ├── OrbitSettings.cs           # Serialized user preferences
│   │   └── OrbitLogger.cs             # Thread-safe local file logging
│   ├── Models/
│   │   ├── MonitorInfo.cs             # Multi-monitor bounds, work areas, and DPI scale
│   │   ├── WindowInfo.cs              # Desktop window representation
│   │   └── MobileModels.cs            # Device, telemetry, pairing, and file transfer models
│   ├── Services/
│   │   ├── WindowLifecycleService.cs  # Visual state (Collapsed/Expanded) & visibility controller
│   │   ├── SingleInstanceService.cs   # Mutex & Named Pipe IPC listener
│   │   ├── SettingsService.cs         # JSON persistence & position validation
│   │   ├── SystemControlsService.cs   # Audio volume, mic mute, Wi-Fi, Bluetooth, settings
│   │   ├── SystemMonitorService.cs    # CPU, RAM, GPU, and process telemetry
│   │   ├── Ai/
│   │   │   ├── Providers/             # AntigravityAcpBackendProvider (ACP JSON-RPC)
│   │   │   └── Persistence/           # SQLite repository with namespace isolation
│   │   └── Mobile/
│   │       ├── MobileLanServer.cs     # LAN HTTP/WebSocket endpoint dispatcher
│   │       ├── MobilePairingService.cs# QR pairing & HMAC-SHA256 session management
│   │       ├── MobileFileTransferService.cs # Universal chunked file receiving & validation
│   │       ├── TrackpadInputService.cs# Win32 SendInput cursor & click injection
│   │       ├── MobileClipboardService.cs # Bidirectional clipboard synchronization
│   │       ├── MobileAiService.cs     # Mobile ACP session bridge & auto-approval policy
│   │       └── MobileDeviceInfoService.cs # Paired device telemetry cache
│   ├── UI/
│   │   ├── Mascot/
│   │   │   ├── EyeMascot.xaml / cs    # Vector sclera, pupils, catchlights, organic blinking, saccades
│   │   └── Panels/
│   │       ├── ExpandedIsland.xaml/cs # Expanded card with eyes, brand label, and quick actions
│   │       ├── AiAgentMonitorView.xaml/cs # ACP chat UI, markdown rendering, tool cards
│   │       └── MobileIntegrationView.xaml/cs # Mobile pairing, telemetry, and file transfers with in-window preview
│   ├── Platform/
│   │   └── Windows/
│   │       ├── NativeMethods.cs       # P/Invoke signatures (SetWindowPos, SendInput, WinEvent)
│   │       ├── WindowPositionService.cs# Mouse drag thresholding & work-area clamping
│   │       ├── WindowsOverlayService.cs# WS_EX_TOOLWINDOW & HWND_TOPMOST management
│   │       ├── MonitorService.cs      # Multi-monitor discovery & coordinate clamping
│   │       ├── SystemTrayService.cs   # Windows taskbar NotifyIcon & context menu
│   │       └── GlobalHotkeyService.cs # System-wide hotkey hook (Win + Ctrl + O)
│   └── Resources/
│       └── Styles/
│           ├── Colors.xaml            # Dark charcoal, obsidian, and neon purple palette
│           └── Theme.xaml             # Typography, effects, and button styles
├── Orbit.Tests/
│   ├── CoordinateAndClampingTests.cs  # Clamping & multi-monitor tests
│   ├── SettingsValidationTests.cs     # Settings & invalid coordinate tests
│   ├── LifecycleStateTests.cs         # State machine & transition tests
│   ├── AiSqlitePersistenceTests.cs    # SQLite isolation & origin namespace tests
│   ├── AntigravityAcpTests.cs         # ACP protocol, parsing & auto-approval tests
│   ├── TrackpadInputTests.cs          # Win32 SendInput trackpad tests
│   └── MobileIntegrationTests.cs      # Mobile LAN server, pairing & file transfer tests
└── README.md
```

---

## 👁️ Visual Identity & Mascot Animations

- **Geometry**: Obsidian rounded pill (`#13131A`) framed by a subtle glowing purple neon border (`#7C3AED`) and soft outer shadow.
- **Organic Blinking**: Natural cubic spline keyframe animation (`1.0` -> `0.06` -> `1.0` scale) with randomized interval variation and organic double-blinks.
- **Saccadic Glance Tracking**: Pupils smoothly shift within the sclera every few seconds using quadratic ease transitions.
- **Specular Highlights**: Crisp white catchlights give life and curiosity to the eyes.
- **Idle Breathing Glow**: A subtle drop shadow breathing pulse between `0.35` and `0.65` opacity.

---

## 🔄 Interaction & State Machine

```mermaid
stateDiagram-v2
    [*] --> Collapsed: Launch at Top-Center
    Collapsed --> Dragging: Mouse Move > DragThreshold
    Dragging --> Collapsed: Mouse Up (Saves Valid Position)
    Collapsed --> Expanded: Click without Drag
    Expanded --> Collapsed: Lost Focus (Deactivated)
    Expanded --> Collapsed: Click Center / Toggle Hotkey
    Collapsed --> Hidden: Hide to Tray
    Expanded --> Hidden: Hide to Tray
    Hidden --> Collapsed: Tray Click / Secondary Launch / Hotkey
```

1. **State A: Collapsed**
   - Compact eyes-only pill (`140 x 56`).
   - Top-centre of the primary monitor on first launch.
   - Always-on-top, draggable, clickable.
2. **State B: Expanded**
   - Expands to island card (`320 x 220`).
   - Displays the expressive mascot eyes at the top, followed by the futuristic **ORBIT v2.0** label, status indicator, and quick action controls.
   - Automatically collapses smoothly back to the collapsed pill when focus is lost.
   - Preserves window coordinates without hiding the process.

---

## 🪟 Windows Native Integration & Reliability

- **No Alt-Tab / Taskbar Clutter**: Sets `WS_EX_TOOLWINDOW` while ensuring mouse hit testing and activation remain completely responsive.
- **No WS_EX_TRANSPARENT**: Fully interactive surface.
- **Boundary Clamping**: Constrains dragging and placement to the monitor's visible work area (accounting for Windows taskbars on any display edge and negative multi-monitor coordinates).
- **Single-Instance IPC**: Launching a secondary instance signals the active instance over named pipes (`Orbit_DesktopCompanion_IPC_Pipe_v2`) to restore and focus the companion.
- **System Tray**: Left-click restores companion; right-click opens quick menu (*Show*, *Hide*, *Reset Position*, *Exit*).
- **Global Hotkey**: Press <kbd>Win</kbd> + <kbd>Ctrl</kbd> + <kbd>O</kbd> anywhere in Windows to toggle ORBIT.

---

## 🚀 Building and Running

### Prerequisites
- Windows 10 / 11 (x64)
- .NET 10 SDK (`10.0.403` or later)

### Build Solution
```powershell
dotnet build ORBIT-WPF\Orbit.sln
```

### Run Automated Tests
```powershell
dotnet test ORBIT-WPF\Orbit.sln
```

### Run ORBIT
```powershell
dotnet run --project ORBIT-WPF\Orbit\Orbit.csproj
```

### Log File Location
Logs are continuously appended in:
```
%LOCALAPPDATA%\ORBIT\logs\orbit_YYYYMMDD.log
```
Settings are persisted in:
```
%LOCALAPPDATA%\ORBIT\settings.json
```
Transferred files from mobile:
```
%LOCALAPPDATA%\Orbit\Transfers\
```
