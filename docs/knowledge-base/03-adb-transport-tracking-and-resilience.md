# 03 — ADB Transport, Device Tracking & Resilience

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [02 - Android Server & RTSP Loopback Activation](./02-android-server-and-rtsp-loopback.md), [04 - Compatibility Detection & Dual-Mode Flow](./04-compatibility-detection-and-dual-mode.md), [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md)

---

## 1. ADB Layer Architecture

The device communication layer in `ScrcpyDex.Core` is split across three specialized classes to avoid UI freezes and recover automatically from USB disconnects or ADB server restarts:

1. **`AdbDeviceTracker`** (`src/ScrcpyDex.Core/Adb/AdbDeviceTracker.cs`): Persistent TCP client connected directly to the local ADB daemon (`127.0.0.1:5037`) for instant plug-and-play device notifications without polling `adb.exe` processes.
2. **`AdbResilienceService`** (`src/ScrcpyDex.Core/Adb/AdbResilienceService.cs`): ADB command runner with per-attempt timeouts, exponential backoff + jitter retries, and Circuit Breaker protection.
3. **`AdbService`** (`src/ScrcpyDex.Core/Services/AdbService.cs`): High-level facade (`IAdbService`) for parallel device property queries, `dumpsys display` parsing, virtual display resolution (`SetDisplaySizeAsync`) and density (`SetDisplayDpiAsync`) configuration, wireless transition management, and `scrcpydex-server.jar` lifecycle. Both `AdbService` and `AdbDeviceTracker` expose `ConfigurePaths(customAdbPath, scrcpyPath)` to dynamically propagate the resolved `adb` binary path (including when bundled alongside `scrcpy`).

---

## 2. Real-Time Device Tracking (`AdbDeviceTracker.cs`)

Instead of repeatedly spawning `adb devices` on a timer, `AdbDeviceTracker` speaks the ADB smart-socket protocol directly on TCP port `5037`:

```mermaid
sequenceDiagram
    autonumber
    participant Tracker as AdbDeviceTracker (Background Loop)
    participant Daemon as Local ADB Server (127.0.0.1:5037)
    participant CLI as adb.exe start-server

    Tracker->>Daemon: TCP Connect (127.0.0.1:5037)
    alt Connection Refused (Daemon Inactive)
        Tracker->>CLI: EnsureAdbServerRunningAsync() ("start-server")
        CLI-->>Daemon: Starts host adbd server
        Tracker->>Daemon: Retry TCP Connect (127.0.0.1:5037)
    end

    Tracker->>Daemon: Sends ASCII "0014host:track-devices-l" (20 bytes = 0x0014)
    Daemon-->>Tracker: Reads 4-byte status ("OKAY" or "FAIL")
    opt Status != "OKAY"
        Tracker->>Daemon: Reconnects and falls back to "0012host:track-devices"
    end

    loop While Not Canceled (Push Stream)
        Daemon-->>Tracker: 4-byte ASCII hex length (e.g. "004A")
        Daemon-->>Tracker: Payload ("<SERIAL>\tdevice product:... model:SM_S911B ...")
        Tracker->>Tracker: ParseDeviceList(payload) -> IReadOnlyList<DeviceInfo>
        Tracker->>Tracker: Raises DevicesChanged event
    end
```

### Key Technical Details
- **Zero-Polling Push Protocol**: After the initial `OKAY` for `0014host:track-devices-l`, the ADB server keeps the TCP connection open and pushes length-prefixed frames only when a device connects, disconnects, or changes state (`offline`, `unauthorized`, `device`).
- **Daemon Drop Self-Recovery**: If `adb kill-server` is invoked externally or the socket drops, the `catch` handler clears the socket, emits an empty `DeviceInfo[]` list to update the UI immediately, waits `2000ms`, and restarts the loop (calling `adb start-server` if needed, guarded by `ScrcpyPathResolver` validation against invalid/self-recursive paths and `Kill(entireProcessTree: true)` if exceeding the 5s timeout).
- **`ParseDeviceList(string raw)`**: Pure static parser (tested in `AdbDeviceTrackerTests.cs`) extracting serial, connection state, and `model:<value>` token from both long (`track-devices-l`) and short (`track-devices`) formats.

