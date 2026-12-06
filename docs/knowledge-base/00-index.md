# ScrcpyDeX — Engineering Knowledge Base & Map of Content

Welcome to the technical and architectural documentation for **ScrcpyDeX** (`v2.1`).

This directory provides contributors and AI coding agents with a structured, technical overview of the entire system, its internal classes, protocols, state machines, UI design system, and operational invariants.

---

## Content Map

```mermaid
flowchart TD
    MOC["00 - Index & Map of Content"]

    subgraph CoreArch ["1. Macro Architecture & On-Device Server"]
        A1["01 - System Architecture & End-to-End Pipeline"]
        A2["02 - Android Server & RTSP Loopback Activation"]
    end

    subgraph AdbAndDevices ["2. ADB Transport & Device Intelligence"]
        B1["03 - ADB Transport, Device Tracking & Resilience"]
        B2["04 - Compatibility Detection & Dual-Mode Flow"]
    end

    subgraph RuntimeAndOS ["3. Lifecycle, Streaming & OS Containment"]
        C1["05 - Session Lifecycle & Deterministic State Machine"]
        C2["06 - Scrcpy Execution, UHID Input & Stream Diagnostics"]
        C3["07 - Cross-Platform Process Containment & OS Integration"]
    end

    subgraph AppAndInfra ["4. Persistence, Interfaces & Contributor Operations"]
        D1["08 - Configuration Persistence & Localization Engine"]
        D2["09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference"]
        D3["10 - Contributor, Agent, Build & Testing Guide"]
        D4["11 - Device Physical Design & Vector Asset Reference"]
    end

    MOC --> A1
    A1 --> A2
    A1 --> B1
    B1 --> B2
    A1 --> C1
    C1 --> C2
    C2 --> C3
    MOC --> D1
    D1 --> D2
    MOC --> D3
    D2 --> D4
```

---

## Document Index

| Document | Primary Topic | Key Classes, Files & Concepts |
| :--- | :--- | :--- |
| **[01 - System Architecture & End-to-End Pipeline](./01-system-architecture-and-pipeline.md)** | Macro topology and two-layer architecture | Separation between virtual display provisioning (`scrcpydex-server.jar`) and media/input streaming (`scrcpy >= 2.4`); comparison with legacy `v1.x`. |
| **[02 - Android Server & RTSP Loopback Activation](./02-android-server-and-rtsp-loopback.md)** | On-device Java server (`UID 2000`) | `Server.java`, `DexActivator.java`, `DisplayWatch.java`, `CompatCheck.java`, reflection over `SemWifiDisplayConfig`, RTSP state machine on `127.0.0.1:7236`. |
| **[03 - ADB Transport, Device Tracking & Resilience](./03-adb-transport-tracking-and-resilience.md)** | ADB communication layer | `AdbDeviceTracker` (`host:track-devices-l` on TCP port `5037`), `AdbResilienceService` (backoff + circuit breaker), `AdbService` (`dumpsys display` regex parser), wireless TLS & QR pairing. |
| **[04 - Compatibility Detection & Dual-Mode Flow](./04-compatibility-detection-and-dual-mode.md)** | Hardware qualification and Dual-Mode | `DeviceCapability` (`SamsungDeX`, `SamsungMirrorOnly`, `GenericMirrorOnly`), `SamsungDeviceModelResolver`, direct mirroring on Display `0`. |
| **[05 - Session Lifecycle & Deterministic State Machine](./05-session-lifecycle-and-state-machine.md)** | Session state transitions | `SessionStateMachine`, `SessionState` (7 states), `SessionTrigger` (9 triggers), thread-safe transition matrix, and teardown guarantees. |
| **[06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md)** | Streaming orchestration and log parsing | `ScrcpyExecutionService`, `--mouse=uhid`, `--render-driver` negotiation, `NonBlockingProcessStream` (bounded channel), 3-tier log classification. |
| **[07 - Cross-Platform Process Containment & OS Integration](./07-cross-platform-process-containment.md)** | Orphan process prevention | `WindowsJobObjectLifetimeManager` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), `LinuxProcessLifetimeManager` (`setpgid`, `SIGTERM` -> `SIGKILL`), `LinuxSetupChecker`. |
| **[08 - Configuration Persistence & Localization Engine](./08-configuration-persistence-and-localization.md)** | Settings and multi-language support | `AtomicJsonConfigRepository` (`WriteThrough` + `File.Replace` with `.bak` recovery), `ScrcpyDeXSettings`, `LocalizationManager` (6 languages, 1:1 `.resx` parity). |
| **[09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference](./09-desktop-ui-design-system-and-cli.md)** | Design System, Avalonia GUI, and CLI | `ThemeColors`/`ThemeControls`/`ThemeIcons` (Precision Instrument Charcoal & Orange `#FF7A00`), `MainWindow.axaml` (`680x390`), `ConsoleWindow.axaml`, `MainWindowViewModel`, `DeviceImageService`, and `scrcpy-dex` CLI commands. |
| **[10 - Contributor, Agent, Build & Testing Guide](./10-contributor-agent-build-and-testing-guide.md)** | Guidelines for contributors/AI agents and build | Canonical root (`ScrcpyDex/`), file-lock workarounds (`/t:Compile`), privacy rules, packaging scripts, and the 206-test xUnit suite. |
| **[11 - Device Physical Design & Vector Asset Reference](./11-device-physical-design-and-vector-assets.md)** | Physical proportions and `Assets/Devices/` assets | S23 -> S26, S23–S26 Ultra, and Z Fold8 / Ultra physical evolution, camera/bezel/S Pen proportions, and vector finishing guidelines. |

