# 04 — Compatibility Detection & Dual-Mode Flow

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [03 - ADB Transport, Device Tracking & Resilience](./03-adb-transport-tracking-and-resilience.md), [09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference](./09-desktop-ui-design-system-and-cli.md)

---

## 1. Motivation & Design Goal

Originally, ScrcpyDeX assumed every connected Android device was a DeX-capable Samsung Galaxy phone, prefixing `"Samsung"` onto unknown model codes and showing `"GALAXY"` in the device frame. Non-Samsung devices (such as a Xiaomi Redmi Note 8) were mislabeled as `"Samsung Redmi Note 8"`.

To handle any Android device consistently, ScrcpyDeX uses a **3-Tier Capability Classification** (`DeviceCapability.cs` and `SamsungDeviceModelResolver.cs`) driving an **Adaptive Dual-Mode Flow**:
1. **Samsung DeX Mode (`DeviceCapability.SamsungDeX`)**: Full virtual desktop provisioning via `scrcpydex-server.jar` + `scrcpy` attached to the allocated DeX virtual display ID.
2. **Screen Mirroring Mode (`DeviceCapability.SamsungMirrorOnly` and `DeviceCapability.GenericMirrorOnly`)**: Skips pushing `scrcpydex-server.jar` and launches `scrcpy` directly on **Display `0`** (the device's physical main screen), retaining all resolution, FPS, bitrate, codec, audio, MP4 recording, and UHID mouse/keyboard controls.

---

## 2. Three-Tier Capability Enum (`DeviceCapability.cs`)

Defined in `src/ScrcpyDex.Core/Models/DeviceCapability.cs`:

| Enum Value | Target Hardware | `IsSamsung` | `IsDexSupported` | Frame Fallback | Session Execution Flow |
| :--- | :--- | :---: | :---: | :---: | :--- |
| **`SamsungDeX`** | Galaxy S (S8–S26), Note (8–20), Z Fold (1–8), Tab S (S4–S9) | `true` | `true` | Model / `"DeX"` | Pushes `scrcpydex-server.jar` -> streams virtual display ID $N$. |
| **`SamsungMirrorOnly`** | Galaxy A (`SM-A*`), Galaxy M (`SM-M*`), Galaxy F (`SM-E*`), Galaxy Z Flip (`SM-F7*`) | `true` | `false` | `"?"` (or `"GALAXY"` in `FrameLabel`) | Skips JAR deployment -> mirrors physical Display `0`. |
| **`GenericMirrorOnly`** | Xiaomi, Redmi, POCO, Google Pixel, Motorola, OnePlus, ASUS, Sony, etc. | `false` | `false` | `"?"` | Skips JAR deployment -> mirrors physical Display `0`. |

> [!IMPORTANT] Why Galaxy Z Flip is `SamsungMirrorOnly`
> Unlike the Galaxy Z Fold series (`SM-F9*`), Samsung disables the DeX desktop launcher and Wireless DeX subsystem on the Galaxy Z Flip family (`SM-F700` through `SM-F741`). `SamsungDeviceModelResolver.IsDeXSupportedSamsungModel` explicitly excludes `SM-F7*` prefixes so Z Flip devices enter Screen Mirroring Mode immediately without waiting for a non-existent virtual display.

---

## 3. Classification Logic (`SamsungDeviceModelResolver.cs`)

```mermaid
flowchart TD
    Start["Input: rawModel, manufacturer"] --> CheckSamsung{"IsSamsungDevice(rawModel, manufacturer)?"}

    CheckSamsung -- "false\n(e.g. Xiaomi, Pixel, Motorola)" --> Generic["DeviceCapability.GenericMirrorOnly\n- MarketingName: '<Brand> <Model>'\n- FrameLabel: '?'"]

    CheckSamsung -- "true\n(manufacturer=='samsung' or SM-* / Galaxy)" --> CheckDex{"IsDeXSupportedSamsungModel(rawModel)?"}

    CheckDex -- "false\n(SM-A*, SM-M*, SM-E*, SM-F7* Z Flip)" --> SamMirror["DeviceCapability.SamsungMirrorOnly\n- MarketingName: 'Samsung Galaxy ...'\n- IsDexSupported: false"]

    CheckDex -- "true\n(SM-S*, SM-G9*, SM-N*, SM-F9*, SM-X*, SM-T8/T9*)" --> SamDex["DeviceCapability.SamsungDeX\n- MarketingName: 'Samsung Galaxy ...'\n- IsDexSupported: true"]
```

### 3.1 `IsSamsungDevice(string? rawModel, string? manufacturer)`
1. When `manufacturer` is present:
   - Returns `true` if `manufacturer.Equals("samsung", StringComparison.OrdinalIgnoreCase)`.
   - Returns `false` if `manufacturer` belongs to another vendor (e.g., `"Xiaomi"`, `"Google"`, `"motorola"`) and `rawModel` does not start with `"SM-"`.
2. When `manufacturer` is not yet populated (such as on the immediate `adb track-devices-l` push before `getprop ro.product.manufacturer` resolves):
   - Normalizes underscores to hyphens (`NormalizeModelCode`) and checks whether the code starts with `"SM-"`, `"SEC_"`, or contains `"Galaxy"`.

### 3.2 `IsDeXSupportedSamsungModel(string? rawModel)`
Evaluates normalized Samsung model prefixes:
- **Explicit Exclusion**: `SM-F7*` (Galaxy Z Flip 1–6) returns `false`.
- **Galaxy S Family**: `SM-S9*` (S22–S26), `SM-S7*` (S23 FE / S24 FE), `SM-G95*` (S8), `SM-G96*` (S9), `SM-G97*` (S10), `SM-G98*` (S20), `SM-G99*` (S21), `SM-G78*` (S20 FE), `SM-G77*` (S10 Lite), `SM-G89*` (S8 Active) -> `true`.
- **Galaxy Note Family**: `SM-N*` (Note 8 to Note 20) -> `true`.
- **Galaxy Z Fold Family**: `SM-F9*` (Z Fold 1 to Z Fold 8) -> `true`.
- **Galaxy Tab S Family**: `SM-X*` (Tab S8 / S9), `SM-T8*`, `SM-T9*`, `SM-T72*` -> `true`.
- All other models (including `SM-A*`, `SM-M*`, `SM-E*`) return `false`.

### 3.3 Marketing Name & Frame Label Resolution
- **Non-Samsung Devices (`!IsSamsungDevice`)**:
  - `FormatManufacturer(manufacturer)` standardizes brand casing (`"xiaomi"` -> `"Xiaomi"`, `"motorola"` -> `"Motorola"`, `"oneplus"` -> `"OnePlus"`, `"asus"` -> `"ASUS"`).
  - If `rawModel` does not already begin with the brand name, concatenates manufacturer + model (e.g., `ResolveMarketingName("Redmi Note 8", "Xiaomi")` -> `"Xiaomi Redmi Note 8"`).
  - `ResolveFrameLabel` returns `"?"`.
- **Samsung Devices (`IsSamsungDevice`)**:
  - Maps known model prefixes (`SM-S911` -> `"Samsung Galaxy S23"`, `SM-F946` -> `"Samsung Galaxy Z Fold 5"`, `SM-A546B` -> `"Samsung Galaxy A (SM-A546B)"`).

---

## 4. GUI & CLI Adaptation in Mirroring Mode

When `SelectedDevice.IsDexSupported == false` (`IsMirroringMode == true`):
1. **Desktop GUI (`MainWindowViewModel.cs` and `MainWindow.axaml`)**:
   - The primary action button binds to `StartSessionButtonText`, switching from `Action_StartSession` (*"Start DeX Session"*) to `Action_StartMirroring` (*"Start Screen Mirroring"*).
   - An amber badge (`#2D2214` background, `#F59E0B` text) bound to `IsMirroringMode` displays `Device_NonDexNotice` (*"Mirroring Mode (No DeX)"*) next to the hardware code.
   - The frame fallback text (`DeviceFrameFallbackText`) displays `"?"` when no device-specific illustration exists.
   - `StartSessionAsync` skips `DeployAndActivateDeXAsync` and calls `ScrcpyExecutionService.StartAsync` with `effectiveDisplayId = 0`.
   - `PerformFullTeardownAsync` skips `StopDeXSessionAsync(serial)` on stop, terminating only the host `scrcpy` process.
2. **Command-Line Interface (`StartCommand.cs`)**:
   - `scrcpy-dex start` inspects `devInfo.IsDexSupported`. When `false`, prints:
     `Notice: Device '<MarketingName>' does not support Samsung DeX. Starting standard screen mirroring on Display 0...`
   - Launches `scrcpy` targeting `displayId = 0` and skips `StopDeXSessionAsync` during cleanup.