---

## 3. Retries & Circuit Breaker (`AdbResilienceService.cs`)

All standard `adb` commands pass through `AdbResilienceService`:

### 3.1 Exponential Backoff with Jitter
When `ExecuteWithRetryAsync(arguments, maxRetries: 3, timeout: 8s)` runs:
- Each attempt uses a linked `CancellationTokenSource` combining the caller's token with `effectiveTimeout`.
- Every spawned `adb` process is immediately bound to `IProcessLifetimeManager.AssignProcess(process)` and drained asynchronously via `NonBlockingProcessStream(1024)`.
- On transient failure, the delay before the next attempt follows:
  $$\text{Delay}_{\text{ms}} = 200 \times 2^{(\text{attempt} - 1)} + \text{Jitter}(50, 150)$$

### 3.2 Transport Failure Circuit Breaker
To prevent cascading stalls when a USB cable is unplugged mid-operation:
- `IsAdbTransportFailure` inspects non-zero exit outputs for actual transport errors (`cannot connect to daemon`, `device not found`, `device offline`, `device unauthorized`, `no devices/emulators found`, `protocol fault`, `connection reset`).
- Non-zero exit codes from Android shell commands themselves do **not** trip the breaker; only ADB transport failures increment `_consecutiveFailures`.
- After **`MaxConsecutiveFailures = 3`**, `_circuitBreakerUntilUtc` opens for **5 seconds** (`CircuitBreakDuration`), rejecting subsequent calls immediately until cooldown expires or `ResetCircuitBreaker()` is invoked.

---

## 4. Parallel Property Inspection & Display ID Parser (`AdbService.cs`)

### 4.1 Concurrent Device Qualification (`QueryDeviceInfoAsync`)
When a device is in the `"device"` state, `AdbService.QueryDeviceInfoAsync(serial)` runs **5 queries in parallel** via `Task.WhenAll`:
1. `shell getprop ro.product.model` -> `info.Model`
2. `shell getprop ro.product.manufacturer` -> `info.Manufacturer`
3. `shell getprop ro.build.version.release` -> `info.AndroidVersion`
4. `shell getprop ro.build.version.oneui` -> `info.OneUiVersion`
5. `FindDeXDisplayIdAsync(serial)` -> `info.DeXDisplayId`

### 4.2 Multi-Pattern `dumpsys display` Parser (`ParseDeXDisplayId`)
Across Android 11 through Android 16 (One UI 3.1 to One UI 8), `dumpsys display` output varies slightly. `AdbService.ParseDeXDisplayId(string dumpsysOutput)` evaluates 5 regular expressions in priority order:

| Priority | Target Format in `dumpsys display` / Log | Regex Summary |
| :---: | :--- | :--- |
| **1** | `DisplayInfo{"ScrcpyDeX", displayId 2, ...}` | `DisplayInfo\{""(?:ScrcpyDeX\|Samsung DeX\|Desktop)[^""]*"",\s*displayId\s+(\d+)` |
| **2** | `Display 2: ... name="ScrcpyDeX"` | `Display\s+(\d+)[\s\S]*?(?:mPrimaryDisplayDevice=ScrcpyDeX\|name=""ScrcpyDeX""\|name=""Samsung DeX"")` |
| **3** | `DisplayDeviceInfo{"ScrcpyDeX"... displayId 2}` | `DisplayDeviceInfo\{""(?:ScrcpyDeX\|Samsung DeX\|Desktop)""[^}]*?displayId\s*[:=]?\s*(\d+)` |
| **4** | `mDisplayId=2 ... ScrcpyDeX` | `mDisplayId=(\d+)[\s\S]{1,200}?(?:ScrcpyDeX\|Samsung DeX)` |
| **5** | Token printed on server `stdout` | `(?:DEX_ACTIVATED_DISPLAY_ID\|ready for streaming!\s*ID)=(\d+)` |

