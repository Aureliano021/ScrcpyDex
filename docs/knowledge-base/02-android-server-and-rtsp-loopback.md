# 02 — Android Server & RTSP Loopback Activation

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [01 - System Architecture & End-to-End Pipeline](./01-system-architecture-and-pipeline.md), [03 - ADB Transport, Device Tracking & Resilience](./03-adb-transport-tracking-and-resilience.md)

---

## 1. Overview of `scrcpydex-server.jar`

Samsung One UI firmware includes native Wireless DeX support inside `system_server` (`DisplayManagerService`). Under normal wireless operation, Wireless DeX expects a Miracast / Wi-Fi Display (WFD) sink on the Wi-Fi network, negotiates an RTSP session on port `7236`, and transmits RTP video and audio packets while rendering the DeX desktop onto a virtual display.

`scrcpydex-server.jar` (~13 KB) is a Java utility executed directly on the device via `app_process` under the standard ADB debugging user (`UID 2000 shell`). It instructs `system_server` to connect to **localhost (`127.0.0.1:7236`)**:
1. Requires **neither root** nor an **active Wi-Fi connection**.
2. Runs the Wi-Fi Alliance WFD 1.0 RTSP state machine locally in memory.
3. Drains residual UDP RTP packets emitted by `RemoteDisplay`, keeping the session healthy from `system_server`'s perspective.
4. Once `SurfaceFlinger` registers the `"ScrcpyDeX"` virtual display, the server prints `DEX_ACTIVATED_DISPLAY_ID=<ID>` to `stdout` so the host PC can attach `scrcpy` directly to that display ID over ADB.

---

## 2. `server/` Directory Structure & Build Pipeline

Located under `server/`:
- `build-server.ps1`: Compiles `.java` sources against `android.jar` (SDK 34) targeting Java 8 bytecode (`-source 1.8 -target 1.8`) and invokes Android SDK Build-Tools `d8.bat` to package `classes.dex` inside `scrcpydex-server.jar`.
- Java package `com.scrcpydex.server`:
  - `Server.java`: Entry point (`activate` and `disconnect`), `Looper` setup, and `ShutdownHook` registration.
  - `CompatCheck.java`: Pre-flight checks for manufacturer (`samsung`), Android version (SDK >= 30 / Android 11+), and presence of `SemWifiDisplayConfig$Builder`.
  - `DexActivator.java`: Reflective construction of `SemWifiDisplayConfig`, UDP RTP drain threads, and the WFD 1.0 RTSP state machine.
  - `DisplayWatch.java`: Event-driven listener attached to `DisplayManagerGlobal` to capture the virtual display ID as soon as it is created.
  - `Workarounds.java` and `FakeContext.java`: Reflection shims allowing execution under `app_process` on Android 11–16 without a full application `ActivityThread` (`PACKAGE_NAME = "com.android.shell"`, `UID = 2000`).
  - `Ln.java` and `IncompatibleDeviceException.java`: Standardized logger (`[ScrcpyDeX] [INFO/WARN/ERROR]`) and dedicated incompatibility exception.
  - `wrappers/ServiceManager.java` and `wrappers/DisplayManager.java`: Reflective wrappers for `android.os.ServiceManager` and `android.hardware.display.IDisplayManager`.

---

## 3. Step-by-Step Activation Mechanics

```mermaid
sequenceDiagram
    autonumber
    participant Main as Server.main("activate")
    participant Compat as CompatCheck
    participant Watch as DisplayWatch (DisplayManagerGlobal)
    participant Act as DexActivator
    participant Sys as Android system_server (DisplayManagerService)
    participant Remote as Android RemoteDisplay (127.0.0.1:7236)

    Main->>Main: Looper.prepare() + Workarounds.apply()
    Main->>Compat: verify() (Manufacturer=="samsung", SDK>=30, SemWifiDisplayConfig)
    Main->>Watch: startListening(mainHandler)
    Main->>Act: activate()
    Act->>Sys: disconnectWifiDisplay() + waitForPortFree(7236, 5000ms)
    Act->>Act: Allocates ephemeral UDP ports (rtpVideoPort, rtpAudioPort) & startUdpDrain()
    Act->>Act: Builds SemWifiDisplayConfig("127.0.0.1", "7236", "ScrcpyDeX", "00:11:22:33:44:55", mode=2)
    Act->>Sys: connectWifiDisplayWithConfig(config, callbackProxy)
    Sys->>Remote: Opens TCP server socket on 127.0.0.1:7236
    Act->>Remote: connectRtspLoopback(7236, 6000ms)
    Remote->>Act: RTSP M1: OPTIONS * RTSP/1.0
    Act->>Remote: RTSP 200 OK + M2: OPTIONS * RTSP/1.0 (Require: org.wfa.wfd1.0)
    Remote->>Act: RTSP M3: GET_PARAMETER (wfd_video_formats...)
    Act->>Remote: RTSP 200 OK (wfd_client_rtp_ports, wfd_video_formats, wfd_uibc_capability)
    Remote->>Act: RTSP M4/M5: SET_PARAMETER (wfd_trigger_method: SETUP)
    Act->>Remote: RTSP 200 OK + M6: SETUP rtsp://127.0.0.1/wfd1.0/streamid=0
    Remote->>Act: RTSP 200 OK (Session: <sessionId>)
    Act->>Remote: RTSP M7: PLAY rtsp://127.0.0.1/wfd1.0/streamid=0
    Remote->>Act: RTSP 200 OK
    Act->>Act: rtspPlayCompleted.countDown()
    Sys->>Watch: onDisplayAdded(displayId) [Name == "ScrcpyDeX"]
    Watch->>Main: waitForDisplay(15s) returns displayId
    Main->>Main: System.out.println("DEX_ACTIVATED_DISPLAY_ID=" + displayId)
    Note over Main: Waits in Server.class.wait() until shutdown signal
```

