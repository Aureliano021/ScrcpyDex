# 10 — Contributor, Agent, Build & Testing Guide

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md), [07 - Cross-Platform Process Containment & OS Integration](./07-cross-platform-process-containment.md), [08 - Configuration Persistence & Localization Engine](./08-configuration-persistence-and-localization.md)

---

## 1. Knowledge Base Synchronization Workflow

> [!IMPORTANT] Mandatory Workflow for Contributors & AI Agents
> 1. **Before Analyzing or Implementing Any Change**: Consult this in-repo knowledge base under `docs/knowledge-base/` (starting at [00 - Index & Map of Content](./00-index.md)) and `AGENTS.md` to acquire architectural context, UI design constraints, and localization rules before editing code.
> 2. **Upon Concluding Any Implementation or Architectural Change**: Verify and update affected documents in `docs/knowledge-base/` (diagrams, flows, class/method names, CLI flags, test counts) so the documentation remains synchronized with the codebase.

---

## 2. Operational Traps & Critical Rules (`AGENTS.md`)

Contributors and AI coding agents working in this repository must follow these invariants:

### 2.1 Repository Root & Workspace Hygiene
- The canonical Git and `.NET 8` solution root is the cloned `ScrcpyDex/` repository containing `ScrcpyDex.sln`, `src/`, `tests/`, `server/`, `packaging/`, and `docs/`.
- Always run `git`, `dotnet`, and build scripts from the repository root (`ScrcpyDex/`).
- Do not duplicate top-level directories or leave loose release archives (`*.zip`, `*.exe`, `*.deb`, `*.AppImage`) in the repository root or source folders; distribution outputs belong strictly under `publish/` (ignored by `.gitignore`).

### 2.2 .NET SDK Resolution on Windows
- If `dotnet` is not on the active PowerShell session `PATH`, invoke the user-local host installation directly:
  ```powershell
  & "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
  ```

### 2.3 File Locks During Live GUI Testing (`MSB3026` / `MSB3027`)
- During pair programming or interactive testing, `ScrcpyDex.App.exe` may remain open and lock `ScrcpyDex.App.exe` or `ScrcpyDex.Core.dll`.
- If `dotnet build` fails with `MSB3026` or `MSB3027`:
  1. **Never kill the user's running application process.**
  2. Validate compilation with `/t:Compile`:
     ```powershell
     & "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" build src/ScrcpyDex.App/ScrcpyDex.App.csproj /t:Compile --nologo
     ```
  3. Or build to an isolated temporary output directory (`-o <temp>`) and run unit tests against `tests/ScrcpyDex.Core.Tests/ScrcpyDex.Core.Tests.csproj`.

### 2.4 Process Scoping
- Never run blanket process termination commands (`taskkill /F /IM scrcpy.exe`, `pkill scrcpy` on the host), as unrelated Android/ADB sessions may be running on the machine. Always scope termination to managed child PIDs.

### 2.5 Privacy & Data Minimization
- Never commit or document real hardware serial numbers, IMEIs, MAC addresses, private/public IP addresses, or physical host usernames. Always use synthetic placeholders such as `R5CW123456`, `<DEVICE_SERIAL>`, `<HOST_IP>`, and `<USERNAME>`.

---

## 3. Build & Packaging Pipelines

### 3.1 Building the On-Device Java Server (`server/build-server.ps1`)
Whenever modifying any `.java` file under `server/src/`:
```powershell
cd server
.\build-server.ps1
```
- Compiles `.java` sources with `javac` (Java 8 bytecode against `android.jar` API 34).
- Converts `.class` files to Dalvik bytecode (`classes.dex`) using Android SDK `d8`.
- Produces `server/scrcpydex-server.jar` (~13 KB).

### 3.2 Building the .NET Solution (GUI & CLI)
```powershell
# Build CLI (output: src/ScrcpyDex.Cli/bin/Debug/net8.0/scrcpy-dex.exe)
& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" build src/ScrcpyDex.Cli/ScrcpyDex.Cli.csproj --nologo

# Build Desktop GUI (output: src/ScrcpyDex.App/bin/Debug/net8.0/ScrcpyDex.App.exe)
& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" build src/ScrcpyDex.App/ScrcpyDex.App.csproj --nologo
```

