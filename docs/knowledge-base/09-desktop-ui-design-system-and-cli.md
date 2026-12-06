# 09 — Desktop UI Architecture (Avalonia MVVM), Design System & CLI Reference

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [04 - Compatibility Detection & Dual-Mode Flow](./04-compatibility-detection-and-dual-mode.md), [05 - Session Lifecycle & Deterministic State Machine](./05-session-lifecycle-and-state-machine.md), [08 - Configuration Persistence & Localization Engine](./08-configuration-persistence-and-localization.md), [10 - Contributor, Agent, Build & Testing Guide](./10-contributor-agent-build-and-testing-guide.md)

---

## 1. Desktop GUI Overview (`ScrcpyDex.App`)

`ScrcpyDex.App` is a cross-platform desktop application (.NET 8) built with **Avalonia UI**, **CommunityToolkit.Mvvm**, and compiled bindings enabled by default (`<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`).

The interface follows the **Precision Instrument Charcoal & Orange** visual identity and runs as a standard taskbar window (`ShowInTaskbar="True"`, `680x390`, `CanResize="False"`, `SystemDecorations="None"`, `TransparencyLevelHint="AcrylicBlur"` with `#CC0E0E12` on Windows and `#E00E0E12` fallback with `Transparent` on Linux).

---

## 2. Design System Architecture (`src/ScrcpyDex.App/Styles/`)

The visual system applies an **85 / 10 / 5** color discipline (dark charcoal surfaces dominate the window, typography and telemetry data are monochromatic, and `#FF7A00` orange highlights only the primary action and active states), structured across three modular resource dictionaries loaded in `App.axaml`:

```mermaid
flowchart LR
    App["App.axaml"] --> TC["Styles/ThemeColors.axaml\n(Charcoal + Orange #FF7A00 Palette)"]
    App --> TI["Styles/ThemeIcons.axaml\n(SVG StreamGeometries)"]
    App --> TCtrl["Styles/ThemeControls.axaml\n(Buttons, Cards, Dropdowns, Switches)"]
    TC --> MW["Views/MainWindow.axaml"]
    TC --> CW["Views/ConsoleWindow.axaml"]
    TI --> MW
    TCtrl --> MW
    TCtrl --> CW
```

### 2.1 Surface Palette & Tokens (`ThemeColors.axaml`)

| Category | Resource Key (`Brush` / `Color`) | Hex Value | UI Application |
| :--- | :--- | :--- | :--- |
| **Compact Window Background** | `ThemeWindowBackgroundBrush` | `#CC0E0E12` | Translucent layer over `AcrylicBlur` on Windows (`CornerRadius="14"`); `#E00E0E12` fallback on Linux for contrast |
| **Solid Canvas** | `ThemeCanvasSolidBrush` | `#0E0E12` | Main background of dedicated `ConsoleWindow` |
| **Stage / Fallback Frame** | `ThemeStageDiscBrush` | `#121217` | Minimalist frame when no device PNG asset is available |
| **Recessed Well / Track** | `ThemeWellBackgroundBrush` | `#111115` | Log terminal background, text inputs, and off-state switch tracks |
| **Card Surface** | `ThemeCardBackgroundBrush` | `#16161C` | Telemetry card and section cards inside Settings and FAQ |
| **Elevated Surface** | `ThemeCardElevatedBrush` | `#1B1B22` | Header status pill and model-code badges |
| **Control Surface** | `ThemeControlBackgroundBrush` | `#24242C` | Secondary buttons (`SCAN`), `ComboBox` selectors, and top circular icon buttons |
| **Control Hover** | `ThemeControlHoverBrush` | `#292932` | `:pointerover` state on buttons and dropdowns |
| **Outer Window Border** | `ThemeOuterBorderBrush` | `#33333C` | `1px` outline around compact window and header pills |
| **Card Border** | `ThemeBorderSubtleBrush` | `#2B2B33` | `1px` outline on `#16161C` cards and `#111115` wells |
| **Control Border** | `ThemeControlBorderBrush` | `#35353E` | `1px` outline on buttons, switches, and `ComboBox` controls |
| **Primary Text** | `ThemeLabelPrimaryBrush` / `Bright` | `#F5F5F7` / `#D0D0D7` | Titles, tabular telemetry values, and active controls |
| **Secondary Text** | `ThemeLabelSecondaryBrush` | `#86868B` | Uppercase micro-labels (`LetterSpacing="0.8"`) and subtitles |
| **Base Accent (Orange)** | `ThemeAccentOrangeBrush` / `Border` | `#FF7A00` / `#FF9A3D` | Primary button (`Start Session`), active switches, dropdown selection, active status |
| **Warning / Error** | `ThemeSystemOrangeBrush` / `Red` | `#FFAA00` / `#FF453A` | Diagnostic warnings, `Stop Session` button, and critical error overlay |

### 2.2 Core Controls (`ThemeControls.axaml`)