---

## Core Project Principles & Invariants

1. **Zero Proprietary Binaries & Clean-Room Reflection**: The repository never bundles closed vendor libraries or decompiled system dumps. All interoperability with the Samsung DeX subsystem relies on runtime Java reflection over standard framework classes already present in device firmware (`android.hardware.display.SemWifiDisplayConfig`).
2. **Non-Root Execution Context (`UID 2000 shell`)**: All on-device operations run strictly under standard USB debugging privileges (`shell`, UID 2000). System partitions are never modified and the Samsung Knox warranty bit remains `0x0`.
3. **Diagnostic Stream Classification (Never Fail on Raw `stderr`)**: External CLI tools (`adb`, `scrcpy`) emit normal transfer statistics (`file pushed`, `MB/s`), daemon startup notices, and non-fatal alerts to `stderr`. `NonBlockingProcessStream` classifies each line into `Info`, `Warning`, or `Error` before raising failure events.
4. **Scoped Process Containment (No Global Process Killing)**: Host process termination is strictly scoped to child PIDs managed by the current session via Win32 Job Objects on Windows and POSIX process groups (`pgid`) on Linux. Blanket commands (such as `taskkill /F /IM scrcpy.exe`) are prohibited.
5. **Dual-Mode Adaptation**: DeX-capable Samsung devices (`SamsungDeX`) allocate a dedicated virtual display for desktop mode, while non-DeX Samsung models (`SamsungMirrorOnly`) and other Android devices (`GenericMirrorOnly`) adapt the UI and CLI automatically to start standard screen mirroring on Display `0` without pushing `scrcpydex-server.jar`.
6. **Strict Localization Parity**: `Strings.resx` (default English) and `Strings.Designer.cs` maintain 1:1 key parity across all 6 supported languages (`en`, `pt-BR`, `es`, `de`, `fr`, `zh-Hans`), validated automatically by xUnit (`LocalizationTests`).
7. **Continuous Knowledge Base Synchronization**: Whenever starting or concluding an architectural change, feature, or bugfix, consult and update the affected notes in `docs/knowledge-base/` so the documentation stays aligned with the codebase.
