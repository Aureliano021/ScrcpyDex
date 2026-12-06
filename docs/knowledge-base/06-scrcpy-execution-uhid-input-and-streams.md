# 06 — Scrcpy Execution, UHID Input & Stream Diagnostics

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [01 - System Architecture & End-to-End Pipeline](./01-system-architecture-and-pipeline.md), [05 - Session Lifecycle & Deterministic State Machine](./05-session-lifecycle-and-state-machine.md), [07 - Cross-Platform Process Containment & OS Integration](./07-cross-platform-process-containment.md)

---

## 1. Streaming & I/O Layer Overview

Once the target display ID is resolved (`displayId = N` for Samsung DeX or `displayId = 0` for Screen Mirroring), ScrcpyDeX delegates hardware video decoding, window rendering, audio forwarding, and USB HID mouse/keyboard injection to official upstream `scrcpy` (`>= 2.4`).

The host execution and diagnostics pipeline comprises five primary classes in `ScrcpyDex.Core`:
1. **`ScrcpyPathResolver`** (`src/ScrcpyDex.Core/IO/ScrcpyPathResolver.cs`): Locates `scrcpy`, `adb`, and `scrcpydex-server.jar` across custom paths, bundled directories, OS standard locations, and `PATH`.
2. **`EnvironmentDoctorService`** (`src/ScrcpyDex.Core/Diagnostics/EnvironmentDoctorService.cs`): Cross-platform audit (`RunCrossPlatformChecks`, `CheckScrcpyVersion`, `CheckAdbInstallation`, `CheckServerJarInstallation`) shared by `MainWindowViewModel`, `LinuxSetupChecker`, and CLI `doctor`.
3. **`ScrcpyExecutionService`** (`src/ScrcpyDex.Core/Services/ScrcpyExecutionService.cs`): Builds `scrcpy` CLI flags, normalizes drivers (`NormalizeRenderDriver`, `NormalizeMouseDriver`), resolves display dimensions (`TryResolveDisplayDimensions`, `ResolveMaxSize`), manages child process lifecycle, detects renderer startup, and coordinates clean/forced shutdown.
4. **`NonBlockingProcessStream`** (`src/ScrcpyDex.Core/IO/NonBlockingProcessStream.cs`): Asynchronously drains `StandardOutput` and `StandardError` into a bounded channel (`System.Threading.Channels.Channel<ProcessLogEntry>`) and classifies each line into `Info`, `Warning`, or `Error`.
5. **`BoundedRingBuffer<T>`** (`src/ScrcpyDex.Core/Collections/BoundedRingBuffer.cs`): Fixed-capacity circular buffer storing log entries without unbounded heap growth.

---

## 2. Binary & Artifact Discovery (`ScrcpyPathResolver.cs`)

`ScrcpyPathResolver` resolves external dependencies in deterministic priority order:
- **`ResolveScrcpyExecutable(string? customPath)`**:
  1. Checks `customPath`, if configured and present on disk.
  2. Checks application base directory (`AppContext.BaseDirectory`) and bundled `scrcpy/` subfolder.
  3. Checks package-manager locations (WinGet, Scoop, Chocolatey on Windows; `/usr/local/bin/scrcpy`, `/usr/bin/scrcpy`, `/snap/bin/scrcpy` on Linux).
  4. Scans directories listed in `PATH`.
- **`TryResolveAdbExecutable(out string resolvedPath, string? customPath, string? scrcpyPath)`**:
  1. Checks `customPath` (file or directory containing `adb`).
  2. Checks the sibling directory of `scrcpy` (using `scrcpyPath`, or auto-resolving via `TryResolveScrcpyExecutable` when `scrcpyPath` is omitted), because official `scrcpy` packages bundle `adb` alongside `scrcpy`.
  3. Checks `AppContext.BaseDirectory` hierarchy, `PATH`, `ANDROID_HOME` / `ANDROID_SDK_ROOT` (`platform-tools`), and package-manager directories (WinGet, Scoop, Chocolatey).
- **`ResolveServerJar(string? customPath)`**: Searches `AppContext.BaseDirectory`, `server/scrcpydex-server.jar`, and ancestor directories so it works both in published builds and IDE debugging sessions.

---

## 3. CLI Argument Construction (`ScrcpyExecutionService.cs`)

`ScrcpyExecutionService.BuildArgumentsList(ScrcpyDeXSettings settings, string? serial, int? displayId)` maps typed settings into `scrcpy` flags:

| Setting / Parameter | Generated `scrcpy` Flag | Platform Behavior & Notes |
| :--- | :--- | :--- |
| `serial` | `-s <serial>` | Scopes `scrcpy` to the selected target device. |
| `Display.RenderDriver` | `--render-driver=<driver>` | Normalized by `NormalizeRenderDriver`: **When `"auto"` (or null/empty) on Windows**, omits the flag so SDL2 negotiates `direct3d11` with automatic fallback (`direct3d` / D3D9, `opengl`, `software`). Supports explicit `Direct3D 11` (`direct3d11`), `Direct3D 9` (`direct3d`), `OpenGL` (`opengl`), `Software` (`software`), and `Vulkan` (`vulkan`). **On Linux**, enforces `--render-driver=opengl` if `"auto"`, `"direct3d11"`, or `"direct3d"` is requested. |
| `Input.MouseDriver` | `--mouse=uhid`, `--mouse=sdk`, `--mouse=aoa`, or `--no-mouse` | Normalized by `NormalizeMouseDriver`: `uhid` (default) registers USB HID mouse via `/dev/uhid`; `sdk` (aliases `touch`/`touchscreen`) injects absolute touch via Android SDK without `/dev/uhid`; `aoa` uses physical USB AOA; `disabled`/`none` emits `--no-mouse`. |
| `Input.ForwardShortcuts` | `--keyboard=uhid` | When `true`, forwards `Alt+Tab`, `Win`/`Meta`, and system shortcuts directly into DeX via `/dev/uhid`. |
| `Display.Bitrate` | `--video-bit-rate=<bps>` | Default `8000000` (8 Mbps); adjustable in GUI. |
| `Display.Fps` | `--max-fps=<fps>` | Default `30` or `60` FPS. |
| `Display.Resolution` / `Width,Height` | `--max-size=<maxDim>` | Extracted by `ResolveMaxSize`, prioritizing selected `Resolution` preset (e.g. `"2560x1440 (QHD)"` -> `--max-size=2560`) over default `1920x1080`, or omitting `--max-size` for `"Native Screen Resolution"` / `"native"`. |
| `Display.Codec` | `--video-codec=<codec>` | `h264` (default), `h265` (HEVC), or `av1`. |
| `Audio.Enabled` & `BufferMs` | `--no-audio` or `--audio-buffer=<ms>` | Disables audio when `Enabled == false` or sets buffer size (default `50` ms). |
| `Device.TurnScreenOff` | `--turn-screen-off` | Turns off the physical phone display during the session. |
| `Device.StayAwake` | `--stay-awake` | Prevents the phone from sleeping while connected via USB. |
| `displayId` | `--display-id=<id>` | Targets the allocated DeX virtual display ID (or `0` in Mirroring Mode). |
| `Display.RecordFile` | `--record=<path.mp4>` | Simultaneously records video/audio stream to an `.mp4` file. |
| `Display.WindowMode` | `--fullscreen` / `--window-borderless` | Omitted when set to `"normal"`. |

---

## 4. Asynchronous Stream Pumping & 3-Tier Classification

> [!IMPORTANT] The Diagnostic Stream Trap
> CLI tools such as `scrcpy` and `adb` write normal transfer statistics (`file pushed`, `MB/s`), daemon startup notices (`* daemon started successfully`), and non-fatal alerts (`FLAG_SUPPORTS_PROTECTED_BUFFERS`) directly to **`stderr`**. Treating any `stderr` output as a critical error causes false positives and aborts valid sessions.

### 4.1 Bounded Channel Architecture (`NonBlockingProcessStream.cs`)
When a child process (`scrcpy` or `adb`) starts with `RedirectStandardOutput = true` and `RedirectStandardError = true`:
1. `NonBlockingProcessStream` creates a `Channel<ProcessLogEntry>` with `BoundedChannelOptions(boundedCapacity)` configured with `BoundedChannelFullMode.DropOldest`, `SingleWriter = false`, and `SingleReader = true`.
2. Two background tasks (`_stdoutTask` and `_stderrTask`) continuously drain lines via `reader.ReadLineAsync(ct)` without blocking OS pipe buffers.
3. Each line is classified by `ClassifyLogLevel(string? text, bool isStderr)` before raising `EntryReceived`:

```mermaid
flowchart TD
    Line["Line Received from stdout or stderr"] --> Tier1{"Matches Critical Error Pattern?\nERROR:, FATAL:, CRITICAL:,\nException in thread, java.lang.,\nCould not open video stream,\nFailed to start, failed to connect to"}

    Tier1 -- "Yes" --> Err["ProcessLogLevel.Error (ERR)"]

    Tier1 -- "No" --> Tier2{"Matches Benign Info Pattern?\nINFO:, DEBUG:, file pushed, * daemon,\nRenderer:, Device:, Display:,\nTexture:, Initial texture, MB/s, KB/s"}

    Tier2 -- "Yes\n(Even from stderr)" --> Info["ProcessLogLevel.Info (INFO)"]

    Tier2 -- "No" --> Tier3{"Matches Warning Pattern?\nWARN:, WARNING:, Notice:, Alert:,\nFLAG_SUPPORTS_PROTECTED_BUFFERS,\nmirroring can be restricted, deprecated"}

    Tier3 -- "Yes" --> Warn["ProcessLogLevel.Warning (WARN)"]

    Tier3 -- "No" --> Fallback{"Originated from stderr?"}
    Fallback -- "Yes" --> Warn
    Fallback -- "No (stdout)" --> Info
```

### 4.2 Startup Detection & Two-Stage Shutdown (`ScrcpyExecutionService.cs`)
- **Active Streaming Confirmation**: `StreamingStarted` is raised as soon as:
  1. `OnProcessLogEntryReceived` matches `Renderer:`, `Initial texture`, `Texture:`, or `Display:` in process logs, OR
  2. An asynchronous probe confirms `_currentProcess` remains alive 600ms after launch.
- **D3D11 Renderer Guidance**: If a fatal error contains `D3D11CreateDevice` or `Could not create renderer ... direct3d`, the service appends guidance recommending `OpenGL` in render driver settings.
- **Two-Stage Shutdown (`StopAsync`)**:
  1. Invokes `proc.CloseMainWindow()` so SDL2/`scrcpy` can finalize open `.mp4` recording headers and close cleanly.
  2. Waits up to `effectiveTimeout` (default `350ms`, or `2000ms` during full teardown) via `proc.WaitForExitAsync`.
  3. If the process is still running, executes `proc.Kill(entireProcessTree: true)` and disposes `NonBlockingProcessStream`.
