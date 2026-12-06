# 01 — System Architecture & End-to-End Pipeline

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [02 - Android Server & RTSP Loopback Activation](./02-android-server-and-rtsp-loopback.md), [05 - Session Lifecycle & Deterministic State Machine](./05-session-lifecycle-and-state-machine.md), [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md)

---

## 1. Purpose & Problem Statement

Samsung discontinued the official "Samsung DeX for PC" Windows application on recent One UI releases, leaving Wireless DeX (Miracast over Wi-Fi) as the only built-in option without a physical HDMI adapter. Wireless DeX introduces noticeable cursor latency, frame-rate jitter, and local network compression artifacts.

**ScrcpyDeX** addresses this by dividing the architecture into two complementary layers:
1. **On-Device Virtual Display Provisioning (`scrcpydex-server.jar`)**: Triggers Samsung's built-in Wireless DeX engine targeting the device's local loopback interface (`127.0.0.1:7236`), causing `system_server` to allocate a hardware-accelerated virtual display for DeX without transmitting media over Wi-Fi.
2. **USB/ADB Streaming & UHID Injection (`scrcpy >= 2.4`)**: Attaches the official `scrcpy` client over ADB (USB or wireless TLS) directly to the newly allocated virtual display ID (`--display-id=<ID>`), providing low-latency 60 FPS video and physical USB HID mouse/keyboard emulation in the Android kernel (`/dev/uhid`).

Additionally, when a device without DeX support (such as Galaxy A, M, F, Z Flip, or Xiaomi, Motorola, and Google Pixel devices) is connected, ScrcpyDeX automatically switches to **Screen Mirroring Mode** on Display `0`.

---

## 2. Solution & Repository Structure

All source code, build scripts, packaging recipes, tests, and documentation reside inside the canonical `ScrcpyDex/` repository root:

```text
ScrcpyDex/                           # Git and .NET Solution Root
├── AGENTS.md                        # Operational rules and invariants for AI agents & contributors
├── README.md                        # Repository overview
├── ScrcpyDex.sln
├── config/                          # Default settings templates and JSON schema
├── server/                          # On-device Java utility (scrcpydex-server.jar)
│   ├── build-server.ps1             # Compiles Java -> DEX -> scrcpydex-server.jar
│   └── src/com/scrcpydex/server/    # Java sources (Server, DexActivator, DisplayWatch...)
├── src/
│   ├── ScrcpyDex.Core/              # Core services, models, ADB transport, state machine
│   ├── ScrcpyDex.Platform.Linux/    # Linux POSIX process groups and setup diagnostics
│   ├── ScrcpyDex.App/               # Cross-platform Avalonia UI desktop app (.NET 8)
│   └── ScrcpyDex.Cli/               # Command-line interface (scrcpy-dex)
├── tests/
│   └── ScrcpyDex.Core.Tests/        # xUnit test suite (206 unit tests)
├── packaging/                       # Windows release scripts, .deb, and AppImage builders
└── docs/                            # Technical, architectural, and legal documentation
    └── knowledge-base/              # Detailed subsystem engineering guides
```

---

## 3. End-to-End System Topology

```mermaid
flowchart TD
    subgraph HostPC ["1. Host Workstation (Windows / Linux — .NET 8)"]
        UI["ScrcpyDex.App (Avalonia MVVM)\nor ScrcpyDex.Cli"]
        SM["SessionStateMachine\n(7 States / 9 Triggers)"]
        Tracker["AdbDeviceTracker\n(TCP 127.0.0.1:5037 track-devices-l)"]
        AdbSvc["AdbService & AdbResilienceService\n(Circuit Breaker + Retries)"]
        ExecSvc["ScrcpyExecutionService\n& NonBlockingProcessStream"]
        JobMgr["Process Lifetime Manager\n(Win32 Job Object / Linux PGID)"]
        ScrcpyProc["Official scrcpy Process\n(SDL Renderer D3D11 / OpenGL)"]
    end

    subgraph AdbBridge ["2. ADB Transport (USB Cable or Wi-Fi TLS)"]
        AdbDaemon["ADB Daemon (adbd — UID 2000 shell)"]
    end

    subgraph AndroidDevice ["3. Target Android Device"]
        Jar["scrcpydex-server.jar\n(app_process Server activate)"]
        RtspLoop["Local RTSP Loopback\n(127.0.0.1:7236 + UDP RTP Drain)"]
        SysServer["Android system_server\n(DisplayManagerService & SurfaceFlinger)"]
        DexDisplay["DeX Virtual Display (ID = N)\nor Primary Display (Display 0)"]
        ScrcpySrv["scrcpy-server\n(MediaCodec H.264 / H.265)"]
        Uhid["Linux Kernel /dev/uhid\n(Physical Mouse & Keyboard Emulation)"]
    end

    Tracker -- "Socket Push Events" --> UI
    UI --> SM
    UI --> AdbSvc
    UI --> ExecSvc
    AdbSvc --> JobMgr
    ExecSvc --> JobMgr
    ExecSvc -- "Launches & monitors logs" --> ScrcpyProc

    AdbSvc -- "1. adb push + app_process (DeX mode only)" --> AdbDaemon
    AdbDaemon --> Jar
    Jar -- "2. SemWifiDisplayConfig Reflection" --> SysServer
    SysServer <-->|"3. RTSP Handshake (OPTIONS..PLAY)"| RtspLoop
    SysServer -- "4. Allocates Virtual Display 'ScrcpyDeX'" --> DexDisplay
    Jar -- "5. stdout: DEX_ACTIVATED_DISPLAY_ID=N" --> AdbSvc

    ScrcpyProc -- "6. Launches scrcpy-server (--display-id=N or 0)" --> AdbDaemon
    AdbDaemon --> ScrcpySrv
    ScrcpySrv -- "Captures video surface" --> DexDisplay
    ScrcpySrv -- "Injects HID packets" --> Uhid
```

