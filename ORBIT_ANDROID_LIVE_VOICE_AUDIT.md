# ORBIT — Android Live Voice Transcription & Windows Agent Integration
## Comprehensive Architecture, Feasibility, Security and Implementation Audit

**Date:** December 17, 2026  
**Scope:** Read-only technical audit across `ORBIT-WPF` (Windows), `OrbitMobile` (Android), and `opensky-orbit` (Computer-Use Backend)  
**Target Feature:** ORBIT Live Voice — Android Microphone Companion (LAN-only)  
**Primary Test Device:** OPPO Find N3 Flip (Android 17 / API 37, ColorOS)

---

## 1. Executive Summary

**Verdict: FEASIBLE (High Confidence — 8.5/10)** with critical architectural corrections to initial assumptions.

We can build a reliable, manually controlled, continuous Android microphone and live transcription companion that communicates with ORBIT Windows over the existing LAN link, with Windows retaining all AI reasoning (via **Antigravity CLI / ACP**, avoiding local Qwen) and OpenSky-derived primitives handling computer-use execution.

However, inspecting the actual repositories revealed **four major discrepancies** between the project brief and the verified codebase:

1. **No Kestrel / No WebSocket Server:** `[Verified Existing Implementation]` Neither `OrbitConnectivityEngine` nor `KestrelOrbitServer` exists. Windows `ORBIT-WPF` runs a custom raw `TcpListener` HTTP/1.1 + Server-Sent Events (SSE) server (`MobileLanServer.cs` on port `8765`, UDP discovery `8766`, RemotePC binary TCP `8769`, plus Firebase RTDB relay). Android `OrbitMobile` uses `HttpURLConnection`, `ServerSocket` (`8768`), `Socket` (`8769`), and `DatagramSocket`—with **no WebSocket client dependency**.
2. **Android `targetSdk` is 36, not 37:** `[Verified Existing Implementation]` `OrbitMobile/app/build.gradle.kts` sets `compileSdk` 37, `minSdk = 26`, and `targetSdk = 36`.
3. **Antigravity CLI Is Already Integrated in ORBIT Windows (Not in OpenSky):** `[Verified Existing Implementation]` `ORBIT-WPF` already implements `AntigravityAcpBackendProvider` (`agy.exe acp --stdio` via JSON-RPC), whereas `opensky-orbit` has **zero** Antigravity CLI support and defaults to `qwen3-vl:2b-instruct` for local vision. ORBIT Windows should remain the AI brain using `AntigravityAcpBackendProvider`, using OpenSky's headless Win32/UIA/Guard primitives only for computer-use execution.
4. **Plaintext Transcript Logging Leak:** `[Verified Existing Implementation]` `ORBIT-WPF` currently logs full voice transcripts in plaintext at `Info` level to `%LOCALAPPDATA%\ORBIT\logs\orbit_yyyyMMdd.log` across four files. This must be redacted before shipping live mobile voice.

---

## 2. Current Android Voice Architecture (`OrbitMobile`)

`[Verified Existing Implementation]`
* **Repository:** `C:\Users\KIIT\AndroidStudioProjects\OrbitMobile`
* **Build Config (`app/build.gradle.kts:8-16, 43-74`):** Namespace `com.pratyush.orbitmobile`, `compileSdk` 37, `minSdk = 26`, `targetSdk = 36`, Kotlin `2.2.10`, Compose BOM `2026.02.01`.
* **Voice / Audio Code:** **None.** There is no `SpeechRecognizer`, `AudioRecord`, `MediaRecorder`, or `RECORD_AUDIO` permission in `AndroidManifest.xml:5-21`.
* **Existing "Microphone" References:** All `Microphone` symbols (`MicrophoneControlStatus` in `domain/model/ControlModels.kt:34,64`, `RemoteDataSource.toggleMicrophone` at `RemoteDataSource.kt:127,1044-1094`, `MicrophoneCard.kt:40-96`) solely control the **Windows PC's microphone mute state**.
* **UI Entry Points:** `AiChatScreen.kt` and `AiComposer.kt:45-155` expose only an `OutlinedTextField` and a `Send`/`Stop` button. `HomeScreen.kt:68-341` uses a 2-column `LazyVerticalGrid` of tonal feature cards.
* **Background Services (`AndroidManifest.xml:47-55`):**
  * `OrbitBackgroundService` (`services/OrbitBackgroundService.kt:53-848`): `foregroundServiceType="connectedDevice"`, `25000ms` telemetry loop, `AlarmManager` wakeups, temporary `PARTIAL_WAKE_LOCK` + `WIFI_MODE_FULL_HIGH_PERF`.
  * `RemoteFileTransferService` (`services/RemoteFileTransferService.kt:33-312`): `foregroundServiceType="dataSync"`.

---

## 3. Current Windows Voice Architecture (`ORBIT-WPF`)