### 3.3 Release Distribution Packaging (`packaging/`)
All distribution artifacts (`*.zip`, `*.exe`, `*.deb`, `*.AppImage`) must reside under `publish/` (git-ignored) and never be committed:
- **Windows Release (`packaging/windows/build-release.ps1`)**: Publishes `win-x64` binaries and bundles `scrcpydex-server.jar` under `publish/`.
- **Linux Debian Package (`packaging/linux/build-deb.sh`)**: Builds `.deb` package with desktop entry (`scrcpydex.desktop`) and udev rules (`51-android.rules`).
- **Linux AppImage (`packaging/linux/appimage/build-appimage.sh`)**: Builds portable `AppImage`.

---

## 4. Automated Unit Test Suite (`ScrcpyDex.Core.Tests`)

Located at `tests/ScrcpyDex.Core.Tests/`, the xUnit suite contains **206 unit tests** validating core logic without requiring a physical device:

```powershell
& "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe" test tests/ScrcpyDex.Core.Tests/ScrcpyDex.Core.Tests.csproj --nologo
```

| Test File | Subsystem Tested | Key Validations |
| :--- | :--- | :--- |
| **`DeviceCapabilityTests.cs`** | `SamsungDeviceModelResolver`, `DeviceCapability`, `DeviceInfo` | 3-tier classification (`SamsungDeX`, `SamsungMirrorOnly` for Galaxy A/M/Z Flip, `GenericMirrorOnly` for Xiaomi/Pixel/Motorola), marketing name formatting, and `"?"` frame fallback. |
| **`AdbDeviceTrackerTests.cs`** | `AdbDeviceTracker` | Long (`track-devices-l`) and short format parsing, multi-device lists, `unauthorized` state, and known Samsung model resolution. |
| **`AdbWirelessTests.cs`** | `QrCodeMatrixGenerator`, `MdnsPacketParser`, `WirelessPairingService`, `AdbService` | Version 2 QR matrix generation for ADB pairing, mDNS packet parsing (`_adb-tls-pairing._tcp` / `_adb-tls-connect._tcp`), TLS endpoints, and USB-to-Wi-Fi transition. |
| **`AdbServiceTests.cs`** | `AdbService` | `ParseDeXDisplayId` (5 regex formats), `SetDisplaySizeAsync`/`SetDisplayDpiAsync` safety guards, and sibling `adb` resolution from `scrcpy` path. |
| **`EnvironmentDoctorServiceTests.cs`** | `EnvironmentDoctorService`, `DiagnosticReport` | `Pass`/`Warning`/`Error` counts, custom `adb` checks, and execution of the 3 cross-platform checks. |
| **`SessionStateMachineTests.cs`** | `SessionStateMachine` | All valid and invalid transitions across 7 states and 9 triggers, thread safety, and `EmergencyHaltAsync`. |
| **`NonBlockingProcessStreamTests.cs`** | `NonBlockingProcessStream` | Async `stdout`/`stderr` pumping and 3-tier `ClassifyLogLevel` classification (`Info` for `file pushed`/`MB/s` on `stderr`, `Warning`, `Error`). |
| **`ScrcpyExecutionServiceTests.cs`** | `ScrcpyExecutionService` | CLI argument generation (`--display-id`, `--mouse=uhid`, Windows/Linux `--render-driver` negotiation, `--max-size`, `--record`). |
| **`LocalizationTests.cs`** | `LocalizationManager`, `LocalizationValidator`, `.resx` files | Strict 1:1 key parity across all 6 languages (`en`, `pt-BR`, `es`, `de`, `fr`, `zh-Hans`), no empty translations, and runtime culture switching (21 tests). |
| **`PlatformLifetimeManagerTests.cs`** | `WindowsJobObjectLifetimeManager`, `LinuxProcessLifetimeManager` | Process binding and lifecycle containment contracts. |
| **`BoundedRingBufferTests.cs`** | `BoundedRingBuffer<T>` | Circular overwrite and thread-safe snapshot reads. |
| **`PlatformPathsTests.cs`** & **`ScrcpyPathResolverTests.cs`** | `PlatformPaths`, `ScrcpyPathResolver` | OS config directory paths and resolution of `scrcpy`, `adb`, and `scrcpydex-server.jar`. |