### 3.1 Reflection over `SemWifiDisplayConfig` (`DexActivator.java`)
To request a Wireless DeX session without linking proprietary Samsung libraries, `DexActivator.buildSemWifiDisplayConfig` uses standard Java reflection:
1. Locates `android.hardware.display.SemWifiDisplayConfig$Builder`.
2. Calls `setApConnection("127.0.0.1", "7236", "ScrcpyDeX", "00:11:22:33:44:55")`.
3. Calls `setMode(2)` (`MODE_WIRELESS_DEX = 2`), instructing `DisplayManagerService` to set internal flags `FLAG_WIRELESS_DEX_DISPLAY (0x4000000)` and `FLAG_EXTERNAL_DEX_HOSTING (0x20000)`.
4. Creates a dynamic `java.lang.reflect.Proxy` for `android.hardware.display.IWifiDisplayConnectionCallback` and invokes `IDisplayManager.connectWifiDisplayWithConfig(...)`.

### 3.2 Fast Port-Release Polling (`waitForPortFree`)
Instead of using fixed `Thread.sleep` delays, `DexActivator.waitForPortFree(7236, 5000)` attempts a test `ServerSocket` bind on `127.0.0.1:7236` every 100ms. As soon as the kernel releases port `7236` from a previous session, activation proceeds immediately.

### 3.3 UDP RTP Packet Drain (`startUdpDrain`)
During the RTSP `M3` (`GET_PARAMETER`) response and `M6` (`SETUP`) request, `DexActivator` advertises two dynamically allocated local UDP ports (`rtpVideoPort` and `rtpAudioPort`). Two daemon threads (`UdpDrain-<port>`) run `DatagramSocket.receive(dp)` on `127.0.0.1` and discard incoming packets. This prevents kernel UDP receive buffer exhaustion and avoids *ICMP Port Unreachable* errors that would cause `RemoteDisplay` to tear down the DeX session.

### 3.4 Event-Driven Display ID Capture (`DisplayWatch.java`)
Rather than polling `dumpsys display`, `DisplayWatch` retrieves the in-memory `android.hardware.display.DisplayManagerGlobal.getInstance()` singleton and registers a dynamic proxy for `DisplayManager$DisplayListener` (supporting the 4-, 3-, and 2-argument `registerDisplayListener` overloads across Android 11–16).
When `onDisplayAdded(int displayId)` or `onDisplayChanged(int displayId)` fires, `inspectDisplay(displayId)` reads `DisplayInfo.name`. Upon matching `"ScrcpyDeX"`, it captures `logicalWidth`, `logicalHeight`, and `logicalDensityDpi`, releases `CountDownLatch`, and writes to `stdout`:
```text
DEX_ACTIVATED_DISPLAY_ID=<displayId>
```

---

## 4. Clean Disconnection & Teardown

When a DeX session ends, cleanup operates across three complementary layers:
1. **JVM ShutdownHook (`Server.cleanup`)**: Registered via `Runtime.getRuntime().addShutdownHook(...)`. If the `app_process` instance receives a termination signal or USB disconnects, it closes `rtspSocket` and calls `displayManager.disconnectWifiDisplay()`.
2. **Explicit `Server disconnect` Command**: The host client executes:
   ```bash
   CLASSPATH=/data/local/tmp/scrcpydex-server.jar app_process /data/local/tmp com.scrcpydex.server.Server disconnect
   ```
   which immediately calls `IDisplayManager.disconnectWifiDisplay()` over Binder IPC and exits.
3. **One UI Fallback Broadcasts**: `AdbService.StopDeXSessionAsync` sends broadcasts (`ACTION_STOP_DESKTOP_MODE` and `DESKTOP_MODE_UPDATE --ez enabled false`) to ensure Samsung's Desktop Launcher restores normal phone display mode.
