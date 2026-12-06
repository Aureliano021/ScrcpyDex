# 08 — Configuration Persistence & Localization Engine

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md), [09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference](./09-desktop-ui-design-system-and-cli.md), [10 - Contributor, Agent, Build & Testing Guide](./10-contributor-agent-build-and-testing-guide.md)

---

## 1. Atomic Configuration Persistence (`AtomicJsonConfigRepository<T>`)

To prevent `settings.json` corruption during power loss or abrupt process termination, `ScrcpyDex.Core/Configuration/AtomicJsonConfigRepository.cs` implements a two-phase atomic write-and-swap protocol protected by a `SemaphoreSlim(1, 1)` lock:

```mermaid
sequenceDiagram
    autonumber
    participant Caller as MainWindowViewModel / ConfigCommand
    participant Repo as AtomicJsonConfigRepository<ScrcpyDeXSettings>
    participant FS as File System (NTFS / ext4)

    Caller->>Repo: SaveAsync(settings)
    Repo->>Repo: WaitAsync(_fileLock)
    Repo->>FS: Opens "settings.json.tmp" (FileOptions.WriteThrough | Asynchronous)
    Repo->>FS: JsonSerializer.SerializeAsync + FlushAsync()
    alt "settings.json" Already Exists
        Repo->>FS: File.Replace("settings.json.tmp", "settings.json", "settings.json.bak")
    else Initial Write
        Repo->>FS: File.Move("settings.json.tmp", "settings.json")
    end
    Repo->>Repo: Release(_fileLock)
```

### Automatic Recovery on Load (`LoadAsync`)
When `LoadAsync()` executes:
1. Attempts to deserialize the primary file `_filePath` (`settings.json`).
2. If `settings.json` is corrupted or unreadable (`JsonException` / `IOException`), automatically attempts to load `_backupFilePath` (`settings.json.bak`).
3. If the backup is valid, restores `settings.json.bak` over `settings.json` and returns the recovered settings.
4. If neither exists or both are invalid, instantiates defaults via `new T()` and persists them immediately.

---

## 2. Configuration Schema (`ScrcpyDeXSettings.cs` & `IPlatformPaths.cs`)

### 2.1 Default OS Paths (`DefaultPlatformPaths`)
The base configuration directory is resolved by `DefaultPlatformPaths.Instance.GetConfigDirectory()` (`src/ScrcpyDex.Core/Platform/IPlatformPaths.cs`) and combined with `"settings.json"`:
- **Windows**: `%APPDATA%\ScrcpyDeX\settings.json`
- **Linux / macOS**: `$XDG_CONFIG_HOME/scrcpydex/settings.json` (falling back to `~/.config/scrcpydex/settings.json`)

*(Note on repository templates: `config/settings.json` [template with `version: "2.1.0"` and `bitrate: 24000000`] and `config/settings.schema.json` in the repository are static templates packaged by `packaging/windows/build-release.ps1`; at runtime, both GUI and CLI read and write strictly to the user profile directories above unless `--config <path>` is passed explicitly via CLI.)*

### 2.2 Typed Configuration Hierarchy (`ScrcpyDeXSettings`)
- **Root Properties (`ScrcpyDeXSettings`)**:
  - `Version` (`"2.0"`), `Language` (ISO culture code, default `"en"`; supports `"pt-BR"`, `"es"`, `"de"`, `"fr"`, `"zh-Hans"`).
- **`DisplaySection` (`Display`)**:
  - `Resolution` (`"1920x1080 (FHD)"`; accepts presets, `"Native Screen Resolution"` / `"native"`, `"Custom"`, or `"WxH"` dimensions), `Width` (`1920`), `Height` (`1080`), `Dpi` (`160` — applied to the DeX virtual display via `wm density <dpi> -d <displayId>`, with automatic migration of legacy unconfigured `320` from `1.0`/`1.1`), `Fps` (`30`), `Bitrate` (`8000000`), `Codec` (`"h264"`, `"h265"`, `"av1"`), `WindowMode` (`"normal"`, `"borderless"`, `"fullscreen"`), `RenderDriver` (`"auto"`, `"direct3d11"`, `"direct3d"`, `"opengl"`, `"vulkan"`, `"software"`), `RecordFile`.
- **`AudioSection` (`Audio`)**:
  - `Enabled` (`true`), `BufferMs` (`50`).
- **`InputSection` (`Input`)**:
  - `MouseDriver` (`"uhid"`, `"sdk"`, `"aoa"`, or `"disabled"`), `ReleaseKey` (`"LeftAlt"`), `ForwardGamepad` (`false`), `ForwardShortcuts` (`false`).
- **`DeviceSection` (`Device`)**:
  - `TurnScreenOff` (`false`), `StayAwake` (`false`), `AutoConnect` (`false`).
- **`PathsSection` (`Paths`)**:
  - `ScrcpyPath`, `AdbPath` (validated on load in `ApplyLoadedSettings` and in `ScrcpyPathResolver` via `IsValidCustomScrcpyPath`/`IsValidCustomAdbPath` to prevent recursive execution or loading arbitrary/self-host binaries).
- **`UiSection` (`Ui`)**:
  - `Theme` (`"dark"`), `StartMinimized` (`false`), `ShowLogPanel` (`true`).

---

## 3. Runtime Localization Engine (`Localization/`)

Located under `src/ScrcpyDex.Core/Localization/`:
- `ILocalizationService.cs`: Contract for culture switching, key lookup, and `LanguageChanged` notifications.
- `LocalizationManager.cs`: Singleton implementing `INotifyPropertyChanged` with indexer `public string this[string key] => GetString(key)`.
- `LocalizationValidator.cs`: Reflective and XML validator inspecting translation integrity across all cultures.
- `Strings.Designer.cs`: Strongly-typed properties bound to `ResourceManager("ScrcpyDex.Core.Localization.Strings")`.

### 3.1 Supported Languages (6 Cultures)
1. **English (`Strings.resx`)** — Canonical default and fallback language.
2. **Portuguese - Brazil (`Strings.pt-BR.resx`)**
3. **Spanish (`Strings.es.resx`)**
4. **German (`Strings.de.resx`)**
5. **French (`Strings.fr.resx`)**
6. **Simplified Chinese (`Strings.zh-Hans.resx`)**

### 3.2 Hot-Swapping Language Without Restart
In Avalonia XAML (`MainWindow.axaml`), UI strings bind directly to the `LocalizationManager.Instance` indexer:
```xml
<TextBlock Text="{Binding [Action_StartSession], Source={x:Static loc:LocalizationManager.Instance}}" />
```
When the user selects a new language, `LocalizationManager.Instance.SetCulture(cultureCode)` updates `CurrentCulture`, `CultureInfo.CurrentCulture`, and `CultureInfo.CurrentUICulture` and raises `PropertyChanged("Item[]")`, refreshing XAML bindings immediately. Alongside this, `MainWindowViewModel.SetLanguageInternal` re-evaluates derived properties and idle `SessionStatusText` values (such as `Status_FoundDevices`) to avoid stale text from the previous language.

### 3.3 Strict 1:1 Parity Invariant
> [!WARNING] Mandatory Rule for Contributors & AI Agents
> Every user-facing key added or modified in `Strings.resx` **must** include:
> 1. A matching strongly-typed property in `Strings.Designer.cs`.
> 2. Equivalent translations in `Strings.pt-BR.resx`, `Strings.es.resx`, `Strings.de.resx`, `Strings.fr.resx`, and `Strings.zh-Hans.resx`.
>
> `LocalizationTests.cs` runs 21 automated tests enforcing that no key is missing, empty, or mismatched across cultures.