- **`Button.btn-primary`**: Primary session action (*Start DeX Session* / *Start Screen Mirroring*). `#FF7A00` background, `#FF9A3D` border, `CornerRadius="14"`.
- **`Button.btn-secondary`**: Neutral actions (*Scan*, *Retry*, *Settings*). `#24242C` background, `#35353E` border, `CornerRadius="14"`.
- **`Button.btn-destructive`**: Session stop (*Stop Session*). `#2A1717` background, `#FF453A` border, `CornerRadius="14"`.
- **`Button.circle-icon`**: `26x26px` circular header buttons (`CornerRadius="13"`, `#24242C`, `#35353E` border) for *Settings*, *Minimize*, and *Close*.
- **`Button.pill-button`**: Pill buttons (`Height="26"`, `CornerRadius="13"`) for internal navigation (*Back*, *Console ↗*, *FAQ & Doctor*, *Browse*).
- **`ComboBox.dex-combobox`**: Compact dropdowns opening only on click (`#24242C`, `#35353E` border, `CornerRadius="9"`, `#FF7A00` selection).
- **`ToggleSwitch.dex-switch`**: Compact toggle switch (`38x20px`, `CornerRadius="11"`) transitioning between `#111115` (off) and `#FF7A00` (on).

---

## 3. Window Model & Navigation (`MainWindow` + `ConsoleWindow`)

```mermaid
flowchart TD
    subgraph MW ["MainWindow (680x390, Fixed, AcrylicBlur #CC0E0E12 Windows / #E00E0E12 Linux)"]
        Header["Draggable Header: SCRCPYDEX + Status | Status Pill + [Settings] [Min] [Close]"]

        subgraph Views ["Main Content Area (In-Place Sub-Views)"]
            DeviceView["1. Main Device View\n- Left: Vector Device PNG (no divider line)\n- Right: Model Name + Dropdown + Start/Stop & Scan + Telemetry Card (BAT, TEMP, LINK, LAT)"]
            SettingsView["2. In-Window Settings View (ScrollViewer AllowAutoHide)\n- Top header hides status pill and swaps gear icon for Back\n- Sub-header: CONFIGURATION | CONSOLE / FAQ\n- Cards: Display & Encoder | Session & Input | System & Binaries"]
            FaqView["3. In-Window FAQ & Diagnostics Sub-View (ScrollViewer AllowAutoHide)\n- Top header swaps gear icon for Settings Back\n- Sub-header: FAQ & DIAGNOSTICS | CHECK ENV\n- Doctor summary + Search + Categories + Accordion"]
        end

        ErrorOverlay["Critical Error Overlay (ZIndex=200, #E60C0C10)\nCovers window when scrcpy/adb/server.jar missing or SessionState.Error\nActions: LOCATE SCRCPY | LOCATE ADB | RETRY | SETTINGS | CONSOLE | DISMISS"]
    end

    CW["ConsoleWindow (700x460, Resizable, #0E0E12)\nDedicated native window for real-time logs (Copy CLI, Copy Logs, Clear)"]

    SettingsView -->|CONSOLE| CW
    ErrorOverlay -->|CONSOLE| CW
```

### 3.1 Main Device View (`IsMainDeviceViewVisible`)
- **Left Column (`168px`)**: Displays the authored PNG vector device illustration (`DeviceImage`, under `Assets/Devices/` in the Charcoal & Orange theme `#121217`/`#2B2B33`/`#FF7A00`, free of third-party logos or promo text) without a separating border line. When no device is connected (`IsQrPairingVisible`), the device frame displays the **Wireless Connection** panel with a locally generated QR code (`QrCodeMatrixGenerator` + `QrCodeBitmapRenderer`), mDNS pairing status (`WirelessPairingStatusText`), and an interactive *"How to connect via QR Code"* helper with a button to regenerate the QR code. When a connected device has no specific PNG, it displays the fallback frame (`#121217`, `#2B2B33` border).
- **Right Column (`*`)**:
  1. **Title & Selector**: Marketing name (`DeviceDisplayName`), model code (`DeviceModelCode`), `MIRROR` badge in mirroring mode, SoC/GPU summary (`HardwareModelDisplay`), and device `ComboBox`. `DeviceInfo` inherits `ObservableObject` (`CommunityToolkit.Mvvm`) so `EnrichUnknownDevicesAsync` updates the real model name in-place without reloading the collection.
  2. **Action Row (`44px`)**: Primary `Start` button (showing a 3-dot `loading-dot-1..3` indicator during `IsStarting` before `scrcpy` opens, switching to `Stop` when `IsStreaming`) next to the `108px` `Rescan` slot. When the selected device is connected over USB (`ShowWifiTransitionButton`), `Rescan` smoothly shrinks to `51px` (`rescan-morph`, icon-only) and reveals the Wi-Fi button (`51px`, `wifi-swap-btn`) to trigger USB-to-TCP/IP transition (`SwitchToWirelessCommand`).
  3. **Single Telemetry Card (`#16161C`, `CornerRadius="14"`)**: Groups the `TELEMETRY` header, the central `WIRELESS CONNECTION` badge with an animated orange border (`wireless-telemetry`) when `IsWirelessConnection` is true, the active mode (`SAMSUNG DEX` / `SCREEN MIRROR`) on the right, and 4 tabular columns (`BATTERY`, `TEMP`, `USB LINK`, `LATENCY`) using `FontFeatures="+tnum"`.
  4. **Wireless Flow Overlays**: During USB-to-Wi-Fi transition, displays the *"Unplug the USB cable"* overlay (`IsUnplugUsbPromptVisible`, single `RevertToWiredCommand` button, auto-closing once USB unplugs); when connected over unencrypted legacy `:5555` TCP/IP (`IsNonTlsWarningVisible`), shows a dismissible notice.