---

## 4. Dual-Mode Execution Sequence

Based on `DeviceInfo.Capability` (resolved by [`SamsungDeviceModelResolver`](./04-compatibility-detection-and-dual-mode.md)), session startup follows one of two paths:

```mermaid
sequenceDiagram
    autonumber
    actor User as User
    participant Client as ScrcpyDeX (GUI / CLI)
    participant State as SessionStateMachine
    participant ADB as AdbService
    participant Server as scrcpydex-server.jar (Device)
    participant Scrcpy as scrcpy Executable (Host)

    User->>Client: Clicks "Start" / runs `scrcpy-dex start`
    Client->>State: FireAsync(TriggerStart) -> DeviceConnecting
    Client->>ADB: QueryDeviceInfoAsync(serial)
    ADB-->>Client: DeviceInfo (Capability: SamsungDeX | MirrorOnly)

    alt Capability == DeviceCapability.SamsungDeX
        Client->>State: FireAsync(DeviceReady) -> ServerDeploying
        Client->>ADB: DeployAndActivateDeXAsync(serial)
        ADB->>Server: Cleans previous session + pushes scrcpydex-server.jar
        ADB->>Server: app_process ... Server activate
        Server->>Server: CompatCheck + RTSP Loopback (127.0.0.1:7236)
        Server-->>ADB: stdout: DEX_ACTIVATED_DISPLAY_ID=2
        ADB-->>Client: displayId = 2
        Client->>State: FireAsync(ServerDeployed) -> DisplayNegotiating
    else Capability == SamsungMirrorOnly or GenericMirrorOnly
        Client->>State: FireAsync(DeviceReady) -> ServerDeploying
        Note over Client,ADB: Skips JAR push and DeX activation
        Client->>State: FireAsync(ServerDeployed) -> DisplayNegotiating
        Client->>Client: effectiveDisplayId = 0
    end

    Client->>Scrcpy: StartAsync(settings, serial, effectiveDisplayId)
    Scrcpy-->>Client: stdout/stderr: "Renderer: direct3d11" / "Texture: ..."
    Client->>State: FireAsync(StreamingStarted) -> StreamingActive

    User->>Client: Stops session / Closes scrcpy window
    Client->>State: FireAsync(UserStop / ProcessExited) -> Teardown
    Client->>Scrcpy: StopAsync() (CloseMainWindow -> Kill Tree)
    opt Capability == DeviceCapability.SamsungDeX
        Client->>ADB: StopDeXSessionAsync(serial)
        ADB->>Server: app_process ... Server disconnect + Broadcasts
    end
    Client->>State: FireAsync(Reset) -> Idle
```

---

## 5. Architectural Evolution: Legacy Prototype (`v1.x`) vs. Current Architecture (`v2.0+`)

In the initial prototype (`v1.x`, archived at [`docs/archive/PROTOCOL-legacy-v1.md`](../archive/PROTOCOL-legacy-v1.md)), the Java server attempted to encode video and inject touch events directly. Version `2.0` replaced that model with a clean separation of concerns:

| Dimension | Legacy Prototype (`v1.x`) | Current Architecture (`v2.0+`) |
| :--- | :--- | :--- |
| **Role of `scrcpydex-server.jar`** | Monolithic (~19 KB): activated DeX, encoded H.264 on TCP `27183`, and read touch events on TCP `27184`. | Single-purpose (~13 KB): provisions the DeX virtual display via RTSP loopback (`127.0.0.1:7236`) and keeps the session open. |
| **Video Streaming Engine** | Custom `MediaCodec` loop piped into `ffplay`. | Official `scrcpy` client (`>= 2.4`) attached to `--display-id=<ID>`. |
| **Mouse & Keyboard** | Reflection over `IInputManager.injectInputEvent` (unstable cursor and no native right-click in DeX). | Physical USB HID emulation in kernel (`/dev/uhid`) via `scrcpy --mouse=uhid --keyboard=uhid`. |
| **Host Application Stack** | PowerShell/Bash scripts and Windows-only prototype. | Cross-platform .NET 8 solution (`ScrcpyDex.Core`, `ScrcpyDex.App` on Avalonia UI, `ScrcpyDex.Cli`, `ScrcpyDex.Platform.Linux`). |
| **Process Containment** | Manual `taskkill` commands prone to leaving orphan processes. | Win32 Job Objects in Windows kernel and POSIX process groups (`setpgid`) on Linux. |
| **Non-DeX Devices** | Assumed every connected device was a DeX-capable Samsung phone. | 3-tier classification (`SamsungDeX`, `SamsungMirrorOnly`, `GenericMirrorOnly`) with automatic mirroring on Display `0`. |