`[Verified Existing Implementation]`
* **Repository:** `C:\Users\KIIT\OneDrive\Desktop\Orbit 2\ORBIT-WPF` (`net10.0-windows10.0.19041.0`, `LangVersion=14.0`, `x64`).
* **Local PC Audio Capture (`Orbit\Services\Voice\WasapiAudioCaptureService.cs:15-100+`):** Native Win32 Core Audio COM (`IMMDeviceEnumerator`, `IAudioClient`, `IAudioCaptureClient`), resampled to 16 kHz mono PCM16 in RAM, emitting `AudioLevelUpdated` and `AudioSamplesCaptured`.
* **Active STT (`Orbit\Services\Voice\SherpaOnnxTranscriptionService.cs:17-120, 360-425`):** `org.k2fsa.sherpa.onnx` (`2.0.1`) `OnlineRecognizer` (`zipformer` + `bpe`) on CPU with built-in endpointing (`Rule1MinTrailingSilence=4.5f`, `Rule2MinTrailingSilence=1.2f`, `Rule3MinUtteranceLength=15.0f`).
* **Legacy STT:** `WhisperTranscriptionService.cs` (`Whisper.net` `1.9.1`) exists but is **not** registered in `OrbitApplication.cs:87-90`.
* **Voice Session Manager (`Orbit\Services\Voice\VoiceSessionManager.cs:11-250`):** Coordinates `IAudioCaptureService`, `VoiceActivityDetector` (200 ms calibration, 4.5 s initial silence, 1.8–2.4 s trailing silence, 15 s max), and `ISherpaTranscriptionService`. States (`VoiceSessionState.cs`): `Idle`, `Listening`, `Completed`, `Processing`, `Cancelled`, `Error`.
* **UI Wiring (`Orbit\MainWindow.xaml.cs:447-450, 3264-3350`):** Subscribes to `AudioLevelUpdated`, `StateChanged`, `UtteranceCompleted`, and `TranscriptionReceived`. `PartialTranscriptionReceived` is **not wired** to the UI. `OnVoiceTranscriptionReceived` routes finalized text directly to `_aiAssistantService.ProcessVoiceTranscriptionAsync(text)`.
* **TTS:** None exists.

---

## 4. Existing Connectivity Architecture & Reusable Components

### Verified Existing Implementation
Both platforms implement a **dual-transport Connectivity V2** architecture (LAN HTTP/TCP + Firebase RTDB fallback), **without** Kestrel or WebSockets:

| Layer | Windows (`ORBIT-WPF`) | Android (`OrbitMobile`) |
| :--- | :--- | :--- |
| **LAN HTTP Server/Client** | `MobileLanServer.cs` (`TcpListener` on `:8765`, fallback `:8766`) | `DefaultRemoteDataSource` (`HttpURLConnection` -> `:8765`) + `AndroidLanReceiver` (`ServerSocket` on `:8768`) |
| **Real-Time Push** | Server-Sent Events (SSE) on `/api/mobile/controls/events` & `/api/mobile/ai/events` (`MobileLanServer.cs:64-195`) | `HttpURLConnection` SSE reader (`readTimeout = 0`, `RemoteDataSource.kt:1398-1532`) + `LanAiTransport.kt` |
| **Discovery** | UDP responder on `:8766` (`ORBIT_DISCOVERY_PROBE` -> `ORBIT_DISCOVERY_RESP\|...`) | UDP broadcast probe to `255.255.255.255:8766` (`ConnectionRepositoryImpl.kt:999-1031`). No BLE/NSD. |
| **Pairing & Auth** | 2-min QR (`MobilePairingQrPayload`), 64-hex `authToken` in `_authTokens` + `IPairedDeviceRepository` | `ConnectionRepositoryImpl.pairWithQr` -> `POST /api/mobile/pair`, `Authorization: Bearer <token>` / `X-Orbit-Token` |
| **Binary TCP Stream** | RemotePC stream (`:8769`) | `RemotePcStreamClient.kt` + `RemotePcInputClient.kt` (`Socket` on `:8769`) |
| **Remote Relay** | `Services\Mobile\Firebase\` + `RemoteCommandCrypto.cs` (HMAC-SHA256) | `FirebasePresenceManager.kt` + `FirebaseRemoteClient.kt` (RTDB `asia-southeast1`, Keystore AES/GCM `RemoteLinkStore`) |

### Transport Recommendation for Live Voice
`[Proposed Architecture]`  
Because `MobileLanServer` is a raw `TcpListener` and `OrbitMobile` has no WebSocket library:
* **Option A (Zero-Dependency, Recommended for Phase 1):** Add a lightweight **RFC 6455 WebSocket upgrade** handler to `MobileLanServer.cs` (around 120 lines of C# using `System.Net.WebSockets.WebSocket.CreateFromStream`) OR use a **persistent raw TCP JSON-line socket** (mirroring `RemotePcInputClient.kt` on `:8770` authenticated with `authToken`), OR **HTTP Keep-Alive `POST /api/mobile/voice/events`** for discrete partial/final frames.
* **Why WebSocket (`WebSocket.CreateFromStream` on Windows + OkHttp `WebSocket` or minimal RFC 6455 client on Android) is best long-term:** Full-duplex, sub-10ms frame overhead, native ping/pong heartbeat, and bi-directional Windows->Android state sync (e.g., Windows cancelling/pausing a session).
* **LAN-Only Enforcement:** Live voice endpoints must **never** be routed through `FirebaseRemoteClient` / RTDB. `RoutingAiTransport` must explicitly reject voice streaming when `EffectiveConnectionState != ConnectedLan`.

---

## 5. Android `SpeechRecognizer` API Feasibility

`[Verified Android/API Behavior]`
* **Core APIs:** `android.speech.SpeechRecognizer`, `SpeechRecognizer.createSpeechRecognizer(context)`, `SpeechRecognizer.createOnDeviceSpeechRecognizer(context)` (API 31+), `RecognitionListener`, `RecognizerIntent`, `checkRecognitionSupport()` & `triggerModelDownload()` (API 33+).
* **Partial Results:** Supported via `RecognizerIntent.EXTRA_PARTIAL_RESULTS = true`, delivered in `RecognitionListener.onPartialResults(Bundle)` under `SpeechRecognizer.RESULTS_RECOGNITION`.
* **Segmented Continuous Mode (API 33+):** `RecognizerIntent.EXTRA_SEGMENTED_SESSION` paired with `onSegmentResults(Bundle)` and `onEndOfSegmentedSession()` allows on-device engines to emit incremental finalized segments without tearing down the session after every pause.
* **Main-Thread Requirement:** `SpeechRecognizer` methods (`startListening`, `stopListening`, `cancel`, `destroy`) **must** be called on the Android main (UI) thread.

**Feasibility Conclusion:** `SpeechRecognizer` is **feasible** for continuous live transcription, **provided** it is wrapped in a lifecycle-aware **Restarting Session Controller** (see Section 6). It is **not** a fire-and-forget infinite stream.

---

## 6. Continuous Recognition Limitations & Workaround Strategy

`[Verified Android/API Behavior]`
`SpeechRecognizer` does **not** guarantee an indefinitely running session:
1. **Automatic Termination:** Standard `createSpeechRecognizer` terminates on `onResults()` after a single utterance or on `onError(ERROR_SPEECH_TIMEOUT / ERROR_NO_MATCH)` during silence. Even `EXTRA_SEGMENTED_SESSION` depends on the OEM/Google recognizer implementation and may still end on prolonged silence or internal buffer limits (typically ~60s per segment/session in Google Speech Services).
2. **Silence & Continuous Speech:** `EXTRA_SPEECH_INPUT_COMPLETE_SILENCE_LENGTH_MILLIS` and `EXTRA_SPEECH_INPUT_POSSIBLY_COMPLETE_SILENCE_LENGTH_MILLIS` are **hints**; Google's recognizer often ignores aggressive values below ~1.5s or caps maximums.
3. **Restart Gap & Word Clipping:** Between `onResults()`/`onError()` and the next `startListening()`, there is a **150–400 ms dead window** where audio can be clipped, and calling `startListening()` too fast triggers `ERROR_RECOGNIZER_BUSY` (code 8).

### Workaround Strategy: Transparent Chained Session Manager
`[Proposed Architecture]`
* **Seamless Transcript Accumulation:** Maintain an append-only `committedSegments: List<String>` + mutable `currentPartial: String`. On `onResults` or `onSegmentResults`, append to `committedSegments` and clear `currentPartial`.
* **Controlled Auto-Restart:** On `onResults`, `onEndOfSegmentedSession`, `ERROR_NO_MATCH` (7), or `ERROR_SPEECH_TIMEOUT` (6), transition to `RESTARTING_RECOGNIZER`, wait a **150 ms–250 ms** cooldown (with exponential backoff on `ERROR_RECOGNIZER_BUSY`), and invoke `startListening()` if `userRequestedStop == false`.
* **Deduplication:** Track `segmentIndex` monotonically; ignore duplicate `onResults` callbacks (a known Android bug on some devices where `onResults` fires twice).
* **Error Circuit Breaker:** Do **not** infinite-retry on `ERROR_INSUFFICIENT_PERMISSIONS` (9), `ERROR_AUDIO` (3), or `ERROR_CLIENT` (5) after >3 consecutive failures—transition to `ERROR` and surface a clear UI prompt.

---

## 7. On-Device vs Cloud Recognition Comparison

| Dimension | System `createSpeechRecognizer()` | `createOnDeviceSpeechRecognizer()` (API 31+) |
| :--- | :--- | :--- |
| **Network Traffic** | **May stream raw audio to Google/OEM cloud servers** | **Zero network traffic** (100% local after model download) |
| **LAN-Only Privacy** | **Violates strict offline/local audio privacy** if cloud-backed | **Preserves local audio privacy** (only text leaves phone over LAN) |
| **Availability Check** | `SpeechRecognizer.isRecognitionAvailable(ctx)` | `SpeechRecognizer.isOnDeviceRecognitionAvailable(ctx)` + `checkRecognitionSupport()` |
| **Model Download** | N/A (cloud) | Required per locale via `triggerModelDownload(intent)` |
| **Indian English (`en-IN`)** | High accuracy, handles code-switching better | Good for `en-IN` if `en-IN` pack is installed; **weak on Hinglish/mixed-script code-switching** |
| **Latency** | 200–500 ms (network dependent) | 100–250 ms (consistent, local) |

`[Verified Android/API Behavior]`  
**Critical Privacy Distinction:** ORBIT's **LAN-only** requirement applies to Android <-> Windows transport. Using `createSpeechRecognizer()` does **not** mean speech recognition is offline—Google's default `RecognitionService` transmits microphone audio to Google servers unless on-device mode is explicitly enforced.

**Language & Code-Switching (`en-IN`):**
* Configure `EXTRA_LANGUAGE = "en-IN"` (with user toggle for `en-US` / `hi-IN`).
* Pure `en-IN` works well on both Google cloud and on-device packs. However, **mid-sentence Hinglish code-switching** (Hindi + English in one utterance) degrades significantly on on-device `en-IN` models; cloud `SpeechRecognizer` handles it better at the cost of sending audio to Google.

---

## 8. OPPO Find N3 Flip (Android 17 / API 37, ColorOS) Compatibility Assessment

`[Verified Android/API Behavior]`
* **OS & API Level:** Android 17 (API 37) enforces strict **While-In-Use (WIU)** capability rules: background-started services cannot access `microphone` or audio focus unless initiated from a visible Activity or explicit user notification action.
* **ColorOS Aggressive Background Killer (`com.oplus.athena`):** ColorOS routinely kills background processes and strips wake locks/audio streams even when a standard Android Foreground Service is running.
* **Required Device Mitigations for Reliable 15–60 Min Sessions:**
  1. Start the `microphone` foreground service **only** from a visible `OrbitMobile` Activity button tap (never from a background worker or boot receiver).
  2. Prompt/guide the user on OPPO devices to enable:
     * *Settings -> Apps -> OrbitMobile -> Battery usage -> Allow background activity*
     * *Settings -> Battery -> More battery settings -> Optimize battery use -> Don't optimize*
     * *Auto-launch* enabled + *Lock* app in Recent Tasks.
  3. **Foldable / Cover Screen:** `MainActivity` already declares `configChanges="orientation|screenSize|screenLayout|smallestScreenSize"` (`AndroidManifest.xml:37`), which prevents Activity destruction when folding/unfolding the N3 Flip. Keep `SpeechRecognizer` inside a **Foreground Service** (not an Activity/ViewModel) so folding the phone never interrupts recognition.

---

## 9. Android Foreground Service & Permission Analysis

`[Verified Android/API Behavior]`
* **Runtime Permission:** `android.permission.RECORD_AUDIO` must be requested at runtime before starting the service.
* **Manifest Permissions (`AndroidManifest.xml` additions needed in future implementation):**
  * `<uses-permission android:name="android.permission.RECORD_AUDIO" />`
  * `<uses-permission android:name="android.permission.FOREGROUND_SERVICE_MICROPHONE" />`
* **Service Declaration:** Either add `microphone` to a dedicated `VoiceSessionService` (`android:foregroundServiceType="microphone"`) or combine `connectedDevice|microphone` only when a voice session is active (note: Android 14+ validates `RECORD_AUDIO` at `startForeground()` time if `microphone` type is declared, so a **dedicated `VoiceSessionService`** is cleaner and avoids requiring `RECORD_AUDIO` for general `OrbitBackgroundService` telemetry!).
* **Android 14–17 Rules:**
  * Calling `startForeground()` with `microphone` type without `RECORD_AUDIO` granted throws `SecurityException`.
  * Starting it from the background throws `ForegroundServiceStartNotAllowedException`.
  * Android 12+ displays the green **microphone privacy indicator** in the status bar whenever `SpeechRecognizer` holds the mic.
  * Persistent notification with an explicit **"Stop Listening"** action is mandatory.

---

## 10. Proposed End-to-End Architecture

`[Proposed Architecture]`

```mermaid
sequenceDiagram
    autonumber
    actor User
    participant AndroidUI as OrbitMobile UI (Compose)
    participant VoiceSvc as VoiceSessionService (FGS: microphone)
    participant STT as Android SpeechRecognizer (On-Device/System)
    participant LAN as LAN Transport (WebSocket / TCP :8770)
    participant WinServer as MobileLanServer (Windows)
    participant Mascot as EyeMascot + VoiceModePanel
    participant AI as AiAssistantService (Antigravity ACP / agy.exe)
    participant Exec as Computer-Use Backend (OpenSky Primitives)

    User->>AndroidUI: Tap "Live Voice" Mic Button
    AndroidUI->>AndroidUI: Check RECORD_AUDIO & ConnectedLan
    AndroidUI->>VoiceSvc: startForegroundService(START_VOICE)
    VoiceSvc->>LAN: voice.session.start (sessionId, seq=1)
    LAN->>WinServer: Authenticated LAN Frame
    WinServer->>Mascot: Transition to Listening State
    VoiceSvc->>STT: startListening(EXTRA_PARTIAL_RESULTS)

    loop Continuous Session (Auto-restart on segment end)
        STT-->>VoiceSvc: onPartialResults(text)
        VoiceSvc->>LAN: voice.transcript.partial (seq++, text)
        LAN->>WinServer: Forward partial
        WinServer->>Mascot: Update live transcript preview (NO AI call)

        STT-->>VoiceSvc: onResults / onSegmentResults(finalText)
        VoiceSvc->>LAN: voice.transcript.final (seq++, segmentId, finalText)
        LAN->>WinServer: Enqueue finalized utterance
        WinServer->>AI: Submit finalized utterance (Option C Hybrid)
        AI->>Exec: Execute desktop actions (if approved)
        Exec-->>AI: Action result
        AI-->>Mascot: Working -> Completed (#10B981)
    end

    User->>AndroidUI: Tap Stop (or Notification "Stop")
    VoiceSvc->>STT: stopListening() + destroy()
    VoiceSvc->>LAN: voice.session.stop (sessionId, seq++)
    VoiceSvc->>VoiceSvc: stopForeground() & stopSelf()
    WinServer->>Mascot: Return to Idle (#A855F7)
```

---

## 11. Voice Session State Machine

`[Proposed Architecture]`  
Android and Windows maintain synchronized, independent state machines keyed by `sessionId` (UUIDv4) and monotonic `seq` (uint64):

```mermaid
stateDiagram-v2
    [*] --> IDLE
    IDLE --> CONNECTING: User taps Mic
    CONNECTING --> STARTING: LAN verified + FGS started
    CONNECTING --> ERROR: Not on LAN / Auth failed
    STARTING --> LISTENING: onReadyForSpeech()
    LISTENING --> PARTIAL_RESULT: onPartialResults()
    PARTIAL_RESULT --> PARTIAL_RESULT: More partials
    PARTIAL_RESULT --> FINAL_RESULT: onResults() / onSegmentResults()
    LISTENING --> FINAL_RESULT: onResults()
    FINAL_RESULT --> RESTARTING_RECOGNIZER: Session active (!userStop)
    RESTARTING_RECOGNIZER --> LISTENING: 150-250ms cooldown + startListening()
    LISTENING --> INTERRUPTED: Audio focus lost / Phone call / LAN drop
    INTERRUPTED --> RESTARTING_RECOGNIZER: Focus regained / LAN restored
    LISTENING --> STOPPING: User taps Stop
    PARTIAL_RESULT --> STOPPING: User taps Stop
    RESTARTING_RECOGNIZER --> STOPPING: User taps Stop
    INTERRUPTED --> STOPPING: User taps Stop / Timeout
    STOPPING --> STOPPED: Recognizer destroyed + Stop sent
    STOPPED --> IDLE: UI reset
    ERROR --> IDLE: User dismisses
```

**Invariants:**
1. **Single Active Session:** Windows `MobileLanServer` enforces at most one active `voiceSessionId` per paired `clientDeviceId` (starting a new one supersedes/closes any orphaned prior session).
2. **Orphan Prevention:** Windows runs a 15s heartbeat/inactivity watchdog; if Android disconnects abruptly without `voice.session.stop`, Windows transitions to `STOPPED` -> `IDLE` and discards incomplete partials.

---

## 12. Proposed LAN Transport Event Schema

`[Proposed Architecture]`  
Aligning with `OrbitMobile` and `ORBIT-WPF` JSON conventions (camelCase JSON payloads over authenticated LAN WebSocket or TCP `:8770`, with `Authorization: Bearer <authToken>`):

```json
{
  "v": 1,
  "type": "voice.transcript.partial",
  "sessionId": "7f3c9a12-4b1e-4d8a-9c21-1a2b3c4d5e6f",
  "seq": 42,
  "segmentId": 3,
  "timestampMs": 1797477360123,
  "isFinal": false,
  "language": "en-IN",
  "engine": "android-ondevice",
  "text": "open chrome and search for"
}
```

**Event Types:**
* `voice.session.start` (includes `engine`, `language`, `deviceModel`)
* `voice.transcript.partial` (`isFinal: false`, `segmentId`, `text`)
* `voice.transcript.final` (`isFinal: true`, `segmentId`, `text`)
* `voice.session.status` (`state`: `LISTENING | INTERRUPTED | RESTARTING | ERROR`, `reason`)
* `voice.session.stop` (`reason`: `user_stop | permission_revoked | audio_focus_lost | lan_lost`, `discardPendingPartial: true|false`)
* **Windows -> Android ACK/Control:** `voice.ack` (`lastSeq`), `voice.control` (`action`: `stop | pause | resume`).

**Ordering, Dedup & Security:**
* Windows drops any frame where `seq <= lastProcessedSeq` for that `sessionId` (duplicate prevention).
* Replay protection: `sessionId` + monotonic `seq` + authenticated bearer token bound to LAN-only interface.
* **No raw audio** is ever transmitted.

---

## 13. Windows AI Pipeline Integration Design & Antigravity CLI vs Qwen Investigation

### Current State (`Verified Existing Implementation`)
In `ORBIT-WPF/Orbit/Services/Ai/AiAssistantService.cs`:
* `OllamaBackendProvider` (`qwen2.5:3b`) is currently the **default** active backend (`OrbitApplication.cs:118-126`).
* `AntigravityAcpBackendProvider` (`agy.exe acp --stdio`) is **already implemented** (`AntigravityAcpBackendProvider.cs:21-25`, `AcpProcessManager.cs:16-88`).
* When `!isAntigravity` (Qwen), `AiAssistantService` runs `CommandParser` + `CommandExecutionService` + ```filesystem``` JSON blocks.
* When `isAntigravity`, `AiAssistantService` **bypasses `CommandParser`** and streams directly through `agy.exe acp --stdio`, emitting `ToolActivityUpdated`, `WorkingStateChanged`, and `PermissionRequested` / `MobilePermissionRequested`.

### Antigravity CLI vs Qwen Assessment
Since you primarily want **Antigravity CLI (`agy`)** and do not trust Qwen:
1. **Do NOT use Qwen (`qwen2.5:3b` or OpenSky's `qwen3-vl:2b-instruct`)** for reasoning or planning. Route mobile live voice sessions explicitly with `preferredBackendId = "antigravity-acp"` to `AiAssistantService.ProcessVoiceTranscriptionAsync(...)`.
2. **Watch out for the `CommandParser` bypass:** Because `AntigravityAcpBackendProvider` bypasses `CommandParser`, simple deterministic commands (e.g., "mute volume", "take screenshot") will go to `agy.exe` instead of `CommandExecutionService` unless you optionally run `CommandParser` as a fast pre-filter (confidence `>= 0.85f`) before `agy.exe`, or expose ORBIT's system controls as MCP tools to `agy.exe`.

### Submission Policy Comparison
* **Option A (Every final sentence -> AI):** Dangerous for continuous dictation; mid-thought pauses trigger premature actions.
* **Option B (Buffer everything until Stop):** Feels laggy; defeats "live" assistant interaction.
* **Option C (Hybrid — Recommended):** `[Proposed Architecture]`
  1. Windows displays `voice.transcript.partial` in the UI immediately (zero AI calls).
  2. Windows buffers `voice.transcript.final` segments into an active utterance window.
  3. **Utterance Gate:** Submit to `AntigravityAcpBackendProvider` only when: (a) a finalized segment ends with terminal intent / pause > 1.8s **and** no AI turn is currently running, OR (b) the user says an explicit trigger/pause, OR (c) the user taps "Send/Stop".
  4. **Concurrency Lock:** While `AntigravityAcpBackendProvider` is `Working`, new finalized transcripts are **queued** (never triggering overlapping `agy` turns).

---

## 14. OpenSky Architecture Reuse Assessment

`[Verified Existing Implementation]` (`C:\Users\KIIT\OneDrive\Desktop\opensky-orbit`)  
OpenSky-Orbit is a Node.js (`>=22.13`) + Electron (`^45.7`) app with a headless CLI (`app/headless/cli.js`). It has **no** HTTP server and **no** Antigravity CLI support.

**What to Reuse (Concepts & Modules, NOT the Electron App or Qwen):**
1. **Direct Win32 Input (`app/native.js:109-156`):** `koffi` FFI bindings to `user32.dll` (`SetCursorPos`, `mouse_event`, `SendInput` with `VK_PACKET` Unicode typing). In C# ORBIT, this maps cleanly to P/Invoke `SendInput` / `SetCursorPos`.
2. **Physical Takeover Guard (`app/input-guard.js:12-71`):** Polling `GetAsyncKeyState` + cursor delta (`movedDuringAction`) to immediately abort automation if the human touches the mouse or keyboard.
3. **Out-of-Process Windows UIA (`app/controls/windows.js:9-160`):** Bounded `TreeWalker.ControlViewWalker` (512 nodes, 600ms cap, SHA-256 `RuntimeId` hashing) in a separate worker process so COM/UIA never freezes ORBIT's WPF UI thread.
4. **Action Validation & Safety Gate (`app/commands.js:286-330`, `app/controls/guard.js:23-28`):** Upfront batch validation (`0–1000` normalized coordinates) and `needsReview(step)` classification wired into ORBIT's existing `PermissionRequested` / `MobilePermissionRequested` UI.
5. **Integration Path:** Expose OpenSky's `headless` runner (`app/headless/runner.js`)—or a C# port of its Win32/UIA primitives—as an **MCP server or local tool** callable by `AntigravityAcpBackendProvider` (`agy.exe`), keeping ORBIT Windows as the sole UX owner.

---

## 15. Mascot & UI Integration Plan

`[Verified Existing Implementation + Proposed Architecture]`
* **Preserving ORBIT's 4+1 Status Colors (`EyeMascot.xaml.cs:75-89`):**
  * **Idle:** `#A855F7` (Vibrant Purple)
  * **Working / Listening:** `#C084FC` (Light Purple — pulse/breathing animation for active mic)
  * **Completed:** `#10B981` (Emerald Green)
  * **Attention / Error:** `#EF4444` (Red — mic permission denied, LAN lost, recognizer error)
  * *(Eyes remain `#FFFFFF`)*
* **Mascot Integration:** Do **not** build a parallel animation system. Add a `Listening` visual mode to `EyeMascot.xaml.cs` (e.g., pulsing `#C084FC` glow + subtle mic glyph overlay or pupil pulse reacting to `voice.transcript.partial` arrival) and reuse `MainWindow.EnterVoiceMode` / `VoiceModePanel` (`MainWindow.xaml:438-527`).
* **Transcript Display:** Uncollapse/repurpose `VoiceResultText` (`MainWindow.xaml:526`) inside `VoiceModePanel` to show the live evolving partial transcript (dimmed/italic) and finalized segments (solid white), keeping `AiResponseBubble` for Antigravity CLI's response.
* **Android UI (`OrbitMobile`):** Add a dedicated **Live Voice** sheet/screen (reachable from `HomeScreen` card + `AiComposer` mic icon) showing: Connection badge (`ConnectedLan` only), State pill (`Connecting / Listening / Processing / Reconnecting / Interrupted / Stopped / Error`), live scrolling transcript (finalized vs partial), and a prominent red **Stop** button (`0xFFEF4444`).

---

## 16. Privacy & Security Analysis

1. **Transcript Log Leak (Critical Finding):** `[Verified Existing Implementation]` `ORBIT-WPF` currently logs full spoken transcripts in plaintext to `%LOCALAPPDATA%\ORBIT\logs\orbit_yyyyMMdd.log` in:
   * `SherpaOnnxTranscriptionService.cs:386-388`
   * `VoiceSessionManager.cs:227`
   * `MainWindow.xaml.cs:3292, 3317, 3332, 3342`
   * `AiAssistantService.cs:387`
   * **Action Required:** Redact or gate transcript logging behind a debug-only flag (`#if DEBUG` / `RedactSensitiveText`) before adding mobile voice.
2. **LAN-Only Transport vs Cloud STT:** Never claim "100% offline privacy" unless `createOnDeviceSpeechRecognizer()` is active and verified. Display a clear badge in OrbitMobile: *"On-Device STT (Offline)"* vs *"System STT (May use cloud)"*.
3. **Authentication & Transport:** Reuse `authToken` (`Authorization: Bearer <token>`) and constant-time comparison (`MessageDigest.isEqual`). Reject voice connections if `authToken` is missing or if originating outside the paired LAN subnet.
4. **Mic Hardware Discipline:** `VoiceSessionService` must release `SpeechRecognizer` (`destroy()`) immediately on `STOP`, `onTaskRemoved`, or LAN disconnect timeout so the Android green mic dot disappears immediately.
5. **Ephemeral Buffers:** Keep partial transcripts in memory only; persist finalized turns only in `SqliteAiConversationRepository` when submitted to `AiAssistantService`.

---

## 17. Performance & Battery Estimates

`[Estimated / Analytical]`
* **Partial Transcript Latency:** On-device `SpeechRecognizer`: ~120–250 ms; LAN WebSocket/TCP transmission: <5–15 ms; Windows WPF UI render: <16 ms. **Total E2E partial latency: ~150–300 ms.**
* **Final Transcript Latency:** ~200–450 ms after end-of-speech pause.
* **Recognition Restart Gap:** ~150–300 ms between chained `SpeechRecognizer` sessions.
* **CPU & Battery (Android, 15 / 30 / 60 min):**
  * Using Android's system/on-device `SpeechRecognizer` (hardware DSP + NPU/optimized Google Speech Service) typically draws ~3–6% battery per 30 minutes (screen off) or ~8–12% per 60 minutes, with ~30–60 MB RAM overhead in `OrbitMobile`.
  * **60-minute continuous session:** Feasible on OPPO Find N3 Flip **only** if ColorOS battery optimization is disabled ("Don't optimize") and the app is locked in Recents; otherwise ColorOS `com.oplus.athena` may kill it around 10–15 minutes of screen-off time.

---

## 18. Failure & Recovery Scenarios

| Scenario | Expected Behavior |
| :--- | :--- |
| **Incoming Phone Call** | `AudioManager.OnAudioFocusChangeListener` (`AUDIOFOCUS_LOSS_TRANSIENT`) -> pause `SpeechRecognizer`, transition to `INTERRUPTED`, notify Windows; auto-resume on `AUDIOFOCUS_GAIN`. |
| **Another App Takes Mic** | `SpeechRecognizer` fires `ERROR_AUDIO` / `ERROR_RECOGNIZER_BUSY` -> transition to `INTERRUPTED`, show notification/banner, do not spin-loop. |
| **Screen Lock / App Backgrounded** | `VoiceSessionService` (`foregroundServiceType="microphone"`) keeps mic alive (subject to OPPO battery whitelist). |
| **LAN Drop / Wi-Fi Switch** | Pause recognizer or buffer up to 10s of finalized segments; transition to `INTERRUPTED` / `RECONNECTING`. If Windows is unreachable >15s, stop mic cleanly to save battery. |
| **Windows App Closes / Restarts** | WebSocket/TCP closes or `POST` fails -> Android stops `SpeechRecognizer` after 15s reconnect window, transitions to `STOPPED`. |
| **User Taps Stop** | Immediate `stopListening()` + `destroy()`, send `voice.session.stop`, `stopForeground()`, Windows returns mascot to `Idle` (`#A855F7`). |

---

## 19. Alternative Transcription Engines Comparison

| Engine | APK Size Impact | Offline Privacy | Latency | Indian English (`en-IN`) | Integration Effort |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Android `createOnDeviceSpeechRecognizer()`** | **0 MB** | **100% Offline** | 120–250 ms | Good (with `en-IN` pack) | **Low** (Recommended Primary) |
| **Android `createSpeechRecognizer()` (System)** | **0 MB** | Cloud-dependent | 200–500 ms | **Best** (incl. Hinglish) | **Low** (Recommended Fallback) |
| **Sherpa-ONNX (Zipformer INT8)** | **+70–170 MB** | 100% Offline | 80–200 ms | Moderate (needs fine-tuned model) | High (JNI + AudioRecord + VAD) |
| **Whisper (whisper.cpp / Whisper.net)** | **+75–250 MB** | 100% Offline | 500–2000+ ms (non-streaming) | Good (larger models) | High (high CPU/battery on phone) |

**Recommendation:** Use **Android `SpeechRecognizer`** (`createOnDeviceSpeechRecognizer` primary when `isOnDeviceRecognitionAvailable` is true, with user-selectable fallback to `createSpeechRecognizer`). Avoid bundling Sherpa-ONNX or Whisper in `OrbitMobile` unless a future requirement demands zero-gap `AudioRecord` streaming without `SpeechRecognizer` restarts.

---

## 20. Recommended Phased Implementation Plan

1. **Phase 0 — Security & Prep (Windows + Android):**
   * Redact plaintext transcript logging in `ORBIT-WPF`.
   * Set `AntigravityAcpBackendProvider` (`agy.exe`) as selectable/default for mobile voice.
2. **Phase 1 — Transport & Protocol:**
   * Add authenticated LAN WebSocket (or TCP `:8770`) voice channel to `MobileLanServer.cs` and `OrbitMobile`.
3. **Phase 2 — Android `VoiceSessionService` & Chained `SpeechRecognizer`:**
   * Add `RECORD_AUDIO`, `FOREGROUND_SERVICE_MICROPHONE`, `VoiceSessionService`, state machine, and OPPO battery-whitelist guidance UI.
4. **Phase 3 — Windows UI & Mascot + Antigravity Integration:**
   * Wire `Listening` state into `EyeMascot` (`#C084FC`), uncollapse `VoiceResultText` for live partials, and implement Option C Hybrid submission into `AiAssistantService` (`antigravity-acp`).
5. **Phase 4 — OpenSky Computer-Use Tooling:**
   * Expose OpenSky's Win32/UIA/Guard primitives as an MCP tool or local runner invoked by `agy.exe` with ORBIT's approval modal.

---

## 21. Testing Strategy & Acceptance Criteria

* **Unit Tests:** State machine transitions, `seq` deduplication, `CommandParser` vs `antigravity-acp` routing, Option C utterance gating.
* **Integration Tests (LAN):** Mock Android client sending `start -> 20 partials -> 3 finals -> stop` to `MobileLanServer`; verify zero AI calls on partials and exact 3 ordered submissions on finals.
* **Device Tests (OPPO Find N3 Flip, API 37):**
  1. 15-minute and 30-minute continuous listening with screen locked and folded.
  2. Incoming phone call interruption & recovery.
  3. Wi-Fi toggle off/on recovery (<15s) and clean shutdown (>15s).
  4. Verify green Android mic dot disappears <1s after tapping Stop.

---

## 22. Risks, Unresolved Questions & Technical Blockers

1. **OPPO ColorOS `com.oplus.athena`:** Unverified exact behavior of `VoiceSessionService` after 30+ minutes screen-off on Android 17 / API 37 without manual user battery whitelisting.
2. **`EXTRA_SEGMENTED_SESSION` Support on OPPO:** Must be tested on the actual OPPO Find N3 Flip to verify whether the installed Google/system `RecognitionService` honors `onSegmentResults` or falls back to standard `onResults` restarts.
3. **`agy.exe` Latency for Short Voice Commands:** `AntigravityAcpBackendProvider` spawns/communicates with `agy.exe` over JSON-RPC; measure turn latency for simple commands vs `CommandExecutionService`.
4. **No WebSocket Client in `OrbitMobile`:** Team must decide between adding a small WebSocket dependency (e.g., OkHttp) vs using a zero-dependency raw TCP JSON-line socket on `:8770` (matching `RemotePcInputClient.kt`).

---

## 23. Final Recommendation

**Can we build a reliable, manually controlled, continuous Android microphone and live transcription system that communicates with ORBIT Windows over our existing LAN connection, with Windows retaining all AI reasoning and OpenSky handling computer-use execution?**

**Yes.**

* **Feasibility Rating:** **High (8.5 / 10)**
* **Recommended Recognition Engine:** Android `SpeechRecognizer.createOnDeviceSpeechRecognizer()` (API 31+) with `EXTRA_SEGMENTED_SESSION` (API 33+) and controlled restart chaining, with user-opt-in fallback to `SpeechRecognizer.createSpeechRecognizer()` for Hinglish/code-switching.
* **Recommended Session Architecture:** Dedicated Android `VoiceSessionService` (`foregroundServiceType="microphone"`) -> Authenticated LAN-only WebSocket (or TCP `:8770`) -> Windows `MobileLanServer` -> **Option C Hybrid** (live partial UI display + finalized utterance queue) -> `AntigravityAcpBackendProvider` (`agy.exe acp --stdio`) -> OpenSky-derived Win32/UIA/Guard computer-use tools.
* **Expected Limitations:** 150–300 ms restart gaps when `SpeechRecognizer` cycles segments; OPPO ColorOS battery whitelist required for >15 min screen-off sessions; on-device `en-IN` struggles with heavy Hinglish code-switching.
* **Estimated Implementation Complexity:** **Medium** (~2–3 weeks across Android service/UI, Windows LAN endpoint/Mascot UI, log redaction, and OpenSky MCP/tool wiring).
* **Recommended First Implementation Milestone:** **Milestone 1:** Redact Windows transcript logs + implement `VoiceSessionService` on Android streaming `voice.transcript.partial` / `voice.transcript.final` over an authenticated LAN socket to `MobileLanServer`, displaying live text in `VoiceResultText` with `EyeMascot` pulsing `#C084FC` (without triggering AI yet).