### 3.2 In-Window Settings View (`IsSettingsOpen`)
Opens inside `MainWindow` (`680x390`) when clicking the gear icon, preserving window dimensions:
- **Header & Sub-Bar**: In the top bar, the status pill hides and the gear button swaps to `← BACK` (via `top-header-swap` transition) beside Minimize and Close. The sub-bar displays `CONFIGURATION` on the left and `CONSOLE ↗` (neutral `#D0D0D7` icon) + `FAQ` (`MinWidth="58"`, aligned with Minimize/Close) on the right. The `ScrollViewer` uses `AllowAutoHide="True"` so card right edges align cleanly with the top bar.
- **Scrollable Cards**:
  - **Display & Encoder**: `ComboBox` controls for Resolution (including custom `CustomWidth x CustomHeight`), DPI, Frame Rate (FPS), Video Codec, Render Driver, and Bitrate.
  - **Session & Input**: Mouse/input driver dropdown (`UHID`, `SDK`, `AOA`, `Disabled`) and switches for *Turn Screen Off*, *Forward Shortcuts* (off by default), *Stay Awake* (off by default), *Low Latency Audio* (on by default, synced bidirectionally with `settings.Audio.Enabled`), and *Launch in Fullscreen*.
  - **System & Binaries**: Language dropdown (6 cultures with 1:1 parity via `LocalizationManager.Instance`), `ScrcpyPathDisplay` / `AdbPathDisplay`, and manual binary pickers.

### 3.3 Full-Window Critical Error Overlay (`IsCriticalErrorOverlayVisible`)
When a required binary is missing (`!IsScrcpyDetected`, `!IsAdbDetected`, `HasDoctorErrors`), the session enters `SessionState.Error`, or a session error is persisted in `LastSessionError`, a translucent dark overlay (`#E60C0C10`, `ZIndex="200"`) covers the main window with direct remediation actions (*Locate scrcpy*, *Locate adb*, *Retry*, *Settings*, *Console ↗*, *Dismiss*). `LastSessionError` keeps the last execution failure visible even after automatic teardown transitions `Error -> Idle`, clearing only on dismiss, environment recheck, or starting a new session.

### 3.4 Dedicated Console Window (`Views/ConsoleWindow.axaml`)
Standalone resizable window (`700x460`, `#0E0E12` background) managed as a single instance by `MainWindow.OpenOrActivateConsoleWindow()`. Renders the real-time diagnostic stream inside a continuous `<SelectableTextBlock>` driven by `Inlines` (`Run` + `LineBreak`), paired with *Copy CLI*, *Copy Logs*, and *Clear* actions.

---

## 4. Command-Line Interface Reference (`ScrcpyDex.Cli`)

`ScrcpyDex.Cli` builds the `scrcpy-dex` (`scrcpy-dex.exe` on Windows) binary sharing `ScrcpyDex.Core` with the desktop GUI.

| Subcommand | Class | Description & Key Flags |
| :--- | :--- | :--- |
| **`start`** | `StartCommand.cs` | Starts a Samsung DeX session (or Display `0` screen mirroring if unsupported). Supports `--serial`, `--resolution`, `--dpi`, `--fps`, `--bitrate`, `--codec`, `--fullscreen`, `--borderless`, `--render-driver`, `--mouse`, `--no-audio`, `--record`. |
| **`stop`** | `StopCommand.cs` | Stops active `scrcpy` and `scrcpydex-server.jar` sessions on host and device, restoring the mobile display. |
| **`status`** | `StatusCommand.cs` | Displays connected device state, active DeX virtual display ID (via `dumpsys display`), and session readiness. |
| **`devices`** | `DevicesCommand.cs` | Lists all ADB devices with resolved marketing name, model code, manufacturer, Android/One UI version, and capability (`SamsungDeX`, `SamsungMirrorOnly`, `GenericMirrorOnly`). |
| **`doctor`** | `DoctorCommand.cs` | Runs full environment diagnostics: checks `adb`, `scrcpy` (`>= 2.4`), `scrcpydex-server.jar`, Linux udev/`/dev/uhid` permissions, and device compatibility. |
| **`config`** | `ConfigCommand.cs` | Lists, queries, updates, or prints the path of persisted `settings.json` (`scrcpy-dex config list`, `get <key>`, `set <key> <value>`, `path`). |
| **`test`** | `TestCommand.cs` | Runs automated ADB connectivity and display-detection self-tests. |