During `DeployAndActivateDeXAsync(serial)`, `AdbService` watches the activator process `stdout` in real time (Pattern 5) while concurrently polling `FindDeXDisplayIdAsync` every `250ms` (up to 8 seconds), returning as soon as either channel confirms the allocated virtual display ID.

### 4.3 Virtual Display Resolution (`SetDisplaySizeAsync`) & Density (`SetDisplayDpiAsync`)
Once the DeX virtual display is allocated (`displayId > 0`), the client applies configured dimensions (when not in `"Native Screen Resolution"` mode) and density (`Display.Dpi`, default `160` DPI for DeX) via:
```bash
adb -s <serial> shell wm size <width>x<height> -d <displayId>
adb -s <serial> shell wm density <dpi> -d <displayId>
```
`SetDisplaySizeAsync` strictly validates `displayId > 0`, `640 <= width <= 7680`, and `480 <= height <= 4320`; `SetDisplayDpiAsync` strictly validates `displayId > 0` and `72 <= dpi <= 640`, ensuring the primary phone screen (`Display 0`) is never modified accidentally.

---

## 5. Wireless Transport, USB-to-TCP/IP Transition & QR Code Pairing

### 5.1 Transport Classification (`DeviceTransport` / `DeviceTransportHelper`)
- `DeviceInfo` exposes `Transport` (`Unknown`, `Usb`, `Wireless`), `IsUsb`, and `IsWireless`.
- `DeviceTransportHelper.ClassifyTransport(serial, rawDeviceLine)` identifies wireless connections by `IPv4:port`, `[IPv6]:port`, or mDNS suffixes (`._adb-tls-connect._tcp`, `._adb._tcp`), and USB connections by `usb:...` tokens or hardware serials.

### 5.2 Automatic USB-to-Wi-Fi Transition (Native TLS Priority + TCP/IP Fallback)
When a device is already connected via **USB**, the user can switch to wireless in one click (Wi-Fi swap button next to `Rescan`) without manually entering IP/port or scanning a QR code:

1. **`SwitchToTcpIpAsync`** prioritizes **native TLS** on Android 11+:
   - Checks whether an `_adb-tls-connect._tcp` endpoint is already connected for the same `HardwareSerial` (`ro.serialno`) and reuses it.
   - Otherwise (including on networks that block mDNS), enables `settings put global adb_wifi_enabled 1` over USB, reads `tls_port` from `dumpsys adb` (`ParseTlsPortFromDumpsysAdb`), and connects to `<IP>:<tls_port>`.
   - Whenever a native TLS connection is active, legacy `:5555` targets for the same device are disconnected (`DisableTcpIpModeAsync`).
   - Only if TLS is unavailable (unpaired device or Android < 11) does it fall back to legacy `adb -s <serial> tcpip 5555` + `adb connect <IP>:5555`.
2. **Cable Removal Flow (`IsUnplugUsbPromptVisible`)**:
   - Once wireless connectivity is established, the UI displays an overlay prompting the user to **unplug the USB cable**, offering **Revert to Wired** (`RevertToWiredCommand`, which cancels the transition and disables `:5555` if used) as its single action.
   - As soon as `AdbDeviceTracker` detects physical USB removal, the overlay closes automatically and the UI remains connected wirelessly (displaying `IsNonTlsWarningVisible` only if it fell back to unencrypted `:5555`).
3. **Deduplication (`MainWindowViewModel.DeduplicateDevices`)**: Groups targets by `HardwareSerial`, preferring USB while wired during normal operation (hiding/disconnecting wireless duplicates) while preserving the wireless selection while the unplug-USB prompt is open.

### 5.3 QR Code Wireless Pairing (`WirelessPairingService`, `MdnsPacketParser`, `QrCodeMatrixGenerator`)
- **Payload & Matrix Generation (`QrCodeMatrixGenerator` + `QrCodeBitmapRenderer`)**:
  - `CreateSession()` generates a compact Android 11+ payload: `WIFI:T:ADB;S:dex-<4hex>;P:<6chars>;;` (**32 bytes exact**).
  - `QrCodeMatrixGenerator` implements ISO/IEC 18004 in pure C# (zero NuGet dependencies, Versions 1–6 in Byte mode, Reed-Solomon over $GF(256)$ with polynomial `0x11D`, BCH(15,5), and all 8 mask evaluations). At 32 bytes, the payload fits in **Version 2 (`25x25` modules)** instead of `29x29`, yielding larger modules for faster camera scanning.
  - `QrCodeBitmapRenderer` renders the matrix as a `WriteableBitmap` with `#000000` modules on `#FFFFFF` (`5px` per module and a 2-module quiet zone).
- **mDNS Discovery & Pairing**:
  - `StartPairingAsync` listens for multicast mDNS announcements (`224.0.0.251:5353`) and sends PTR queries for `_adb-tls-pairing._tcp.local` and `_adb-tls-connect._tcp.local` via `MdnsPacketParser`, paired with `adb mdns services` polling fallback.
  - Upon detecting the matching pairing service for `ServiceName`, executes `adb pair <ip>:<port> <password>`. After pairing, checks whether the `adb` daemon already auto-connected the `_adb-tls-connect._tcp` endpoint via mDNS before running `adb connect <ip>:<port>`, preventing duplicate connections.

### 5.4 Resolved Wireless Technical Pitfalls
1. **Native TLS vs. Legacy TCP/IP `:5555`**:
   - **Native Wireless Debugging** (`_adb-tls-connect._tcp`, Android 11+) uses TLS encryption on a dynamic port and mDNS discovery. **Legacy TCP/IP** (`adb tcpip 5555` + `adb connect <IP>:5555`) opens port `5555` without TLS and without mDNS.
   - On networks where mDNS is blocked, `settings put global adb_wifi_enabled 1` under `UID 2000 shell` activates the native service over USB and `dumpsys adb` exposes `tls_port=<port>` inside `adb_wifi={...}`, enabling encrypted TLS connections via `adb connect <IP>:<tls_port>` without mDNS. Legacy `:5555` remains a fallback with a UI security notice when active.
2. **`ExecuteWithRetryAsync(..., maxRetries: 0)` vs. `ExecuteDirectAsync`**:
   - In `AdbResilienceService`, `maxRetries` represents the total attempt count (`for (int attempt = 1; attempt <= maxRetries; attempt++)`). Passing `0` skipped the loop and immediately returned `"Unknown failure."`.
   - Additionally, `adbd` restarting during `adb tcpip 5555` briefly drops USB and could trip the shared Circuit Breaker. Consequently, `pair`, `connect`, `disconnect`, `mdns services`, `tcpip`, and `usb` use `ExecuteDirectAsync` (single direct run without tripping the Circuit Breaker), and `SwitchToTcpIpAsync` resets the breaker at start/success.
3. **Target Duplication in Device Selector (`USB` + `TLS mDNS` + `IP:5555`)**:
   - One physical device can appear simultaneously under up to 3 identifiers in `adb devices` (USB serial `R5CW123456`, mDNS `adb-R5CW123456-<id>._adb-tls-connect._tcp`, and `<IP>:5555`), all sharing the same `ro.serialno`. Deduplication by `HardwareSerial` keeps a single active entry per device and disconnects `:5555` targets whenever native TLS or USB is active.
4. **Premature Pairing Cancellation on `AdbDeviceTracker` Events**:
   - During `adb pair` or `adb tcpip 5555`, the ADB daemon emits transient `offline` or empty list events. `StartOrRefreshWirelessPairing()` avoids restarting when a pairing session is already active (`forceRestart: false`) and stays paused while `IsSwitchingToWireless` is true.
