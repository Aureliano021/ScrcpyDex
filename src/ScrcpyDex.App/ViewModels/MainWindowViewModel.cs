// Copyright 2026 Aureliano Peixoto and ScrcpyDeX Contributors
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScrcpyDex.App.Models;
using ScrcpyDex.App.Services;
using ScrcpyDex.Core.Adb;
using ScrcpyDex.Core.Collections;
using ScrcpyDex.Core.Configuration;
using ScrcpyDex.Core.Diagnostics;
using ScrcpyDex.Core.IO;
using ScrcpyDex.Core.Lifecycle;
using ScrcpyDex.Core.Localization;
using ScrcpyDex.Core.Platform;
using ScrcpyDex.Models;
using ScrcpyDex.Services;

namespace ScrcpyDex.App.ViewModels
{
    /// <summary>
    /// ViewModel for the main application window.
    /// Manages device state, video/audio configuration, scrcpy process execution, and live diagnostic logs.
    /// </summary>
    public partial class MainWindowViewModel : ObservableObject, IDisposable
    {
        private readonly IAdbService _adbService;
        private readonly ISessionStateMachine _stateMachine;
        private readonly IScrcpyExecutionService _executionService;
        private readonly IWirelessPairingService _wirelessPairingService;
        private readonly AtomicJsonConfigRepository<ScrcpyDeXSettings> _configRepo;
        private readonly AdbDeviceTracker _deviceTracker;
        private readonly DiagnosticLogService _diagnosticLog = new();
        private readonly SemaphoreSlim _sessionLock = new SemaphoreSlim(1, 1);
        private IStorageProvider? _storageProvider;
        private DispatcherTimer? _telemetryTimer;
        private CancellationTokenSource? _pairingCts;
        private readonly ConcurrentDictionary<string, string> _hardwareSerialCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _disconnectedDuplicates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _knownTlsSerials = new(StringComparer.OrdinalIgnoreCase);
        private string? _pendingUnplugUsbSerial;
        private string? _pendingUnplugWirelessSerial;
        private bool _pendingUnplugUsedLegacyTcpIp;
        private bool _hasCompletedInitialScan;
        private bool _isDisposed;
        private int? _savedPointerSpeed;
        private string? _pointerSpeedDeviceSerial;
        private string? _reconnectHardwareSerial;
        private bool _pendingAutoReconnect;
        private bool _userInitiatedStop;

        public Action? OpenConsoleWindowRequested { get; set; }

        #region Observable Properties - Navigation & Overlays

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsMainDeviceViewVisible))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        private bool _isSettingsOpen;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        private bool _isCriticalErrorDismissed;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasCriticalErrorCondition))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorTitle))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        private string? _lastSessionError;

        [ObservableProperty]
        private Bitmap? _pairingQrBitmap;

        [ObservableProperty]
        private string _wirelessPairingStatusText = LocalizationManager.Instance.GetString("Qr_WaitingForScan");

        [ObservableProperty]
        private bool _isQrHelpOpen;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanSwitchToWireless))]
        [NotifyCanExecuteChangedFor(nameof(SwitchToWirelessCommand))]
        private bool _isSwitchingToWireless;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(UnplugUsbPromptDescription))]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        private bool _isUnplugUsbPromptVisible;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(UnplugUsbPromptDescription))]
        private string _unplugUsbTargetSerial = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        private bool _isNonTlsWarningDismissed;

        #endregion

        #region Observable Properties - Device & Session State

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStart))]
        [NotifyPropertyChangedFor(nameof(SelectedDeviceSummary))]
        [NotifyPropertyChangedFor(nameof(HasSelectedDevice))]
        [NotifyPropertyChangedFor(nameof(DeviceDisplayName))]
        [NotifyPropertyChangedFor(nameof(DeviceModelCode))]
        [NotifyPropertyChangedFor(nameof(DeviceFrameLabel))]
        [NotifyPropertyChangedFor(nameof(DeviceSerialDisplay))]
        [NotifyPropertyChangedFor(nameof(ConnectionStatusText))]
        [NotifyPropertyChangedFor(nameof(ConnectionStatusColor))]
        [NotifyPropertyChangedFor(nameof(ConnectionStatusBackground))]
        [NotifyPropertyChangedFor(nameof(ConnectionDetailsText))]
        [NotifyPropertyChangedFor(nameof(HardwareModelDisplay))]
        [NotifyPropertyChangedFor(nameof(HasDeviceImage))]
        [NotifyPropertyChangedFor(nameof(StatusPillText))]
        [NotifyPropertyChangedFor(nameof(StatusBadgeColor))]
        [NotifyPropertyChangedFor(nameof(ModeIndicatorText))]
        [NotifyPropertyChangedFor(nameof(IsDexMode))]
        [NotifyPropertyChangedFor(nameof(IsMirroringMode))]
        [NotifyPropertyChangedFor(nameof(StartSessionButtonText))]
        [NotifyPropertyChangedFor(nameof(DeviceFrameFallbackText))]
        [NotifyPropertyChangedFor(nameof(ShowWifiTransitionButton))]
        [NotifyPropertyChangedFor(nameof(CanSwitchToWireless))]
        [NotifyPropertyChangedFor(nameof(RescanButtonWidth))]
        [NotifyPropertyChangedFor(nameof(IsWirelessConnection))]
        [NotifyPropertyChangedFor(nameof(IsQrPairingVisible))]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        [NotifyCanExecuteChangedFor(nameof(StartSessionCommand))]
        [NotifyCanExecuteChangedFor(nameof(SwitchToWirelessCommand))]
        private DeviceInfo? _selectedDevice;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasDeviceImage))]
        [NotifyPropertyChangedFor(nameof(IsQrPairingVisible))]
        private Bitmap? _deviceImage;

        [ObservableProperty]
        private ObservableCollection<DeviceInfo> _deviceList = new ObservableCollection<DeviceInfo>();

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStart))]
        [NotifyPropertyChangedFor(nameof(CanStop))]
        [NotifyPropertyChangedFor(nameof(IsStarting))]
        [NotifyPropertyChangedFor(nameof(IsStreaming))]
        [NotifyPropertyChangedFor(nameof(StatusBadgeColor))]
        [NotifyPropertyChangedFor(nameof(StatusPillText))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorTitle))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        [NotifyCanExecuteChangedFor(nameof(StartSessionCommand))]
        [NotifyCanExecuteChangedFor(nameof(StopSessionCommand))]
        private SessionState _connectionState = SessionState.Idle;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        private string _sessionStatusText = LocalizationManager.Instance.GetString("Status_IdleReady");

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ScrcpyPathDisplay))]
        private string? _scrcpyPath;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(AdbPathDisplay))]
        private string? _adbPath;

        public string ScrcpyPathDisplay => string.IsNullOrWhiteSpace(ScrcpyPath)
            ? LocalizationManager.Instance.GetString("Ui_AutoDetectPath")
            : ScrcpyPath;

        public string AdbPathDisplay => string.IsNullOrWhiteSpace(AdbPath)
            ? LocalizationManager.Instance.GetString("Ui_AutoDetectPath")
            : AdbPath;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStart))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorTitle))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        [NotifyCanExecuteChangedFor(nameof(StartSessionCommand))]
        private bool _isScrcpyDetected = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanStart))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorTitle))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        [NotifyCanExecuteChangedFor(nameof(StartSessionCommand))]
        private bool _isAdbDetected = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        private string? _statusWarning;

        #endregion

        #region Observable Properties - Environment Doctor

        [ObservableProperty]
        private bool _isDoctorOpen;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasDoctorIssues))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorTitle))]
        [NotifyPropertyChangedFor(nameof(CriticalErrorDescription))]
        private bool _hasDoctorErrors;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasDoctorIssues))]
        private bool _hasDoctorWarnings;

        public bool HasDoctorIssues => HasDoctorErrors || HasDoctorWarnings;

        [ObservableProperty]
        private string _doctorSummaryText = LocalizationManager.Instance.GetString("Doctor_NotRun");

        public ObservableCollection<DiagnosticItem> DoctorItems { get; } = new ObservableCollection<DiagnosticItem>();

        #endregion

        #region Observable Properties - Localization

        [ObservableProperty]
        private string _currentLanguage = "en";

        [ObservableProperty]
        private string _currentLanguageCode = "EN";

        public IReadOnlyList<string> AvailableLanguageOptions { get; } = new[]
        {
            "English (en)",
            "Português (pt-BR)",
            "Español (es)",
            "Français (fr)",
            "Deutsch (de)",
            "简体中文 (zh-Hans)"
        };

        private bool _isSyncingLanguageOption;

        [ObservableProperty]
        private string _selectedLanguageOption = "English (en)";

        partial void OnSelectedLanguageOptionChanged(string value)
        {
            if (_isSyncingLanguageOption || string.IsNullOrWhiteSpace(value)) return;
            string code = value switch
            {
                var s when s.Contains("pt-BR", StringComparison.OrdinalIgnoreCase) => "pt-BR",
                var s when s.Contains("(es)", StringComparison.OrdinalIgnoreCase) => "es",
                var s when s.Contains("(fr)", StringComparison.OrdinalIgnoreCase) => "fr",
                var s when s.Contains("(de)", StringComparison.OrdinalIgnoreCase) => "de",
                var s when s.Contains("zh-Hans", StringComparison.OrdinalIgnoreCase) => "zh-Hans",
                _ => "en"
            };
            _ = ChangeLanguageAsync(code);
        }

        #endregion

        #region Observable Properties - Troubleshooting FAQ

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsMainDeviceViewVisible))]
        [NotifyPropertyChangedFor(nameof(IsCriticalErrorOverlayVisible))]
        [NotifyPropertyChangedFor(nameof(IsNonTlsWarningVisible))]
        private bool _isFaqOpen;

        [ObservableProperty]
        private string _faqSearchQuery = string.Empty;

        [ObservableProperty]
        private string _selectedFaqCategoryId = "All";

        public ObservableCollection<FaqCategoryItem> FaqCategories { get; } = new ObservableCollection<FaqCategoryItem>();

        public ObservableCollection<FaqItem> AllFaqItems { get; } = new ObservableCollection<FaqItem>();

        public ObservableCollection<FaqItem> FilteredFaqItems { get; } = new ObservableCollection<FaqItem>();

        partial void OnFaqSearchQueryChanged(string value) => ApplyFaqFilter();

        partial void OnSelectedFaqCategoryIdChanged(string value) => ApplyFaqFilter();

        #endregion

        #region Observable Properties - Hardware Telemetry

        [ObservableProperty]
        private string _batteryLevel = "--";

        [ObservableProperty]
        private string _batteryTemperature = "--";

        [ObservableProperty]
        private string _usbLinkSpeed = "--";

        [ObservableProperty]
        private string _estimatedLatencyMs = "--";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HardwareModelDisplay))]
        private string _hardwareModel = "--";

        #endregion

        #region Observable Properties - Display & Stream Settings

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsCustomResolution))]
        private string _selectedResolution = "1920x1080 (FHD)";

        public IReadOnlyList<string> AvailableResolutions { get; } = new[]
        {
            "1600x900 (HD+)",
            "1920x1080 (FHD)",
            "2560x1080 (Ultrawide DeX)",
            "2560x1440 (QHD)",
            "3440x1440 (UWQHD 34\")",
            "3840x2160 (4K UHD)",
            "Native Screen Resolution",
            "Custom"
        };

        [ObservableProperty]
        private int _customWidth = 1920;

        [ObservableProperty]
        private int _customHeight = 1080;

        public bool IsCustomResolution => string.Equals(SelectedResolution, "Custom", StringComparison.OrdinalIgnoreCase);

        partial void OnSelectedResolutionChanged(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) &&
                !value.Equals("Custom", StringComparison.OrdinalIgnoreCase) &&
                DisplaySection.TryParseResolutionDimensions(value, out int w, out int h))
            {
                CustomWidth = w;
                CustomHeight = h;
            }
        }

        [ObservableProperty]
        private int _selectedDpi = 160;

        public IReadOnlyList<int> AvailableDpi { get; } = new[] { 120, 140, 160, 180, 200, 240, 320 };

        [ObservableProperty]
        private int _selectedFps = 30;

        public IReadOnlyList<int> AvailableFps { get; } = new[] { 30, 60, 90, 120 };

        [ObservableProperty]
        private int _bitrateMbps = 24;

        public IReadOnlyList<string> BitratePresets { get; } = new[]
        {
            "8 Mbps",
            "16 Mbps",
            "24 Mbps (Recommended)",
            "32 Mbps",
            "50 Mbps"
        };

        [ObservableProperty]
        private string _selectedBitratePreset = "24 Mbps (Recommended)";

        partial void OnSelectedBitratePresetChanged(string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            int target = value switch
            {
                var s when s.StartsWith("8") => 8,
                var s when s.StartsWith("16") => 16,
                var s when s.StartsWith("24") => 24,
                var s when s.StartsWith("32") => 32,
                var s when s.StartsWith("50") => 50,
                _ => BitrateMbps
            };
            if (BitrateMbps != target)
            {
                BitrateMbps = target;
            }
        }

        [ObservableProperty]
        private string _bitrateStatusHint = "24 Mbps • Ideal Performance Balance";

        [ObservableProperty]
        private string _selectedCodec = "h265";

        public IReadOnlyList<string> AvailableCodecs { get; } = new[] { "h264", "h265", "av1" };

        [ObservableProperty]
        private string _selectedAudioCodec = "Opus 48kHz Stereo";

        public IReadOnlyList<string> AvailableAudioCodecs { get; } = new[]
        {
            "Disabled",
            "AAC 44.1kHz",
            "Opus 48kHz Stereo",
            "RAW PCM"
        };

        [ObservableProperty]
        private string _selectedRenderDriver = "Auto (Direct3D 11 / OpenGL)";

        public IReadOnlyList<string> AvailableRenderDrivers { get; } = new[]
        {
            "Auto (Direct3D 11 / OpenGL)",
            "Direct3D 11",
            "Direct3D 9",
            "OpenGL",
            "Software"
        };

        #endregion

        #region Observable Properties - Input & Session Flags

        private bool _isSyncingInputMode;

        public IReadOnlyList<string> AvailableKeyboardModes { get; } = new[]
        {
            "Automatic (UHID -> SDK)",
            "UHID (Physical HID)",
            "SDK (Android API)",
            "AOA (Physical USB)",
            "Disabled"
        };

        [ObservableProperty]
        private string _selectedKeyboardMode = "Automatic (UHID -> SDK)";

        public IReadOnlyList<string> AvailableInputModes { get; } = new[]
        {
            "Automatic (UHID -> SDK)",
            "UHID (Relative Mouse)",
            "SDK (Touchscreen / Absolute)",
            "AOA (Physical USB)",
            "Disabled"
        };

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(TouchscreenModeEnabled))]
        private string _selectedInputMode = "Automatic (UHID -> SDK)";

        public bool TouchscreenModeEnabled
        {
            get => ScrcpyExecutionService.NormalizeMouseDriver(SelectedInputMode) == "sdk";
            set => SelectedInputMode = value ? "SDK (Touchscreen / Absolute)" : "Automatic (UHID -> SDK)";
        }

        partial void OnSelectedInputModeChanged(string value)
        {
            OnPropertyChanged(nameof(TouchscreenModeEnabled));
            if (_isSyncingInputMode) return;

            _isSyncingInputMode = true;
            try
            {
                string norm = ScrcpyExecutionService.NormalizeMouseDriver(value);
                MouseUhidEnabled = norm == "uhid" || norm == "auto";
            }
            finally
            {
                _isSyncingInputMode = false;
            }
        }

        [ObservableProperty]
        private bool _mouseUhidEnabled = true;

        partial void OnMouseUhidEnabledChanged(bool value)
        {
            if (_isSyncingInputMode) return;

            _isSyncingInputMode = true;
            try
            {
                if (value)
                {
                    SelectedInputMode = AvailableInputModes[0];
                }
                else
                {
                    string norm = ScrcpyExecutionService.NormalizeMouseDriver(SelectedInputMode);
                    if (norm == "uhid" || norm == "auto")
                    {
                        SelectedInputMode = AvailableInputModes[2];
                    }
                }
            }
            finally
            {
                _isSyncingInputMode = false;
            }
        }

        public IReadOnlyList<string> AvailableReleaseKeys { get; } = new[]
        {
            "LeftAlt",
            "RightCtrl",
            "RightAlt",
            "WindowsKey"
        };

        [ObservableProperty]
        private string _selectedReleaseKey = "LeftAlt";

        [ObservableProperty]
        private bool _inputEnabled = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(MouseSensitivityLabel))]
        private double _mouseSensitivity = 1.0;

        public string MouseSensitivityLabel => $"{MouseSensitivity:0.00}x";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ScrollSensitivityLabel))]
        private double _scrollSensitivity = 1.0;

        public string ScrollSensitivityLabel => $"{ScrollSensitivity:0.00}x";

        [ObservableProperty]
        private bool _restoreInputOnReconnect = true;

        [ObservableProperty]
        private bool _forwardShortcuts = true;

        [ObservableProperty]
        private bool _stayAwake = false;

        [ObservableProperty]
        private bool _turnScreenOff = false;

        [ObservableProperty]
        private bool _fullscreen = false;

        [ObservableProperty]
        private bool _isRecording = false;

        [ObservableProperty]
        private bool _lowLatencyAudio = true;

        #endregion

        #region Observable Properties - Logs & Telemetry

        public BoundedRingBuffer<ProcessLogEntry> LogEntries { get; }

        [ObservableProperty]
        private bool _isLogExpanded = true;

        [ObservableProperty]
        private string _consoleSearchQuery = string.Empty;

        partial void OnConsoleSearchQueryChanged(string value) => ConsoleFilterChanged?.Invoke(this, EventArgs.Empty);

        public IReadOnlyList<string> AvailableLogLevelFilters { get; } = new[]
        {
            "ALL (TRACE)",
            "DEBUG",
            "INFO",
            "SUCCESS",
            "WARN",
            "ERROR",
            "CRITICAL"
        };

        [ObservableProperty]
        private string _selectedLogLevelFilter = "ALL (TRACE)";

        partial void OnSelectedLogLevelFilterChanged(string value) => ConsoleFilterChanged?.Invoke(this, EventArgs.Empty);

        [ObservableProperty]
        private bool _autoScrollEnabled = true;

        [ObservableProperty]
        private bool _isDiagnosticsPanelExpanded = true;

        [ObservableProperty]
        private bool _redactSensitiveLogs = true;

        partial void OnRedactSensitiveLogsChanged(bool value) => ConsoleFilterChanged?.Invoke(this, EventArgs.Empty);

        public event EventHandler? ConsoleFilterChanged;

        // Live Diagnostics Dashboard Properties
        [ObservableProperty]
        private string _diagAdbStatus = "Checking...";

        [ObservableProperty]
        private string _diagAdbVersion = "--";

        [ObservableProperty]
        private string _diagDeviceStatus = "Disconnected";

        [ObservableProperty]
        private string _diagUsbStatus = "Inactive";

        [ObservableProperty]
        private string _diagWirelessStatus = "Inactive";

        [ObservableProperty]
        private string _diagPhysicalKeyboardStatus = "Scanning...";

        [ObservableProperty]
        private string _diagPhysicalMouseStatus = "Scanning...";

        [ObservableProperty]
        private string _diagKeyboardTransport = "auto";

        [ObservableProperty]
        private string _diagMouseTransport = "auto";

        [ObservableProperty]
        private string _diagUhidStatus = "Idle";

        [ObservableProperty]
        private string _diagSdkFallbackStatus = "Inactive";

        [ObservableProperty]
        private string _diagInputForwardingState = "Enabled";

        [ObservableProperty]
        private long _diagKeyboardEventCount;

        [ObservableProperty]
        private long _diagMouseEventCount;

        [ObservableProperty]
        private long _diagInputErrorCount;

        [ObservableProperty]
        private string _diagLastKeyboardEventTime = "--";

        [ObservableProperty]
        private string _diagLastMouseEventTime = "--";

        [ObservableProperty]
        private string _diagDecoderName = "--";

        [ObservableProperty]
        private string _diagRendererName = "--";

        [ObservableProperty]
        private string _diagStreamingStatus = "Idle";

        [ObservableProperty]
        private string _diagMainAppStatus = $"Running (PID {Environment.ProcessId})";

        [ObservableProperty]
        private string _diagScrcpyProcessStatus = "Stopped";

        [ObservableProperty]
        private string _diagAdbProcessStatus = "Monitoring";

        [ObservableProperty]
        private string _diagSessionLifecycleState = "Idle";

        [ObservableProperty]
        private string _diagLastShutdownReason = "None";

        [ObservableProperty]
        private string _diagProcessTiming = "--";

        [RelayCommand]
        public void ToggleLogInspector()
        {
            IsLogExpanded = !IsLogExpanded;
        }

        [RelayCommand]
        public void ToggleAutoScroll()
        {
            AutoScrollEnabled = !AutoScrollEnabled;
        }

        [RelayCommand]
        public void ToggleDiagnosticsPanel()
        {
            IsDiagnosticsPanelExpanded = !IsDiagnosticsPanelExpanded;
        }

        public ProcessLogLevel GetMinimumFilteredLogLevel() => SelectedLogLevelFilter switch
        {
            "DEBUG" => ProcessLogLevel.Debug,
            "INFO" => ProcessLogLevel.Info,
            "SUCCESS" => ProcessLogLevel.Success,
            "WARN" => ProcessLogLevel.Warning,
            "ERROR" => ProcessLogLevel.Error,
            "CRITICAL" => ProcessLogLevel.Critical,
            _ => ProcessLogLevel.Trace
        };

        #endregion

        #region Computed Properties

        public bool CanStart => (ConnectionState == SessionState.Idle || ConnectionState == SessionState.Error) && SelectedDevice != null && IsScrcpyDetected && IsAdbDetected;

        public bool CanStop => ConnectionState == SessionState.StreamingActive ||
                               ConnectionState == SessionState.DeviceConnecting ||
                               ConnectionState == SessionState.ServerDeploying ||
                               ConnectionState == SessionState.DisplayNegotiating;

        public bool IsStarting => ConnectionState == SessionState.DeviceConnecting ||
                                  ConnectionState == SessionState.ServerDeploying ||
                                  ConnectionState == SessionState.DisplayNegotiating;

        public bool IsStreaming => ConnectionState == SessionState.StreamingActive;

        public bool IsMainDeviceViewVisible => !IsSettingsOpen && !IsFaqOpen;

        public bool HasCriticalErrorCondition =>
            !IsScrcpyDetected ||
            !IsAdbDetected ||
            HasDoctorErrors ||
            ConnectionState == SessionState.Error ||
            !string.IsNullOrWhiteSpace(LastSessionError);

        public bool IsCriticalErrorOverlayVisible =>
            HasCriticalErrorCondition &&
            !IsCriticalErrorDismissed &&
            !IsSettingsOpen &&
            !IsFaqOpen;

        public string CriticalErrorTitle
        {
            get
            {
                if (!IsScrcpyDetected) return LocalizationManager.Instance.GetString("Error_ScrcpyNotFoundTitle");
                if (!IsAdbDetected) return LocalizationManager.Instance.GetString("Error_AdbNotFoundTitle");
                if (HasDoctorErrors) return LocalizationManager.Instance.GetString("Error_EnvironmentTitle");
                if (ConnectionState == SessionState.Error || !string.IsNullOrWhiteSpace(LastSessionError))
                    return LocalizationManager.Instance.GetString("Error_SessionExecutionTitle");
                return LocalizationManager.Instance.GetString("Error_GenericTitle");
            }
        }

        public string CriticalErrorDescription
        {
            get
            {
                if (!IsScrcpyDetected)
                {
                    return LocalizationManager.Instance.GetString("Error_ScrcpyNotFoundDesc");
                }
                if (!IsAdbDetected)
                {
                    return LocalizationManager.Instance.GetString("Error_AdbNotFoundDesc");
                }
                if (HasDoctorErrors)
                {
                    var errLines = DoctorItems
                        .Where(i => i.Status == DiagnosticStatus.Error)
                        .Select(i => $"{i.Name}: {i.Summary}")
                        .ToList();
                    if (errLines.Count > 0)
                    {
                        return string.Join("\n", errLines);
                    }
                }
                if (!string.IsNullOrWhiteSpace(LastSessionError))
                {
                    return LastSessionError;
                }
                if (!string.IsNullOrWhiteSpace(StatusWarning))
                {
                    return StatusWarning;
                }
                return SessionStatusText;
            }
        }

        public string StatusPillText => ConnectionState switch
        {
            SessionState.StreamingActive => IsMirroringMode
                ? LocalizationManager.Instance.GetString("StatusPill_MirrorLive")
                : LocalizationManager.Instance.GetString("StatusPill_DexLive"),
            SessionState.DeviceConnecting or
            SessionState.ServerDeploying or
            SessionState.DisplayNegotiating => LocalizationManager.Instance.GetString("StatusPill_Starting"),
            SessionState.Teardown => LocalizationManager.Instance.GetString("StatusPill_Stopping"),
            SessionState.Error => LocalizationManager.Instance.GetString("StatusPill_Error"),
            SessionState.Idle => HasSelectedDevice
                ? (IsDexMode ? LocalizationManager.Instance.GetString("StatusPill_DexReady") : LocalizationManager.Instance.GetString("StatusPill_Mirror"))
                : LocalizationManager.Instance.GetString("StatusPill_Offline"),
            _ => LocalizationManager.Instance.GetString("StatusPill_Offline")
        };

        public string StatusBadgeColor => ConnectionState switch
        {
            SessionState.StreamingActive => "#FF7A00",
            SessionState.DeviceConnecting or
            SessionState.ServerDeploying or
            SessionState.DisplayNegotiating or
            SessionState.Teardown => "#FFAA00",
            SessionState.Error => "#FF453A",
            SessionState.Idle => HasSelectedDevice ? "#F5F5F7" : "#777780",
            _ => "#777780"
        };

        public string ModeIndicatorText
        {
            get
            {
                if (!HasSelectedDevice) return LocalizationManager.Instance.GetString("Mode_NoTarget");
                return IsDexMode
                    ? LocalizationManager.Instance.GetString("Mode_SamsungDex")
                    : LocalizationManager.Instance.GetString("Mode_ScreenMirror");
            }
        }

        public string SelectedDeviceSummary => SelectedDevice != null
            ? $"{SelectedDevice.MarketingName} ({SelectedDevice.Serial}) — {SelectedDevice.State}"
            : LocalizationManager.Instance.GetString("DeviceSelector_NoDevicesPlaceholder");

        public bool HasSelectedDevice => SelectedDevice != null && SelectedDevice.IsConnected;

        public string DeviceDisplayName => SelectedDevice != null
            ? SelectedDevice.MarketingName
            : LocalizationManager.Instance.GetString("Device_NoDeviceConnected");

        public string DeviceModelCode => SelectedDevice != null ? SelectedDevice.ModelCode : "--";

        public string DeviceFrameLabel => SelectedDevice != null
            ? SelectedDevice.FrameLabel
            : LocalizationManager.Instance.GetString("StatusPill_Offline");

        public string DeviceSerialDisplay => SelectedDevice?.Serial ?? string.Empty;

        public string ConnectionStatusText => HasSelectedDevice
            ? LocalizationManager.Instance.GetString("Status_Connected")
            : LocalizationManager.Instance.GetString("DeviceSelector_Disconnected");

        public string ConnectionStatusColor => HasSelectedDevice ? "#FF7A00" : "#777780";

        public string ConnectionStatusBackground => HasSelectedDevice ? "#241912" : "#1B1B22";

        public bool IsDexMode => SelectedDevice != null && SelectedDevice.IsDexSupported;

        public bool IsMirroringMode => SelectedDevice != null && !SelectedDevice.IsDexSupported;

        public string StartSessionButtonText => IsMirroringMode
            ? LocalizationManager.Instance.GetString("Action_StartMirroring")
            : LocalizationManager.Instance.GetString("Action_StartSession");

        public string DeviceFrameFallbackText
        {
            get
            {
                if (!HasSelectedDevice) return "--";
                if (!IsDexMode) return "?";
                return "DeX";
            }
        }

        public string ConnectionDetailsText => HasSelectedDevice
            ? (IsDexMode ? "USB Link Active • Direct Link" : $"{SelectedDevice?.MarketingName} • Screen Mirroring Mode")
            : "Connect phone via USB with USB debugging enabled";

        public string HardwareModelDisplay => HasSelectedDevice && !string.IsNullOrWhiteSpace(HardwareModel) && HardwareModel != "--"
            ? HardwareModel
            : LocalizationManager.Instance.GetString("Device_HardwareIdle");

        public bool HasDeviceImage => DeviceImage != null;

        public bool IsQrPairingVisible => !HasSelectedDevice && !HasDeviceImage;

        public bool ShowWifiTransitionButton => HasSelectedDevice && SelectedDevice!.IsUsb;

        public bool CanSwitchToWireless => ShowWifiTransitionButton && !IsSwitchingToWireless;

        public double RescanButtonWidth => ShowWifiTransitionButton ? 51.0 : 108.0;

        public bool IsWirelessConnection => HasSelectedDevice && SelectedDevice!.IsWireless;

        public string UnplugUsbPromptDescription => string.Format(
            LocalizationManager.Instance.GetString("Wireless_UnplugDesc"),
            UnplugUsbTargetSerial);

        public bool IsNonTlsWarningVisible =>
            HasSelectedDevice &&
            SelectedDevice!.IsLegacyTcpIp &&
            !IsUnplugUsbPromptVisible &&
            !IsNonTlsWarningDismissed &&
            !IsCriticalErrorOverlayVisible &&
            !IsSettingsOpen &&
            !IsFaqOpen;

        #endregion

        public MainWindowViewModel(
            IAdbService? adbService = null,
            ISessionStateMachine? stateMachine = null,
            IScrcpyExecutionService? executionService = null,
            AtomicJsonConfigRepository<ScrcpyDeXSettings>? configRepo = null,
            IWirelessPairingService? wirelessPairingService = null)
        {
            _adbService = adbService ?? new AdbService();
            _stateMachine = stateMachine ?? new SessionStateMachine();
            _executionService = executionService ?? new ScrcpyExecutionService(PlatformLifetimeManager.Default, (AdbService)_adbService);
            _wirelessPairingService = wirelessPairingService ?? new WirelessPairingService(_adbService);

            string configDir = DefaultPlatformPaths.Instance.GetConfigDirectory();
            Directory.CreateDirectory(configDir);
            string configFilePath = Path.Combine(configDir, "settings.json");
            _configRepo = configRepo ?? new AtomicJsonConfigRepository<ScrcpyDeXSettings>(configFilePath);

            _diagnosticLog.MinimumLevel = ProcessLogLevel.Trace;

            LogEntries = new BoundedRingBuffer<ProcessLogEntry>(
                maxCapacity: 2000,
                dispatcherInvoke: action => Dispatcher.UIThread.Post(action));

            _deviceTracker = new AdbDeviceTracker();
            _deviceTracker.DevicesChanged += OnDeviceTrackerDevicesChanged;

            _stateMachine.StateChanged += OnStateMachineStateChanged;
            _executionService.StreamingStarted += OnExecutionStreamingStarted;
            _executionService.ProcessExited += OnExecutionProcessExited;
            _executionService.SessionStopped += OnExecutionSessionStopped;
            _executionService.ErrorOccurred += OnExecutionErrorOccurred;
            _executionService.LogReceived += OnExecutionLogReceived;
            _wirelessPairingService.StateChanged += OnWirelessPairingStateChanged;

            InitializeConfigurationAndDiscovery();
            StartTelemetryTimer();
            StartOrRefreshWirelessPairing();
        }

        public void SetStorageProvider(IStorageProvider storageProvider)
        {
            _storageProvider = storageProvider;
        }

        private void InitializeConfigurationAndDiscovery()
        {
            // Initial FAQ catalog initialization
            foreach (var cat in FaqDataService.CreateCategories())
            {
                FaqCategories.Add(cat);
            }
            foreach (var item in FaqDataService.CreateFaqItems())
            {
                AllFaqItems.Add(item);
            }
            ApplyFaqFilter();

            // Initial language synchronization
            SetLanguageInternal(LocalizationManager.Instance.CurrentCulture.Name);

            // Initial log banner & HID hardware detection
            AppendDiagnosticLog(
                $"ScrcpyDeX application initialized (PID {Environment.ProcessId}). Main dashboard ready.",
                ProcessLogLevel.Success,
                LogCategory.Application);
            RefreshPhysicalInputInventory(logResults: true);

            // Load saved settings asynchronously
            _ = Task.Run(async () =>
            {
                try
                {
                    var settings = await _configRepo.LoadAsync().ConfigureAwait(false);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        ApplyLoadedSettings(settings);
                    });
                }
                catch (Exception ex)
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Error loading configuration: {ex.Message}", true));
                }

                // Verify scrcpy executable path
                await VerifyScrcpyExecutableAsync().ConfigureAwait(false);

                // Initial device refresh
                await RefreshDevicesAsync().ConfigureAwait(false);

                // Start background device tracker
                try
                {
                    _deviceTracker.Start();
                }
                catch (Exception ex)
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Notice: ADB tracker background monitoring disabled ({ex.Message})", false));
                }
            });
        }

        private void StartTelemetryTimer()
        {
            _telemetryTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            _telemetryTimer.Tick += async (s, e) =>
            {
                await UpdateDeviceTelemetryAsync().ConfigureAwait(false);
            };
            _telemetryTimer.Start();
        }

        private void ApplyLoadedSettings(ScrcpyDeXSettings settings)
        {
            if (!string.IsNullOrWhiteSpace(settings.Display.Resolution))
            {
                var matchedRes = AvailableResolutions.FirstOrDefault(r =>
                    r.Equals(settings.Display.Resolution, StringComparison.OrdinalIgnoreCase) ||
                    r.StartsWith(settings.Display.Resolution, StringComparison.OrdinalIgnoreCase));
                if (matchedRes != null)
                {
                    SelectedResolution = matchedRes;
                }
                else if (DisplaySection.TryParseResolutionDimensions(settings.Display.Resolution, out int parsedW, out int parsedH))
                {
                    SelectedResolution = "Custom";
                    CustomWidth = Math.Clamp(parsedW, 640, 7680);
                    CustomHeight = Math.Clamp(parsedH, 480, 4320);
                }
            }

            if (IsCustomResolution &&
                settings.Display.Width.HasValue && settings.Display.Width.Value > 0 &&
                settings.Display.Height.HasValue && settings.Display.Height.Value > 0)
            {
                CustomWidth = Math.Clamp(settings.Display.Width.Value, 640, 7680);
                CustomHeight = Math.Clamp(settings.Display.Height.Value, 480, 4320);
            }

            if (settings.Display.Dpi.HasValue && settings.Display.Dpi.Value >= 72 && settings.Display.Dpi.Value <= 640)
            {
                bool isLegacyUnconfiguredDefault =
                    (string.Equals(settings.Version, "1.1", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(settings.Version, "1.0", StringComparison.OrdinalIgnoreCase)) &&
                    settings.Display.Dpi.Value == 320;

                SelectedDpi = isLegacyUnconfiguredDefault ? 160 : settings.Display.Dpi.Value;
            }

            if (AvailableFps.Contains(settings.Display.Fps))
            {
                SelectedFps = settings.Display.Fps;
            }

            int bitrateInMbps = settings.Display.Bitrate / 1_000_000;
            if (bitrateInMbps >= 4 && bitrateInMbps <= 60)
            {
                BitrateMbps = bitrateInMbps;
            }

            if (AvailableCodecs.Contains(settings.Display.Codec))
            {
                SelectedCodec = settings.Display.Codec;
            }

            InputEnabled = settings.Input.Enabled;
            string normalizedKeyboard = ScrcpyExecutionService.NormalizeKeyboardDriver(settings.Input.KeyboardDriver);
            SelectedKeyboardMode = normalizedKeyboard switch
            {
                "uhid" => AvailableKeyboardModes[1],
                "sdk" => AvailableKeyboardModes[2],
                "aoa" => AvailableKeyboardModes[3],
                "disabled" => AvailableKeyboardModes[4],
                _ => AvailableKeyboardModes[0]
            };

            string normalizedMouse = ScrcpyExecutionService.NormalizeMouseDriver(settings.Input.MouseDriver);
            SelectedInputMode = normalizedMouse switch
            {
                "uhid" => AvailableInputModes[1],
                "sdk" => AvailableInputModes[2],
                "aoa" => AvailableInputModes[3],
                "disabled" => AvailableInputModes[4],
                _ => AvailableInputModes[0]
            };
            SelectedReleaseKey = AvailableReleaseKeys.FirstOrDefault(k =>
                k.Equals(settings.Input.ReleaseKey, StringComparison.OrdinalIgnoreCase)) ?? AvailableReleaseKeys[0];
            MouseSensitivity = Math.Clamp(settings.Input.MouseSensitivity, 0.25, 3.0);
            ScrollSensitivity = Math.Clamp(settings.Input.ScrollSensitivity, 0.25, 3.0);
            RestoreInputOnReconnect = settings.Input.RestoreInputOnReconnect;
            ForwardShortcuts = settings.Input.ForwardShortcuts;
            StayAwake = settings.Device.StayAwake;
            TurnScreenOff = settings.Device.TurnScreenOff;
            LowLatencyAudio = settings.Audio.Enabled;
            Fullscreen = settings.Display.WindowMode.Equals("fullscreen", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(settings.Display.RenderDriver))
            {
                string? normalized = ScrcpyExecutionService.NormalizeRenderDriver(settings.Display.RenderDriver);
                SelectedRenderDriver = normalized switch
                {
                    "direct3d11" => AvailableRenderDrivers.FirstOrDefault(d => d.Equals("Direct3D 11", StringComparison.OrdinalIgnoreCase)) ?? AvailableRenderDrivers[0],
                    "direct3d" => AvailableRenderDrivers.FirstOrDefault(d => d.Equals("Direct3D 9", StringComparison.OrdinalIgnoreCase)) ?? AvailableRenderDrivers[0],
                    "opengl" => AvailableRenderDrivers.FirstOrDefault(d => d.Equals("OpenGL", StringComparison.OrdinalIgnoreCase)) ?? AvailableRenderDrivers[0],
                    "software" => AvailableRenderDrivers.FirstOrDefault(d => d.Equals("Software", StringComparison.OrdinalIgnoreCase)) ?? AvailableRenderDrivers[0],
                    _ => AvailableRenderDrivers[0]
                };
            }

            if (!string.IsNullOrWhiteSpace(settings.Language))
            {
                SetLanguageInternal(settings.Language);
            }

            if (!string.IsNullOrWhiteSpace(settings.Paths.ScrcpyPath))
            {
                if (ScrcpyPathResolver.IsValidCustomScrcpyPath(settings.Paths.ScrcpyPath))
                {
                    ScrcpyPath = settings.Paths.ScrcpyPath;
                }
                else
                {
                    ScrcpyPath = null;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Ignored invalid custom scrcpy path in settings: {settings.Paths.ScrcpyPath}", ProcessLogLevel.Warning));
                }
            }

            if (!string.IsNullOrWhiteSpace(settings.Paths.AdbPath))
            {
                if (ScrcpyPathResolver.IsValidCustomAdbPath(settings.Paths.AdbPath))
                {
                    AdbPath = settings.Paths.AdbPath;
                }
                else
                {
                    AdbPath = null;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Ignored invalid custom adb path in settings: {settings.Paths.AdbPath}", ProcessLogLevel.Warning));
                }
            }
        }

        private DisplaySection BuildDisplaySection()
        {
            int? width = null;
            int? height = null;

            if (IsCustomResolution)
            {
                width = Math.Clamp(CustomWidth, 640, 7680);
                height = Math.Clamp(CustomHeight, 480, 4320);
            }
            else if (DisplaySection.TryParseResolutionDimensions(SelectedResolution, out int parsedW, out int parsedH))
            {
                width = parsedW;
                height = parsedH;
            }

            return new DisplaySection
            {
                Resolution = SelectedResolution,
                Width = width,
                Height = height,
                Dpi = SelectedDpi,
                Fps = SelectedFps,
                Bitrate = BitrateMbps * 1_000_000,
                Codec = SelectedCodec,
                RenderDriver = ResolveEffectiveRenderDriver(),
                WindowMode = Fullscreen ? "fullscreen" : "normal"
            };
        }

        private string ResolveEffectiveMouseDriver() => ScrcpyExecutionService.NormalizeMouseDriver(SelectedInputMode);

        private string ResolveEffectiveKeyboardDriver() => ScrcpyExecutionService.NormalizeKeyboardDriver(SelectedKeyboardMode);

        private async Task SaveCurrentSettingsAsync()
        {
            try
            {
                var settings = new ScrcpyDeXSettings();
                settings.Version = "2.0";
                settings.Language = CurrentLanguage;
                settings.Display = BuildDisplaySection();
                settings.Input.Enabled = InputEnabled;
                settings.Input.KeyboardDriver = ResolveEffectiveKeyboardDriver();
                settings.Input.MouseDriver = ResolveEffectiveMouseDriver();
                settings.Input.ReleaseKey = SelectedReleaseKey;
                settings.Input.MouseSensitivity = Math.Clamp(MouseSensitivity, 0.25, 3.0);
                settings.Input.ScrollSensitivity = Math.Clamp(ScrollSensitivity, 0.25, 3.0);
                settings.Input.ForwardShortcuts = ForwardShortcuts;
                settings.Input.RestoreInputOnReconnect = RestoreInputOnReconnect;
                settings.Audio.Enabled = LowLatencyAudio;
                settings.Device.StayAwake = StayAwake;
                settings.Device.TurnScreenOff = TurnScreenOff;
                settings.Paths.ScrcpyPath = ScrcpyPath;
                settings.Paths.AdbPath = AdbPath;

                await _configRepo.SaveAsync(settings).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Warning: Failed to save settings: {ex.Message}", ProcessLogLevel.Warning));
            }
        }

        private async Task VerifyScrcpyExecutableAsync()
        {
            bool scrcpyFound = ScrcpyPathResolver.TryResolveScrcpyExecutable(out string resolvedScrcpy, ScrcpyPath);
            string? effectiveScrcpy = scrcpyFound ? resolvedScrcpy : ScrcpyPath;
            bool adbFound = ScrcpyPathResolver.TryResolveAdbExecutable(out string resolvedAdb, AdbPath, effectiveScrcpy);

            _adbService.ConfigurePaths(adbFound ? resolvedAdb : AdbPath, effectiveScrcpy);
            _deviceTracker.ConfigurePaths(adbFound ? resolvedAdb : AdbPath, effectiveScrcpy);

            string? adbVersion = adbFound
                ? await _adbService.GetAdbVersionAsync().ConfigureAwait(false)
                : null;

            var doctorReport = EnvironmentDoctorService.Instance.RunCrossPlatformChecks(
                effectiveScrcpy,
                adbFound ? resolvedAdb : AdbPath);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsScrcpyDetected = scrcpyFound;
                IsAdbDetected = adbFound;

                if (scrcpyFound)
                {
                    ScrcpyPath = resolvedScrcpy;
                }
                if (adbFound)
                {
                    AdbPath = resolvedAdb;
                }

                DiagAdbStatus = adbFound ? "Ready" : "Missing";
                DiagAdbVersion = !string.IsNullOrWhiteSpace(adbVersion) ? adbVersion : "--";
                DiagAdbProcessStatus = adbFound ? "Tracker Active" : "Unavailable";
                DiagScrcpyProcessStatus = scrcpyFound ? "Ready (Stopped)" : "Missing Binary";

                ApplyDiagnosticReport(doctorReport);

                if (!scrcpyFound)
                {
                    StatusWarning = LocalizationManager.Instance.GetString("Status_ScrcpyNotDetected");
                    if (ConnectionState == SessionState.Idle)
                    {
                        SessionStatusText = StatusWarning;
                    }
                    AppendDiagnosticLog(
                        "scrcpy binary was not found. Please configure its location using the 'Scrcpy' button in the title bar.",
                        ProcessLogLevel.Warning,
                        LogCategory.Scrcpy);
                }
                else if (!adbFound)
                {
                    StatusWarning = LocalizationManager.Instance.GetString("Status_AdbNotDetected");
                    if (ConnectionState == SessionState.Idle)
                    {
                        SessionStatusText = StatusWarning;
                    }
                    AppendDiagnosticLog(
                        "adb binary was not found in PATH or alongside scrcpy. Please ensure Android platform-tools (adb) are installed.",
                        ProcessLogLevel.Warning,
                        LogCategory.Adb);
                }
                else
                {
                    StatusWarning = null;
                    AppendDiagnosticLog(
                        $"Binaries verified — scrcpy: {resolvedScrcpy} | adb: {resolvedAdb}" +
                        (!string.IsNullOrWhiteSpace(adbVersion) ? $" ({adbVersion})" : string.Empty),
                        ProcessLogLevel.Success,
                        LogCategory.Diagnostics);
                }
            });
        }

        private void ApplyDiagnosticReport(DiagnosticReport report)
        {
            DoctorItems.Clear();
            foreach (var item in report.Items)
            {
                DoctorItems.Add(item);
            }

            HasDoctorErrors = report.HasErrors;
            HasDoctorWarnings = report.HasWarnings;
            DoctorSummaryText = report.HasErrors
                ? string.Format(LocalizationManager.Instance.GetString("Doctor_SummaryErrors"), report.ErrorCount, report.WarningCount)
                : report.HasWarnings
                    ? string.Format(LocalizationManager.Instance.GetString("Doctor_SummaryWarnings"), report.WarningCount)
                    : string.Format(LocalizationManager.Instance.GetString("Doctor_SummaryPassed"), report.PassCount);
        }

        partial void OnSelectedDeviceChanged(DeviceInfo? value)
        {
            UpdateDeviceImage(value);
            if (value != null && value.IsConnected)
            {
                IsQrHelpOpen = false;
                StopWirelessPairing();
            }
            else if (!_isDisposed)
            {
                StartOrRefreshWirelessPairing();
            }
            _ = Task.Run(async () =>
            {
                await UpdateDeviceTelemetryAsync().ConfigureAwait(false);
            });
        }

        public void UpdateDeviceImage(DeviceInfo? device)
        {
            DeviceImage = DeviceImageService.GetDeviceImage(device);
        }

        partial void OnBitrateMbpsChanged(int value)
        {
            string newPreset = value switch
            {
                8 => "8 Mbps",
                16 => "16 Mbps",
                24 => "24 Mbps (Recommended)",
                32 => "32 Mbps",
                50 => "50 Mbps",
                _ => $"{value} Mbps"
            };
            if (SelectedBitratePreset != newPreset)
            {
                SelectedBitratePreset = newPreset;
            }

            BitrateStatusHint = value switch
            {
                <= 8 => $"{value} Mbps • Low Latency & High Compression",
                <= 16 => $"{value} Mbps • Balanced for Standard USB / Wi-Fi",
                <= 24 => $"{value} Mbps • Ideal Performance Balance",
                <= 35 => $"{value} Mbps • High Quality Definition",
                _ => $"{value} Mbps • Maximum Fidelity (Direct USB 3.0+)"
            };
        }

        public async Task UpdateDeviceTelemetryAsync()
        {
            if (SelectedDevice == null || SelectedDevice.State != "device")
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    BatteryLevel = "--";
                    BatteryTemperature = "--";
                    EstimatedLatencyMs = "--";
                    UsbLinkSpeed = "--";
                    HardwareModel = "--";
                });
                return;
            }

            string serial = SelectedDevice.Serial;
            try
            {
                // 1. Measure latency and verify active connection
                var sw = Stopwatch.StartNew();
                var pingResult = await _adbService.RunCommandAsync($"-s {serial} shell echo 1").ConfigureAwait(false);
                sw.Stop();

                if (!pingResult.Succeeded)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        EstimatedLatencyMs = "--";
                    });
                    return;
                }

                string latency = $"{Math.Max(1, sw.ElapsedMilliseconds)} ms";

                // 2. Query dumpsys battery
                var battResult = await _adbService.RunCommandAsync($"-s {serial} shell dumpsys battery").ConfigureAwait(false);
                string level = "--";
                string temp = "--";

                if (battResult.Succeeded && !string.IsNullOrWhiteSpace(battResult.Output))
                {
                    var levelMatch = Regex.Match(battResult.Output, @"level:\s*(\d+)");
                    if (levelMatch.Success)
                    {
                        level = $"{levelMatch.Groups[1].Value}%";
                    }

                    var tempMatch = Regex.Match(battResult.Output, @"temperature:\s*(\d+)");
                    if (tempMatch.Success && double.TryParse(tempMatch.Groups[1].Value, out double rawTemp))
                    {
                        temp = $"{rawTemp / 10.0:F1}°C";
                    }
                }

                // 3. Hardware Model / SoC
                string hardware = HardwareModel;
                if (SelectedDevice.Model.Contains("S23") || SelectedDevice.Model.Contains("SM-S911") || SelectedDevice.Model.Contains("SM-S918"))
                {
                    hardware = "Adreno 740 • Snapdragon 8 Gen 2";
                }
                else
                {
                    var socResult = await _adbService.RunCommandAsync($"-s {serial} shell getprop ro.soc.model").ConfigureAwait(false);
                    string soc = socResult.Output?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(soc))
                    {
                        var chipResult = await _adbService.RunCommandAsync($"-s {serial} shell getprop ro.board.platform").ConfigureAwait(false);
                        soc = chipResult.Output?.Trim() ?? "";
                    }

                    if (!string.IsNullOrWhiteSpace(soc))
                    {
                        hardware = FormatSocName(soc);
                    }
                    else if (hardware == "--")
                    {
                        hardware = "Hardware Accelerated";
                    }
                }

                string linkSpeed = await DetectUsbLinkSpeedAsync(serial).ConfigureAwait(false);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    BatteryLevel = level;
                    BatteryTemperature = temp;
                    EstimatedLatencyMs = latency;
                    HardwareModel = hardware;
                    UsbLinkSpeed = linkSpeed;
                });
            }
            catch
            {
                // Non-blocking telemetry query fallback
            }
        }

        private async Task<string> DetectUsbLinkSpeedAsync(string serial)
        {
            if (serial.Contains(':'))
            {
                return "Wi-Fi";
            }

            try
            {
                // Query Linux USB Device Controller current speed via sysfs
                var udcResult = await _adbService.RunCommandAsync($"-s {serial} shell \"cat /sys/class/udc/*/current_speed 2>/dev/null\"").ConfigureAwait(false);
                string speedRaw = udcResult.Output?.Trim().ToLowerInvariant() ?? "";
                if (speedRaw.Contains("super-speed-plus"))
                {
                    return "10 Gbps";
                }
                if (speedRaw.Contains("super-speed") || speedRaw.Contains("superspeed"))
                {
                    return "5 Gbps";
                }
                if (speedRaw.Contains("high-speed") || speedRaw.Contains("highspeed"))
                {
                    return "480 Mbps";
                }
                if (speedRaw.Contains("full-speed") || speedRaw.Contains("fullspeed"))
                {
                    return "12 Mbps";
                }

                // Fallback: dumpsys usb
                var usbDump = await _adbService.RunCommandAsync($"-s {serial} shell dumpsys usb").ConfigureAwait(false);
                string dumpText = usbDump.Output?.ToLowerInvariant() ?? "";
                if (dumpText.Contains("super-speed-plus")) return "10 Gbps";
                if (dumpText.Contains("super-speed") || dumpText.Contains("superspeed")) return "5 Gbps";
                if (dumpText.Contains("high-speed") || dumpText.Contains("highspeed")) return "480 Mbps";

                return "USB Link";
            }
            catch
            {
                return "USB Link";
            }
        }

        private static string FormatSocName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "Adreno 740 • Snapdragon 8 Gen 2";
            string lower = raw.ToLowerInvariant();
            if (lower.Contains("sm8550") || lower.Contains("kalama")) return "Adreno 740 • Snapdragon 8 Gen 2";
            if (lower.Contains("sm8650") || lower.Contains("pineapple")) return "Adreno 750 • Snapdragon 8 Gen 3";
            if (lower.Contains("sm8450") || lower.Contains("taro")) return "Adreno 730 • Snapdragon 8 Gen 1";
            if (lower.Contains("sm8350") || lower.Contains("lahaina")) return "Adreno 660 • Snapdragon 888";
            if (lower.Contains("sm8250") || lower.Contains("kona")) return "Adreno 650 • Snapdragon 865";
            if (lower.Contains("exynos 2400") || lower.Contains("s5e9945")) return "Xclipse 940 • Exynos 2400";
            if (lower.Contains("exynos 2200") || lower.Contains("s5e9925")) return "Xclipse 920 • Exynos 2200";
            if (lower.Contains("exynos")) return $"Mali/Xclipse • Samsung {raw}";
            if (lower.Contains("snapdragon")) return $"Adreno GPU • {raw}";
            return $"Hardware Accelerated • {raw}";
        }

        public string BuildCliCommandPreview()
        {
            var display = BuildDisplaySection();
            int maxSize = ScrcpyExecutionService.ResolveMaxSize(display);
            string resParam = maxSize > 0 ? $"--max-size={maxSize} " : "";

            string targetSerial = SelectedDevice != null ? $"-s {SelectedDevice.Serial} " : "";
            string recParam = IsRecording ? $"--record=\"DeX_Recording_{DateTime.Now:yyyyMMdd_HHmmss}.mp4\" " : "";
            string screenOffParam = TurnScreenOff ? "--turn-screen-off " : "";
            string stayAwakeParam = StayAwake ? "--stay-awake " : "";
            string inputParams;
            if (!InputEnabled)
            {
                inputParams = "--no-control ";
            }
            else
            {
                string mouseDriver = ResolveEffectiveMouseDriver();
                string resolvedMouse = mouseDriver == "auto" ? "uhid" : mouseDriver;
                string mouseParam = resolvedMouse == "disabled" ? "--no-mouse " : $"--mouse={resolvedMouse} --mouse-bind=++++:bhsn ";

                string keyboardDriver = ResolveEffectiveKeyboardDriver();
                string resolvedKbd = keyboardDriver == "auto" ? "uhid" : keyboardDriver;
                string kbdParam = $"--keyboard={resolvedKbd} ";

                string shortcutMod = ScrcpyExecutionService.NormalizeShortcutMod(SelectedReleaseKey, ForwardShortcuts);
                string modParam = !string.IsNullOrWhiteSpace(shortcutMod) ? $"--shortcut-mod={shortcutMod} " : "";

                inputParams = $"{mouseParam}{kbdParam}{modParam}";
            }
            string fsParam = Fullscreen ? "--fullscreen " : "";

            string effectiveDriver = ResolveEffectiveRenderDriver();
            string driverParam = (effectiveDriver == "auto" && OperatingSystem.IsWindows())
                ? ""
                : $"--render-driver={(effectiveDriver == "auto" ? "opengl" : effectiveDriver)} ";

            return $"scrcpy {targetSerial}--video-codec={SelectedCodec} {resParam}-b {BitrateMbps}M --max-fps={SelectedFps} {driverParam}{inputParams}{screenOffParam}{stayAwakeParam}{fsParam}{recParam}--window-title=\"ScrcpyDeX\"".Replace("  ", " ").Trim();
        }

        private string ResolveEffectiveRenderDriver()
        {
            string? normalized = ScrcpyExecutionService.NormalizeRenderDriver(SelectedRenderDriver);
            if (string.IsNullOrWhiteSpace(normalized) || normalized == "auto")
            {
                return "auto";
            }
            if (!OperatingSystem.IsWindows() && (normalized == "direct3d11" || normalized == "direct3d"))
            {
                return "opengl";
            }
            return normalized;
        }

        #region Event Handlers

        private void OnStateMachineStateChanged(object? sender, SessionStateTransitionEventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (e.CurrentState == SessionState.Error)
                {
                    IsCriticalErrorDismissed = false;
                    if (string.IsNullOrWhiteSpace(LastSessionError))
                    {
                        LastSessionError = !string.IsNullOrWhiteSpace(e.Message)
                            ? e.Message
                            : GetDefaultStateMessage(SessionState.Error);
                    }
                }
                ConnectionState = e.CurrentState;
                SessionStatusText = $"{e.CurrentState}: {e.Message ?? GetDefaultStateMessage(e.CurrentState)}";
                DiagSessionLifecycleState = e.CurrentState.ToString();

                if (e.CurrentState == SessionState.Idle)
                {
                    DiagStreamingStatus = "Idle";
                    DiagScrcpyProcessStatus = IsScrcpyDetected ? "Ready (Stopped)" : "Missing Binary";
                }
                else if (e.CurrentState == SessionState.StreamingActive)
                {
                    DiagStreamingStatus = "Active";
                }
                else if (e.CurrentState == SessionState.Teardown)
                {
                    DiagStreamingStatus = "Stopping...";
                }

                var level = e.CurrentState == SessionState.Error
                    ? ProcessLogLevel.Error
                    : (e.CurrentState == SessionState.StreamingActive ? ProcessLogLevel.Success : ProcessLogLevel.Info);

                AppendDiagnosticLog(
                    $"State transition: {e.PreviousState} -> {e.CurrentState} ({e.Trigger})",
                    level,
                    LogCategory.Session);
            });
        }

        private string GetDefaultStateMessage(SessionState state) => state switch
        {
            SessionState.Idle => LocalizationManager.Instance.GetString("Status_ReadyToStart"),
            SessionState.DeviceConnecting => LocalizationManager.Instance.GetString("Status_ConnectingTarget"),
            SessionState.ServerDeploying => LocalizationManager.Instance.GetString("Status_DeployingServerMsg"),
            SessionState.DisplayNegotiating => LocalizationManager.Instance.GetString("Status_AllocatingDisplay"),
            SessionState.StreamingActive => LocalizationManager.Instance.GetString("Status_StreamingActiveMsg"),
            SessionState.Teardown => LocalizationManager.Instance.GetString("Status_TearingDown"),
            SessionState.Error => LocalizationManager.Instance.GetString("Status_SessionError"),
            _ => state.ToString()
        };

        private void OnExecutionStreamingStarted(object? sender, EventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                UpdateExecutionDiagnosticsFromService();
                AppendDiagnosticLog(
                    $"Streaming initialized (Keyboard={_executionService.ActiveKeyboardTransport}, Mouse={_executionService.ActiveMouseTransport}, UHID={_executionService.UhidInitializationStatus}, Startup={_executionService.LastStartupDurationMs:0} ms).",
                    ProcessLogLevel.Success,
                    LogCategory.Scrcpy);
            });
            _ = _stateMachine.FireAsync(SessionTrigger.StreamingStarted, "scrcpy rendering active");
        }

        private void OnExecutionSessionStopped(object? sender, SessionShutdownReason reason)
        {
            Dispatcher.UIThread.Post(() =>
            {
                DiagLastShutdownReason = reason.ToString();
                DiagScrcpyProcessStatus = "Stopped";
                DiagStreamingStatus = "Idle";
                if (_executionService.LastShutdownDurationMs > 0)
                {
                    DiagProcessTiming = $"Start: {_executionService.LastStartupDurationMs:0} ms | Stop: {_executionService.LastShutdownDurationMs:0} ms";
                }
                AppendDiagnosticLog(
                    $"Session stopped cleanly (Reason: {reason}, ExitCode: {_executionService.LastExitCode?.ToString() ?? "N/A"}, Teardown: {_executionService.LastShutdownDurationMs:0} ms).",
                    ProcessLogLevel.Success,
                    LogCategory.Session);
            });
        }

        private void OnExecutionProcessExited(object? sender, int exitCode)
        {
            bool deviceGone = SelectedDevice != null && !DeviceList.Any(d =>
                string.Equals(d.Serial, SelectedDevice.Serial, StringComparison.OrdinalIgnoreCase) && d.IsConnected);

            SessionShutdownReason reason = _userInitiatedStop
                ? SessionShutdownReason.UserStop
                : (deviceGone
                    ? SessionShutdownReason.DeviceDisconnected
                    : (exitCode == 0 ? SessionShutdownReason.UserStop : SessionShutdownReason.UnexpectedProcessTermination));

            bool unexpectedDrop = !_userInitiatedStop &&
                (exitCode != 0 || !string.IsNullOrWhiteSpace(_pendingUnplugWirelessSerial));
            if (unexpectedDrop && RestoreInputOnReconnect && SelectedDevice != null)
            {
                _reconnectHardwareSerial = !string.IsNullOrWhiteSpace(SelectedDevice.HardwareSerial)
                    ? SelectedDevice.HardwareSerial
                    : SelectedDevice.Serial;
                _pendingAutoReconnect = true;
            }

            Dispatcher.UIThread.Post(() =>
            {
                DiagLastShutdownReason = reason.ToString();
                DiagScrcpyProcessStatus = $"Exited ({exitCode})";
                DiagStreamingStatus = "Idle";

                var level = (exitCode == 0 || _userInitiatedStop)
                    ? ProcessLogLevel.Info
                    : (deviceGone ? ProcessLogLevel.Warning : ProcessLogLevel.Error);

                AppendDiagnosticLog(
                    $"scrcpy process exited (exit code: {exitCode}, reason: {reason})",
                    level,
                    LogCategory.Session);
            });

            _ = Task.Run(async () =>
            {
                await PerformFullTeardownAsync($"scrcpy window closed ({exitCode})", reason).ConfigureAwait(false);
            });
        }

        private void OnExecutionErrorOccurred(object? sender, string error)
        {
            Dispatcher.UIThread.Post(() =>
            {
                bool isRendererError = error.Contains("D3D11CreateDevice", StringComparison.OrdinalIgnoreCase) ||
                                       error.Contains("glBlendFuncSeparate", StringComparison.OrdinalIgnoreCase) ||
                                       error.Contains("Could not create renderer", StringComparison.OrdinalIgnoreCase);
                if (isRendererError)
                {
                    string rendererMsg = LocalizationManager.Instance.GetString("Status_RendererUnsupported");
                    StatusWarning = rendererMsg;
                    LastSessionError = rendererMsg;
                }
                else
                {
                    LastSessionError = error;
                }
                IsCriticalErrorDismissed = false;
                if (error.Contains("keyboard", StringComparison.OrdinalIgnoreCase) ||
                    error.Contains("mouse", StringComparison.OrdinalIgnoreCase) ||
                    error.Contains("uhid", StringComparison.OrdinalIgnoreCase))
                {
                    DiagInputErrorCount++;
                }
                AppendDiagnosticLog($"Execution error: {error}", ProcessLogLevel.Error, LogCategory.Scrcpy);
            });
            _ = _stateMachine.FireAsync(SessionTrigger.ErrorOccurred, error);
        }

        private void OnExecutionLogReceived(object? sender, ProcessLogEntry entry)
        {
            LogEntries.Push(entry);
            _diagnosticLog.Record(entry);

            // Inspect scrcpy output for live diagnostics updates (renderer, decoder, UHID / SDK transport)
            string text = entry.Text;
            if (text.Contains("Renderer:", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Texture:", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Decoder:", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("UHID", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("fallback", StringComparison.OrdinalIgnoreCase))
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (text.Contains("Renderer:", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = text.IndexOf("Renderer:", StringComparison.OrdinalIgnoreCase);
                        DiagRendererName = text[(idx + 9)..].Trim();
                    }
                    else if (text.Contains("Decoder", StringComparison.OrdinalIgnoreCase))
                    {
                        DiagDecoderName = text.Trim();
                    }
                    UpdateExecutionDiagnosticsFromService();
                });
            }
        }

        private void OnDeviceTrackerDevicesChanged(object? sender, IReadOnlyList<DeviceInfo> devices)
        {
            Dispatcher.UIThread.Post(() =>
            {
                UpdateDevicesList(devices);
            });
        }

        private void UpdateDevicesList(IReadOnlyList<DeviceInfo> devices)
        {
            var previousSerial = SelectedDevice?.Serial;
            var rawDevices = devices?.ToList() ?? new List<DeviceInfo>();

            // Auto-close "Unplug USB cable" prompt as soon as the USB cable is disconnected
            if (IsUnplugUsbPromptVisible &&
                !string.IsNullOrWhiteSpace(_pendingUnplugUsbSerial) &&
                !rawDevices.Any(d => d.IsUsb && string.Equals(d.Serial, _pendingUnplugUsbSerial, StringComparison.OrdinalIgnoreCase)))
            {
                IsUnplugUsbPromptVisible = false;
                _pendingUnplugUsbSerial = null;
                _pendingUnplugWirelessSerial = null;
                _pendingUnplugUsedLegacyTcpIp = false;
            }

            if (rawDevices.Count == 0)
            {
                bool hadDevices = DeviceList.Count > 0;
                DeviceList.Clear();
                SelectedDevice = null;
                UpdateDeviceImage(null);
                BatteryLevel = "--";
                BatteryTemperature = "--";
                EstimatedLatencyMs = "--";
                UsbLinkSpeed = "--";
                HardwareModel = "--";
                DiagDeviceStatus = "Disconnected";
                DiagUsbStatus = "Inactive";
                DiagWirelessStatus = "Inactive";
                if (hadDevices)
                {
                    AppendDiagnosticLog("All ADB devices disconnected.", ProcessLogLevel.Warning, LogCategory.Adb);
                }
                SessionStatusText = !string.IsNullOrWhiteSpace(StatusWarning)
                    ? StatusWarning
                    : LocalizationManager.Instance.GetString("Status_NoDevicesDetected");
                return;
            }

            // Populate cached hardware serials & TLS status for IP:port devices
            foreach (var d in rawDevices)
            {
                if (string.IsNullOrWhiteSpace(d.HardwareSerial) &&
                    _hardwareSerialCache.TryGetValue(d.Serial, out string? cachedHw))
                {
                    d.HardwareSerial = cachedHw;
                }
                if (!string.IsNullOrWhiteSpace(d.HardwareSerial))
                {
                    _hardwareSerialCache[d.Serial] = d.HardwareSerial;
                }
                if (_knownTlsSerials.ContainsKey(d.Serial) ||
                    (string.Equals(d.Serial, _pendingUnplugWirelessSerial, StringComparison.OrdinalIgnoreCase) &&
                     !_pendingUnplugUsedLegacyTcpIp))
                {
                    d.IsTlsWireless = true;
                }
            }

            // Trigger async hardware serial resolution for any unknown IP:port target so we can deduplicate it
            var unresolvedWireless = rawDevices
                .Where(d => d.IsConnected && d.IsWireless && string.IsNullOrWhiteSpace(d.HardwareSerial))
                .Select(d => d.Serial)
                .ToList();
            if (unresolvedWireless.Count > 0)
            {
                _ = Task.Run(async () =>
                {
                    bool resolvedAny = false;
                    foreach (string s in unresolvedWireless)
                    {
                        string? hw = await _adbService.GetHardwareSerialAsync(s).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(hw))
                        {
                            _hardwareSerialCache[s] = hw;
                            resolvedAny = true;
                        }
                    }
                    if (resolvedAny)
                    {
                        await RefreshDevicesAsync().ConfigureAwait(false);
                    }
                });
            }

            var filteredDevices = DeduplicateDevices(rawDevices);

            // Update DeviceList in place to prevent clearing ComboBox selection to null
            for (int i = DeviceList.Count - 1; i >= 0; i--)
            {
                if (!filteredDevices.Any(d => d.Serial == DeviceList[i].Serial))
                {
                    var removed = DeviceList[i];
                    DeviceList.RemoveAt(i);
                    AppendDiagnosticLog(
                        $"Device disconnected: {removed.MarketingName} ({LogRedactor.Redact(removed.Serial)}) [{(removed.IsUsb ? "USB" : "Wireless")}]",
                        ProcessLogLevel.Warning,
                        LogCategory.Adb);
                }
            }

            foreach (var d in filteredDevices)
            {
                var existing = DeviceList.FirstOrDefault(x => x.Serial == d.Serial);
                if (existing == null)
                {
                    DeviceList.Add(d);
                    AppendDiagnosticLog(
                        $"Device detected: {d.MarketingName} ({LogRedactor.Redact(d.Serial)}) [{(d.IsUsb ? "USB" : "Wireless")}] State={d.State}",
                        d.IsConnected ? ProcessLogLevel.Success : ProcessLogLevel.Info,
                        LogCategory.Adb);
                }
                else
                {
                    existing.Model = d.Model;
                    existing.Manufacturer = d.Manufacturer;
                    existing.State = d.State;
                    existing.AndroidVersion = d.AndroidVersion;
                    existing.OneUiVersion = d.OneUiVersion;
                    existing.DeXDisplayId = d.DeXDisplayId;
                    existing.Transport = d.Transport;
                    if (!string.IsNullOrWhiteSpace(d.HardwareSerial))
                    {
                        existing.HardwareSerial = d.HardwareSerial;
                    }
                    if (d.IsTlsWireless)
                    {
                        existing.IsTlsWireless = true;
                    }
                }
            }

            var matched = !string.IsNullOrEmpty(previousSerial)
                ? DeviceList.FirstOrDefault(d => d.Serial == previousSerial)
                : null;

            SelectedDevice = matched ?? DeviceList.FirstOrDefault();
            UpdateDeviceImage(SelectedDevice);

            DiagDeviceStatus = SelectedDevice != null && SelectedDevice.IsConnected
                ? $"{SelectedDevice.MarketingName} (Display {(SelectedDevice.DeXDisplayId >= 0 ? SelectedDevice.DeXDisplayId.ToString() : "auto")})"
                : "Disconnected";
            DiagUsbStatus = DeviceList.Any(d => d.IsConnected && d.IsUsb) ? "Connected (USB)" : "Inactive";
            DiagWirelessStatus = DeviceList.Any(d => d.IsConnected && d.IsWireless)
                ? (DeviceList.Any(d => d.IsConnected && d.IsTlsWireless) ? "Connected (TLS Wi-Fi)" : "Connected (TCP/IP Wi-Fi)")
                : "Inactive";
            OnPropertyChanged(nameof(ShowWifiTransitionButton));
            OnPropertyChanged(nameof(CanSwitchToWireless));
            OnPropertyChanged(nameof(RescanButtonWidth));
            OnPropertyChanged(nameof(IsWirelessConnection));
            OnPropertyChanged(nameof(IsQrPairingVisible));
            OnPropertyChanged(nameof(IsNonTlsWarningVisible));
            SwitchToWirelessCommand.NotifyCanExecuteChanged();

            if (ConnectionState == SessionState.Idle && string.IsNullOrWhiteSpace(StatusWarning))
            {
                _hasCompletedInitialScan = true;
                SessionStatusText = string.Format(LocalizationManager.Instance.GetString("Status_FoundDevices"), DeviceList.Count);
            }

            // Restore DeX session and input settings automatically when a previously dropped device reconnects
            if (_pendingAutoReconnect &&
                RestoreInputOnReconnect &&
                ConnectionState == SessionState.Idle &&
                !string.IsNullOrWhiteSpace(_reconnectHardwareSerial))
            {
                var reconnected = DeviceList.FirstOrDefault(d =>
                    d.IsConnected &&
                    (string.Equals(d.HardwareSerial, _reconnectHardwareSerial, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(d.Serial, _reconnectHardwareSerial, StringComparison.OrdinalIgnoreCase)));

                if (reconnected != null)
                {
                    _pendingAutoReconnect = false;
                    _reconnectHardwareSerial = null;
                    SelectedDevice = reconnected;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Device {reconnected.Model} reconnected. Restoring DeX session and input settings...", false));
                    _ = Task.Run(async () => await StartSessionAsync().ConfigureAwait(false));
                }
            }

            _ = Task.Run(async () =>
            {
                await EnrichUnknownDevicesAsync().ConfigureAwait(false);
                await UpdateDeviceTelemetryAsync().ConfigureAwait(false);
            });
        }

        private List<DeviceInfo> DeduplicateDevices(List<DeviceInfo> rawDevices)
        {
            var result = new List<DeviceInfo>();
            var grouped = rawDevices.GroupBy(d =>
                !string.IsNullOrWhiteSpace(d.HardwareSerial) ? d.HardwareSerial : d.Serial,
                StringComparer.OrdinalIgnoreCase);

            foreach (var group in grouped)
            {
                var items = group.ToList();
                var usb = items.FirstOrDefault(d => d.IsUsb && d.IsConnected) ?? items.FirstOrDefault(d => d.IsUsb);
                var tlsWireless = items.FirstOrDefault(d => d.IsWireless && d.IsTlsWireless && d.IsConnected)
                                  ?? items.FirstOrDefault(d => d.IsWireless && d.IsTlsWireless);
                var legacyTcpIp = items.Where(d => d.IsLegacyTcpIp).ToList();

                // Rule 1: Whenever a native TLS connection exists, disable any legacy non-TLS TCP/IP connection
                if (tlsWireless != null && legacyTcpIp.Count > 0)
                {
                    foreach (var legacy in legacyTcpIp)
                    {
                        if (_disconnectedDuplicates.TryAdd(legacy.Serial, 1))
                        {
                            string legacySerial = legacy.Serial;
                            string? usbSerial = usb?.Serial;
                            _ = Task.Run(async () =>
                            {
                                await _adbService.DisableTcpIpModeAsync(null, legacySerial).ConfigureAwait(false);
                                _disconnectedDuplicates.TryRemove(legacySerial, out _);
                            });
                        }
                    }
                }

                // Rule 2: If waiting for user to unplug USB after initiating Wi-Fi transition, keep the target wireless entry active
                if (IsUnplugUsbPromptVisible &&
                    usb != null &&
                    string.Equals(usb.Serial, _pendingUnplugUsbSerial, StringComparison.OrdinalIgnoreCase))
                {
                    var targetWireless = (!string.IsNullOrWhiteSpace(_pendingUnplugWirelessSerial)
                        ? items.FirstOrDefault(d => string.Equals(d.Serial, _pendingUnplugWirelessSerial, StringComparison.OrdinalIgnoreCase))
                        : null) ?? tlsWireless ?? legacyTcpIp.FirstOrDefault();

                    if (targetWireless != null)
                    {
                        result.Add(targetWireless);
                        continue;
                    }
                }

                // Rule 3: When USB is connected in normal state, prefer USB and suppress/disconnect duplicate wireless targets
                if (usb != null)
                {
                    result.Add(usb);
                    foreach (var legacy in legacyTcpIp)
                    {
                        if (_disconnectedDuplicates.TryAdd(legacy.Serial, 1))
                        {
                            string legacySerial = legacy.Serial;
                            _ = Task.Run(async () =>
                            {
                                await _adbService.DisconnectWirelessDeviceAsync(legacySerial).ConfigureAwait(false);
                                _disconnectedDuplicates.TryRemove(legacySerial, out _);
                            });
                        }
                    }
                    continue;
                }

                // Rule 4: Wireless only — prefer TLS wireless over legacy TCP/IP
                if (tlsWireless != null)
                {
                    result.Add(tlsWireless);
                }
                else
                {
                    result.AddRange(items);
                }
            }

            return result;
        }

        private async Task EnrichUnknownDevicesAsync()
        {
            foreach (var dev in DeviceList.ToList())
            {
                if (dev.State == "device" && (dev.Model == "Unknown" || string.IsNullOrWhiteSpace(dev.AndroidVersion)))
                {
                    try
                    {
                        var enriched = await _adbService.QueryDeviceInfoAsync(dev.Serial).ConfigureAwait(false);
                        if (enriched != null && enriched.Model != "Unknown" && !string.IsNullOrWhiteSpace(enriched.Model))
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                dev.Model = enriched.Model;
                                dev.AndroidVersion = enriched.AndroidVersion;
                                dev.OneUiVersion = enriched.OneUiVersion;
                                dev.Manufacturer = enriched.Manufacturer;

                                UpdateDeviceImage(SelectedDevice);
                                OnPropertyChanged(nameof(SelectedDevice));
                                OnPropertyChanged(nameof(DeviceDisplayName));
                                OnPropertyChanged(nameof(DeviceModelCode));
                                OnPropertyChanged(nameof(DeviceFrameLabel));
                                OnPropertyChanged(nameof(SelectedDeviceSummary));
                                OnPropertyChanged(nameof(HasDeviceImage));
                                OnPropertyChanged(nameof(IsDexMode));
                                OnPropertyChanged(nameof(IsMirroringMode));
                                OnPropertyChanged(nameof(StartSessionButtonText));
            OnPropertyChanged(nameof(CriticalErrorTitle));
            OnPropertyChanged(nameof(CriticalErrorDescription));
            OnPropertyChanged(nameof(StatusPillText));
            OnPropertyChanged(nameof(ModeIndicatorText));
            OnPropertyChanged(nameof(SelectedDeviceSummary));
            OnPropertyChanged(nameof(DeviceDisplayName));
            OnPropertyChanged(nameof(DeviceFrameLabel));
            OnPropertyChanged(nameof(ConnectionStatusText));
            OnPropertyChanged(nameof(HardwareModelDisplay));
            OnPropertyChanged(nameof(ScrcpyPathDisplay));
            OnPropertyChanged(nameof(AdbPathDisplay));
                                OnPropertyChanged(nameof(DeviceFrameFallbackText));
                                OnPropertyChanged(nameof(ConnectionDetailsText));
                            });
                        }
                    }
                    catch { }
                }
            }
        }

        #endregion

        #region Commands

        [RelayCommand]
        public void SetBitratePreset(object? parameter)
        {
            if (parameter is int val)
            {
                BitrateMbps = val;
            }
            else if (parameter is string s && int.TryParse(s, out int parsed))
            {
                BitrateMbps = parsed;
            }
        }

        [RelayCommand]
        public void ToggleRecording()
        {
            IsRecording = !IsRecording;
        }

        [RelayCommand]
        public async Task CopyCliCommandAsync()
        {
            try
            {
                string cmd = BuildCliCommandPreview();
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
                {
                    var clipboard = desktop.MainWindow.Clipboard;
                    if (clipboard != null)
                    {
                        await clipboard.SetTextAsync(cmd).ConfigureAwait(false);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"CLI command copied to clipboard: {cmd}", false));
                        });
                        return;
                    }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"CLI Command: {cmd}", false));
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Failed to copy CLI command: {ex.Message}", true));
                });
            }
        }

        [RelayCommand]
        public void RegenerateQrCode()
        {
            StartOrRefreshWirelessPairing(forceRestart: true);
        }

        [RelayCommand]
        public void ToggleQrHelp()
        {
            IsQrHelpOpen = !IsQrHelpOpen;
        }

        [RelayCommand]
        public async Task RevertToWiredAsync()
        {
            string? usbSerial = _pendingUnplugUsbSerial;
            string? wirelessSerial = _pendingUnplugWirelessSerial;
            bool usedLegacyTcpIp = _pendingUnplugUsedLegacyTcpIp;

            IsUnplugUsbPromptVisible = false;
            _pendingUnplugUsbSerial = null;
            _pendingUnplugWirelessSerial = null;
            _pendingUnplugUsedLegacyTcpIp = false;

            if (usedLegacyTcpIp && (!string.IsNullOrWhiteSpace(usbSerial) || !string.IsNullOrWhiteSpace(wirelessSerial)))
            {
                await _adbService.DisableTcpIpModeAsync(usbSerial, wirelessSerial).ConfigureAwait(false);
            }

            await RefreshDevicesAsync().ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!string.IsNullOrWhiteSpace(usbSerial))
                {
                    var usbTarget = DeviceList.FirstOrDefault(d => d.IsUsb && string.Equals(d.Serial, usbSerial, StringComparison.OrdinalIgnoreCase));
                    if (usbTarget != null)
                    {
                        SelectedDevice = usbTarget;
                        UpdateDeviceImage(usbTarget);
                    }
                }
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, "Reverted ADB connection back to wired USB.", false));
            });
        }

        [RelayCommand]
        public void DismissNonTlsWarning()
        {
            IsNonTlsWarningDismissed = true;
        }

        [RelayCommand(CanExecute = nameof(CanSwitchToWireless))]
        public async Task SwitchToWirelessAsync()
        {
            var device = SelectedDevice;
            if (device == null || !device.IsUsb || IsSwitchingToWireless)
            {
                return;
            }

            string usbSerial = device.Serial;
            string hardwareIdentity = !string.IsNullOrWhiteSpace(device.HardwareSerial)
                ? device.HardwareSerial
                : usbSerial;
            bool wasStreamingOnUsb = IsStreaming;

            IsSwitchingToWireless = true;
            StopWirelessPairing();
            SessionStatusText = LocalizationManager.Instance.GetString("Status_SwitchingToWifi");
            AppendDiagnosticLog(
                $"Switching ADB connection for {usbSerial} from USB to Wi-Fi (preferring native TLS; active USB session preserved)...",
                ProcessLogLevel.Info,
                LogCategory.Adb);

            try
            {
                var result = await _adbService.SwitchToTcpIpAsync(usbSerial, 5555).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    if (!string.IsNullOrWhiteSpace(result.TargetSerial))
                    {
                        _hardwareSerialCache[result.TargetSerial] = hardwareIdentity;
                        if (result.IsTls)
                        {
                            _knownTlsSerials[result.TargetSerial] = 1;
                        }
                    }

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _pendingUnplugUsbSerial = usbSerial;
                        _pendingUnplugWirelessSerial = result.TargetSerial;
                        _pendingUnplugUsedLegacyTcpIp = !result.IsTls;
                        UnplugUsbTargetSerial = result.TargetSerial ?? string.Empty;
                        IsNonTlsWarningDismissed = false;
                        IsUnplugUsbPromptVisible = true;
                    });

                    var devices = await _adbService.GetConnectedDevicesAsync().ConfigureAwait(false);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        UpdateDevicesList(devices);
                        if (!string.IsNullOrWhiteSpace(result.TargetSerial))
                        {
                            var wirelessTarget = DeviceList.FirstOrDefault(d => d.Serial.Equals(result.TargetSerial, StringComparison.OrdinalIgnoreCase));
                            if (wirelessTarget != null)
                            {
                                wirelessTarget.IsTlsWireless = result.IsTls;
                                if (string.IsNullOrWhiteSpace(wirelessTarget.HardwareSerial))
                                {
                                    wirelessTarget.HardwareSerial = hardwareIdentity;
                                }
                                SelectedDevice = wirelessTarget;
                                UpdateDeviceImage(wirelessTarget);
                            }
                        }
                        SessionStatusText = result.Message;
                        AppendDiagnosticLog(
                            wasStreamingOnUsb && result.IsTls
                                ? $"{result.Message} Active USB DeX session preserved; seamless wireless handoff armed when USB is unplugged."
                                : result.Message,
                            ProcessLogLevel.Success,
                            LogCategory.Adb);
                    });
                }
                else
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        LastSessionError = result.Message;
                        IsCriticalErrorDismissed = false;
                        SessionStatusText = result.Message;
                        AppendDiagnosticLog(
                            $"Wi-Fi transition failed (USB connection preserved): {result.Message}",
                            ProcessLogLevel.Error,
                            LogCategory.Adb);
                    });
                }
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LastSessionError = ex.Message;
                    IsCriticalErrorDismissed = false;
                    SessionStatusText = ex.Message;
                    AppendDiagnosticLog($"Wi-Fi transition error (USB connection preserved): {ex.Message}", ProcessLogLevel.Error, LogCategory.Adb);
                });
            }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    IsSwitchingToWireless = false;
                    if (!HasSelectedDevice && !_isDisposed)
                    {
                        StartOrRefreshWirelessPairing();
                    }
                });
            }
        }

        private void StartOrRefreshWirelessPairing(bool forceRestart = false)
        {
            if (_isDisposed || HasSelectedDevice || IsSwitchingToWireless)
            {
                return;
            }

            if (!forceRestart && _pairingCts != null && !_pairingCts.IsCancellationRequested)
            {
                return;
            }

            StopWirelessPairing();

            var cts = new CancellationTokenSource();
            _pairingCts = cts;

            var session = _wirelessPairingService.CreateSession();
            try
            {
                PairingQrBitmap = QrCodeBitmapRenderer.Render(session.QrPayload, pixelsPerModule: 5, quietZoneModules: 2);
            }
            catch (Exception ex)
            {
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"QR generation error: {ex.Message}", true));
            }

            WirelessPairingStatusText = LocalizationManager.Instance.GetString("Qr_WaitingForScan");

            _ = Task.Run(async () =>
            {
                try
                {
                    await _wirelessPairingService.StartPairingAsync(session, cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (ReferenceEquals(Interlocked.CompareExchange(ref _pairingCts, null, cts), cts))
                    {
                        try { cts.Dispose(); } catch { }
                    }
                }
            }, cts.Token);
        }

        private void StopWirelessPairing()
        {
            var cts = Interlocked.Exchange(ref _pairingCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        private void OnWirelessPairingStateChanged(object? sender, WirelessPairingStateChangedEventArgs e)
        {
            Dispatcher.UIThread.Post(() =>
            {
                WirelessPairingStatusText = e.State switch
                {
                    WirelessPairingState.WaitingForScan => LocalizationManager.Instance.GetString("Qr_WaitingForScan"),
                    WirelessPairingState.Pairing => LocalizationManager.Instance.GetString("Qr_Pairing"),
                    WirelessPairingState.Connecting => LocalizationManager.Instance.GetString("Qr_Connecting"),
                    WirelessPairingState.Failed => LocalizationManager.Instance.GetString("Qr_Failed"),
                    _ => WirelessPairingStatusText
                };

                if (!string.IsNullOrWhiteSpace(e.Message))
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Wireless pairing: {e.Message}", e.State == WirelessPairingState.Failed));
                }

                if (e.State == WirelessPairingState.Paired)
                {
                    _ = Task.Run(async () =>
                    {
                        await RefreshDevicesAsync().ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(e.TargetSerial))
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                var target = DeviceList.FirstOrDefault(d => d.Serial.Equals(e.TargetSerial, StringComparison.OrdinalIgnoreCase));
                                if (target != null)
                                {
                                    SelectedDevice = target;
                                    UpdateDeviceImage(target);
                                }
                            });
                        }
                    });
                }
            });
        }

        [RelayCommand]
        public async Task RefreshDevicesAsync()
        {
            try
            {
                if (IsAdbDetected)
                {
                    SessionStatusText = LocalizationManager.Instance.GetString("Status_ScanningDevices");
                }
                var devices = await _adbService.GetConnectedDevicesAsync().ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _hasCompletedInitialScan = true;
                    UpdateDevicesList(devices);
                    SessionStatusText = devices.Count > 0
                        ? string.Format(LocalizationManager.Instance.GetString("Status_FoundDevices"), devices.Count)
                        : (!string.IsNullOrWhiteSpace(StatusWarning)
                            ? StatusWarning
                            : LocalizationManager.Instance.GetString("Status_NoDevicesDetected"));
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    SessionStatusText = string.Format(LocalizationManager.Instance.GetString("Status_DeviceScanFailed"), ex.Message);
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Error during device refresh: {ex.Message}", true));
                });
            }
        }

        [RelayCommand]
        public async Task StartSessionAsync()
        {
            if (SelectedDevice == null)
            {
                SessionStatusText = LocalizationManager.Instance.GetString("Status_NoDeviceSelected");
                return;
            }

            if (!await _sessionLock.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    LastSessionError = null;
                    IsCriticalErrorDismissed = false;
                    if (IsScrcpyDetected && IsAdbDetected)
                    {
                        StatusWarning = null;
                    }
                });

                await SaveCurrentSettingsAsync().ConfigureAwait(false);

                if (_stateMachine.CurrentState == SessionState.Error || _stateMachine.CurrentState == SessionState.Teardown)
                {
                    await _stateMachine.FireAsync(SessionTrigger.Reset, "Resetting previous session state").ConfigureAwait(false);
                }

                bool started = await _stateMachine.FireAsync(SessionTrigger.TriggerStart, "Initiating DeX session").ConfigureAwait(false);
                if (!started)
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, "State machine rejected start trigger.", true));
                    return;
                }

                var displaySection = BuildDisplaySection();

                int effectiveDisplayId = 0;

                if (SelectedDevice.IsDexSupported)
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Starting Samsung DeX session for device {SelectedDevice.Model}...", false));

                    // Step 1: Deploy server and activate DeX virtual display
                    await _stateMachine.FireAsync(SessionTrigger.DeviceReady, "Deploying DeX server").ConfigureAwait(false);
                    int? displayId = await _adbService.DeployAndActivateDeXAsync(SelectedDevice.Serial).ConfigureAwait(false);

                    if (!displayId.HasValue || displayId.Value < 0)
                    {
                        string errMsg = "Failed to allocate Samsung DeX virtual display ID.";
                        LogEntries.Push(new ProcessLogEntry(DateTime.Now, errMsg, true));
                        await _stateMachine.FireAsync(SessionTrigger.ErrorOccurred, errMsg).ConfigureAwait(false);
                        return;
                    }

                    effectiveDisplayId = displayId.Value;
                    SelectedDevice.DeXDisplayId = effectiveDisplayId;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"DeX virtual display allocated successfully (Display ID: {effectiveDisplayId})", false));

                    if (effectiveDisplayId > 0 &&
                        ScrcpyExecutionService.TryResolveDisplayDimensions(displaySection, out int targetWidth, out int targetHeight))
                    {
                        bool sizeApplied = await _adbService.SetDisplaySizeAsync(SelectedDevice.Serial, effectiveDisplayId, targetWidth, targetHeight).ConfigureAwait(false);
                        if (sizeApplied)
                        {
                            LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Applied virtual display resolution: {targetWidth}x{targetHeight} (Display ID: {effectiveDisplayId})", false));
                        }
                    }

                    if (SelectedDpi >= 72 && SelectedDpi <= 640 && effectiveDisplayId > 0)
                    {
                        bool dpiApplied = await _adbService.SetDisplayDpiAsync(SelectedDevice.Serial, effectiveDisplayId, SelectedDpi).ConfigureAwait(false);
                        if (dpiApplied)
                        {
                            LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Applied virtual display density: {SelectedDpi} DPI (Display ID: {effectiveDisplayId})", false));
                        }
                    }

                    await _stateMachine.FireAsync(SessionTrigger.ServerDeployed, $"Display ID: {effectiveDisplayId} allocated").ConfigureAwait(false);
                }
                else
                {
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Non-DeX device detected ({SelectedDevice.MarketingName}). Starting screen mirroring on Display 0...", ProcessLogLevel.Warning));
                    await _stateMachine.FireAsync(SessionTrigger.DeviceReady, "Preparing screen mirroring").ConfigureAwait(false);
                    await _stateMachine.FireAsync(SessionTrigger.ServerDeployed, "Display 0 target selected").ConfigureAwait(false);
                    effectiveDisplayId = 0;
                }

                // Step 2: Configure recording if enabled
                string? recordFile = null;
                if (IsRecording)
                {
                    try
                    {
                        string recDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ScrcpyDeX");
                        Directory.CreateDirectory(recDir);
                        recordFile = Path.Combine(recDir, $"DeX_Recording_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
                        LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Recording enabled: {recordFile}", false));
                    }
                    catch (Exception ex)
                    {
                        LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Warning: Could not prepare recording directory: {ex.Message}", ProcessLogLevel.Warning));
                    }
                }

                string? renderDriver = ResolveEffectiveRenderDriver();

                // Step 3: Apply Android pointer speed if sensitivity differs from 1.0x
                _savedPointerSpeed = null;
                _pointerSpeedDeviceSerial = null;
                if (InputEnabled && Math.Abs(MouseSensitivity - 1.0) >= 0.05)
                {
                    try
                    {
                        _savedPointerSpeed = await _adbService.GetPointerSpeedAsync(SelectedDevice.Serial).ConfigureAwait(false);
                        int targetSpeed = AdbService.MapSensitivityToAndroidPointerSpeed(MouseSensitivity);
                        if (await _adbService.SetPointerSpeedAsync(SelectedDevice.Serial, targetSpeed).ConfigureAwait(false))
                        {
                            _pointerSpeedDeviceSerial = SelectedDevice.Serial;
                            LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Applied device pointer speed: {targetSpeed} (sensitivity {MouseSensitivity:0.00}x)", false));
                        }
                    }
                    catch { }
                }

                // Step 4: Build DisplayConfig and start scrcpy
                _userInitiatedStop = false;
                var displayConfig = new DisplayConfig
                {
                    Resolution = SelectedResolution,
                    Width = displaySection.Width ?? 0,
                    Height = displaySection.Height ?? 0,
                    Dpi = SelectedDpi,
                    Fps = SelectedFps,
                    Bitrate = BitrateMbps * 1_000_000,
                    Codec = SelectedCodec,
                    WindowMode = Fullscreen ? "fullscreen" : "normal",
                    InputEnabled = InputEnabled,
                    KeyboardDriver = ResolveEffectiveKeyboardDriver(),
                    MouseDriver = ResolveEffectiveMouseDriver(),
                    ReleaseKey = SelectedReleaseKey,
                    MouseSensitivity = Math.Clamp(MouseSensitivity, 0.25, 3.0),
                    ScrollSensitivity = Math.Clamp(ScrollSensitivity, 0.25, 3.0),
                    StayAwake = StayAwake,
                    TurnScreenOff = TurnScreenOff,
                    RecordFile = recordFile,
                    ForwardShortcuts = ForwardShortcuts,
                    RestoreInputOnReconnect = RestoreInputOnReconnect,
                    AudioEnabled = LowLatencyAudio && !SelectedAudioCodec.Equals("Disabled", StringComparison.OrdinalIgnoreCase),
                    RenderDriver = renderDriver
                };

                bool execOk = await _executionService.StartAsync(displayConfig, SelectedDevice.Serial, effectiveDisplayId).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    UpdateExecutionDiagnosticsFromService();
                    DiagScrcpyProcessStatus = _executionService.IsRunning
                        ? $"Running (PID {_executionService.CurrentProcessId})"
                        : "Exited";
                    DiagProcessTiming = $"Start: {_executionService.LastStartupDurationMs:0} ms";
                });
                if (!execOk)
                {
                    string errMsg = "scrcpy launch failed or exited prematurely.";
                    AppendDiagnosticLog(errMsg, ProcessLogLevel.Error, LogCategory.Session);
                    await _stateMachine.FireAsync(SessionTrigger.ErrorOccurred, errMsg).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                AppendDiagnosticLog($"Exception starting session: {ex.Message}\n{ex}", ProcessLogLevel.Critical, LogCategory.Session);
                await _stateMachine.FireAsync(SessionTrigger.ErrorOccurred, ex.Message).ConfigureAwait(false);
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        [RelayCommand]
        public async Task StopSessionAsync()
        {
            _userInitiatedStop = true;
            _pendingAutoReconnect = false;
            _reconnectHardwareSerial = null;
            await PerformFullTeardownAsync("User requested session stop", SessionShutdownReason.UserStop).ConfigureAwait(false);
        }

        private async Task PerformFullTeardownAsync(string reason, SessionShutdownReason shutdownReason = SessionShutdownReason.UserStop)
        {
            await _sessionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                AppendDiagnosticLog(
                    $"Teardown sequence initiated: {reason} (ShutdownReason: {shutdownReason})",
                    ProcessLogLevel.Info,
                    LogCategory.Session);
                if (_stateMachine.CurrentState != SessionState.Idle && _stateMachine.CurrentState != SessionState.Teardown)
                {
                    await _stateMachine.FireAsync(SessionTrigger.UserStop, reason).ConfigureAwait(false);
                }

                // Step 1: Terminate PC-side scrcpy process cleanly, fallback to kill
                await _executionService.StopAsync(TimeSpan.FromSeconds(2), shutdownReason).ConfigureAwait(false);

                // Step 2: Restore Android pointer speed if modified for this session
                if (_savedPointerSpeed.HasValue && !string.IsNullOrWhiteSpace(_pointerSpeedDeviceSerial))
                {
                    try
                    {
                        await _adbService.SetPointerSpeedAsync(_pointerSpeedDeviceSerial, _savedPointerSpeed.Value).ConfigureAwait(false);
                    }
                    catch { }
                    finally
                    {
                        _savedPointerSpeed = null;
                        _pointerSpeedDeviceSerial = null;
                    }
                }

                // Step 3: Unregister virtual display and reset server on phone via ADB
                string? serial = SelectedDevice?.Serial;
                bool isDex = SelectedDevice?.IsDexSupported ?? false;
                if (!string.IsNullOrWhiteSpace(serial) && isDex)
                {
                    await _adbService.StopDeXSessionAsync(serial).ConfigureAwait(false);
                }

                // Step 4: Reset state machine to Idle (never terminate MainWindow / host process)
                await _stateMachine.FireAsync(SessionTrigger.Reset, "Teardown completed cleanly").ConfigureAwait(false);
                string stoppedMsg = isDex
                    ? "DeX session stopped cleanly. Mobile display restored and ScrcpyDeX host remains active."
                    : "Screen mirroring session stopped cleanly. ScrcpyDeX host remains active.";
                AppendDiagnosticLog(stoppedMsg, ProcessLogLevel.Success, LogCategory.Session);

                if (_pendingAutoReconnect && RestoreInputOnReconnect && !string.IsNullOrWhiteSpace(_reconnectHardwareSerial))
                {
                    _ = Task.Run(async () => await RefreshDevicesAsync().ConfigureAwait(false));
                }
            }
            catch (Exception ex)
            {
                AppendDiagnosticLog($"Error during session teardown: {ex.Message}\n{ex}", ProcessLogLevel.Error, LogCategory.Session);
                await _stateMachine.FireAsync(SessionTrigger.Reset, "Teardown error fallback").ConfigureAwait(false);
            }
            finally
            {
                _sessionLock.Release();
            }
        }

        [RelayCommand]
        public Task BrowseScrcpyPathAsync() =>
            BrowseExecutablePathAsync(
                title: "Select scrcpy Executable",
                windowsPatterns: new[] { "scrcpy.exe" },
                validateBinary: path => ScrcpyPathResolver.TryValidateScrcpyExecutable(path, out _),
                invalidStatusKey: "Status_InvalidScrcpyExecutable",
                applyPath: path =>
                {
                    ScrcpyPath = path;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Custom scrcpy path set to: {path}", false));
                });

        [RelayCommand]
        public Task BrowseAdbPathAsync() =>
            BrowseExecutablePathAsync(
                title: "Select adb Executable",
                windowsPatterns: new[] { "adb.exe" },
                validateBinary: path => ScrcpyPathResolver.TryValidateAdbExecutable(path),
                invalidStatusKey: "Status_InvalidAdbExecutable",
                applyPath: path =>
                {
                    AdbPath = path;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Custom adb path set to: {path}", false));
                });

        private async Task BrowseExecutablePathAsync(
            string title,
            string[] windowsPatterns,
            Func<string, bool> validateBinary,
            string invalidStatusKey,
            Action<string> applyPath)
        {
            var storageProvider = GetStorageProvider();
            if (storageProvider == null)
            {
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, "File picker unavailable on current window lifetime.", true));
                return;
            }

            try
            {
                var options = new FilePickerOpenOptions
                {
                    Title = title,
                    AllowMultiple = false
                };

                if (OperatingSystem.IsWindows())
                {
                    options.FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Executable Files (*.exe)") { Patterns = windowsPatterns },
                        FilePickerFileTypes.All
                    };
                }

                var files = await storageProvider.OpenFilePickerAsync(options).ConfigureAwait(false);
                if (files != null && files.Count > 0)
                {
                    var localPath = files[0].TryGetLocalPath();
                    if (!string.IsNullOrEmpty(localPath))
                    {
                        bool isValid = await Task.Run(() => validateBinary(localPath)).ConfigureAwait(false);
                        if (!isValid)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                string msg = LocalizationManager.Instance.GetString(invalidStatusKey);
                                SessionStatusText = msg;
                                LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"{msg} ({localPath})", ProcessLogLevel.Error));
                            });
                            return;
                        }

                        await Dispatcher.UIThread.InvokeAsync(async () =>
                        {
                            applyPath(localPath);
                            await VerifyScrcpyExecutableAsync().ConfigureAwait(false);
                            await SaveCurrentSettingsAsync().ConfigureAwait(false);
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Error selecting executable path: {ex.Message}", true));
            }
        }

        [RelayCommand]
        public async Task RunDoctorAsync()
        {
            var report = await Task.Run(() =>
                EnvironmentDoctorService.Instance.RunCrossPlatformChecks(ScrcpyPath, AdbPath)).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ApplyDiagnosticReport(report);
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Environment Doctor: {DoctorSummaryText}", report.HasErrors));
                foreach (var item in report.Items.Where(i => i.Status != DiagnosticStatus.Pass))
                {
                    var level = item.Status == DiagnosticStatus.Error ? ProcessLogLevel.Error : ProcessLogLevel.Warning;
                    LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Doctor [{item.Name}]: {item.Summary}", level));
                }
            });
        }

        [RelayCommand]
        public void ToggleDoctor()
        {
            IsDoctorOpen = !IsDoctorOpen;
            if (IsDoctorOpen)
            {
                _ = RunDoctorAsync();
            }
        }

        [RelayCommand]
        public void CloseDoctor()
        {
            IsDoctorOpen = false;
        }

        [RelayCommand]
        public void ClearLogs()
        {
            LogEntries.ClearAll();
            _diagnosticLog.Clear();
            AppendDiagnosticLog("Terminal logs cleared.", ProcessLogLevel.Info, LogCategory.Application);
        }

        [RelayCommand]
        public async Task CopyTerminalLogsAsync()
        {
            try
            {
                if (LogEntries.Count == 0)
                {
                    return;
                }

                var sb = new System.Text.StringBuilder();
                var serials = BuildKnownSerialsForRedaction();
                foreach (var entry in LogEntries)
                {
                    string formatted = entry.ToString();
                    sb.AppendLine(RedactSensitiveLogs ? LogRedactor.Redact(formatted, serials) : formatted);
                }
                string allLogs = sb.ToString();

                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
                {
                    var clipboard = desktop.MainWindow.Clipboard;
                    if (clipboard != null)
                    {
                        await clipboard.SetTextAsync(allLogs).ConfigureAwait(false);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            AppendDiagnosticLog("Complete logs copied to clipboard (privacy redaction applied).", ProcessLogLevel.Success, LogCategory.Application);
                        });
                        return;
                    }
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AppendDiagnosticLog("Clipboard is not available.", ProcessLogLevel.Warning, LogCategory.Application);
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AppendDiagnosticLog($"Failed to copy terminal logs: {ex.Message}", ProcessLogLevel.Error, LogCategory.Application);
                });
            }
        }

        public async Task CopySelectedLogsAsync(string? selectedText)
        {
            if (string.IsNullOrWhiteSpace(selectedText))
            {
                await CopyTerminalLogsAsync().ConfigureAwait(false);
                return;
            }

            try
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
                {
                    var clipboard = desktop.MainWindow.Clipboard;
                    if (clipboard != null)
                    {
                        string textToCopy = RedactSensitiveLogs
                            ? LogRedactor.Redact(selectedText, BuildKnownSerialsForRedaction())
                            : selectedText;
                        await clipboard.SetTextAsync(textToCopy).ConfigureAwait(false);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            AppendDiagnosticLog("Selected logs copied to clipboard.", ProcessLogLevel.Success, LogCategory.Application);
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AppendDiagnosticLog($"Failed to copy selected logs: {ex.Message}", ProcessLogLevel.Error, LogCategory.Application);
                });
            }
        }

        [RelayCommand]
        public Task ExportLogsTxtAsync() => ExportLogsAsync(isJson: false);

        [RelayCommand]
        public Task ExportLogsJsonAsync() => ExportLogsAsync(isJson: true);

        private async Task ExportLogsAsync(bool isJson)
        {
            try
            {
                var serials = BuildKnownSerialsForRedaction();
                var storageProvider = GetStorageProvider();
                string? targetPath = null;

                if (storageProvider != null)
                {
                    var options = new FilePickerSaveOptions
                    {
                        Title = isJson ? "Export Diagnostic Logs (JSON)" : "Export Diagnostic Logs (TXT)",
                        SuggestedFileName = $"scrcpydex_diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.{(isJson ? "json" : "log")}",
                        DefaultExtension = isJson ? "json" : "log"
                    };

                    var file = await storageProvider.SaveFilePickerAsync(options).ConfigureAwait(false);
                    targetPath = file?.TryGetLocalPath();
                }

                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    string logDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "ScrcpyDeX",
                        "Logs");
                    targetPath = Path.Combine(logDir, $"scrcpydex_diagnostics_{DateTime.Now:yyyyMMdd_HHmmss}.{(isJson ? "json" : "txt")}");
                }

                if (isJson)
                {
                    await _diagnosticLog.ExportToJsonAsync(targetPath, serials, RedactSensitiveLogs).ConfigureAwait(false);
                }
                else
                {
                    await _diagnosticLog.ExportToTxtAsync(targetPath, serials, RedactSensitiveLogs).ConfigureAwait(false);
                }

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AppendDiagnosticLog($"Exported diagnostic logs to: {targetPath}", ProcessLogLevel.Success, LogCategory.Diagnostics);
                });
            }
            catch (Exception ex)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    AppendDiagnosticLog($"Failed to export logs: {ex.Message}", ProcessLogLevel.Error, LogCategory.Diagnostics);
                });
            }
        }

        [RelayCommand]
        public async Task RunInputDiagnosticsTestAsync()
        {
            AppendDiagnosticLog("=== Input Hardware & Transport Diagnostic Test Started ===", ProcessLogLevel.Info, LogCategory.Diagnostics);
            RefreshPhysicalInputInventory(logResults: true);

            string kbdMode = ResolveEffectiveKeyboardDriver();
            string mouseMode = ResolveEffectiveMouseDriver();
            AppendDiagnosticLog(
                $"Configured modes: Keyboard={kbdMode}, Mouse={mouseMode}, ForwardShortcuts={ForwardShortcuts}, InputEnabled={InputEnabled}",
                ProcessLogLevel.Debug,
                LogCategory.Diagnostics);

            if (SelectedDevice != null && SelectedDevice.IsConnected)
            {
                var uhid = await _adbService.VerifyUhidInputDevicesAsync(SelectedDevice.Serial).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    DiagUhidStatus = uhid.Summary;
                    var level = (uhid.KeyboardEnabled && uhid.MouseEnabled)
                        ? ProcessLogLevel.Success
                        : (uhid.KeyboardDetected || uhid.MouseDetected ? ProcessLogLevel.Warning : ProcessLogLevel.Info);
                    AppendDiagnosticLog(
                        $"Android dumpsys input check ({LogRedactor.Redact(SelectedDevice.Serial)}): {uhid.Summary}",
                        level,
                        LogCategory.Diagnostics);
                });
            }
            else
            {
                AppendDiagnosticLog("Android dumpsys input check skipped (no ADB device currently connected).", ProcessLogLevel.Warning, LogCategory.Diagnostics);
            }

            UpdateExecutionDiagnosticsFromService();
            AppendDiagnosticLog("=== Input Hardware & Transport Diagnostic Test Completed ===", ProcessLogLevel.Info, LogCategory.Diagnostics);
        }

        public void AppendDiagnosticLog(
            string message,
            ProcessLogLevel level = ProcessLogLevel.Info,
            LogCategory category = LogCategory.General,
            LogClockSource clockSource = LogClockSource.HostLocal)
        {
            var entry = new ProcessLogEntry(DateTimeOffset.Now, message, level, category, clockSource);
            LogEntries.Push(entry);
            _diagnosticLog.Record(entry);
        }

        public void RefreshPhysicalInputInventory(bool logResults = false)
        {
            var inv = InputDiagnosticsService.DetectPhysicalInputDevices();
            string kbdSummary = inv.KeyboardCount > 0
                ? $"{inv.KeyboardCount} detected ({string.Join(", ", inv.KeyboardNames.Take(2))})"
                : "None detected";
            string mouseSummary = inv.MouseCount > 0
                ? $"{inv.MouseCount} detected ({string.Join(", ", inv.MouseNames.Take(2))})"
                : "None detected";

            DiagPhysicalKeyboardStatus = kbdSummary;
            DiagPhysicalMouseStatus = mouseSummary;

            if (logResults)
            {
                AppendDiagnosticLog(
                    $"HID Inventory ({inv.DetectionSource}): Keyboards={kbdSummary} | Mice/Touchpads={mouseSummary}",
                    (inv.KeyboardCount > 0 && inv.MouseCount > 0) ? ProcessLogLevel.Success : ProcessLogLevel.Warning,
                    LogCategory.Diagnostics);
            }
        }

        public void RecordUiKeyboardActivity(string? eventCategory = null)
        {
            DiagKeyboardEventCount++;
            DiagLastKeyboardEventTime = DateTime.Now.ToString("HH:mm:ss.fff");
            _diagnosticLog.RecordRateLimited(
                "ui-keyboard-activity",
                TimeSpan.FromSeconds(5),
                $"MainWindow keyboard activity ({eventCategory ?? "key"}) active (events: {DiagKeyboardEventCount}, active transport: {DiagKeyboardTransport}).",
                ProcessLogLevel.Trace,
                LogCategory.InputKeyboard);
        }

        public void RecordUiMouseActivity(string? eventKind = null)
        {
            DiagMouseEventCount++;
            DiagLastMouseEventTime = DateTime.Now.ToString("HH:mm:ss.fff");
            _diagnosticLog.RecordRateLimited(
                "ui-mouse-activity",
                TimeSpan.FromSeconds(5),
                $"MainWindow pointer activity ({eventKind ?? "pointer"}) active (events: {DiagMouseEventCount}, active transport: {DiagMouseTransport}).",
                ProcessLogLevel.Trace,
                LogCategory.InputMouse);
        }

        public void RecordUiFocusChanged(bool focused)
        {
            AppendDiagnosticLog(
                focused
                    ? "ScrcpyDeX host window acquired keyboard/pointer focus."
                    : "ScrcpyDeX host window lost focus (scrcpy SDL window handles DeX input when focused).",
                ProcessLogLevel.Trace,
                LogCategory.Diagnostics);
        }

        public void ReportUnexpectedException(Exception ex, string source)
        {
            Dispatcher.UIThread.Post(() =>
            {
                AppendDiagnosticLog(
                    $"Unhandled exception ({source}): {ex.Message}\n{ex.StackTrace}",
                    ProcessLogLevel.Critical,
                    LogCategory.Application);
            });
        }

        public void RecordApplicationExit(int exitCode = 0)
        {
            try
            {
                AppendDiagnosticLog(
                    $"ScrcpyDeX host application exiting (ExitCode: {exitCode}, ShutdownReason: {SessionShutdownReason.ApplicationExit}).",
                    ProcessLogLevel.Info,
                    LogCategory.Application);
                _executionService.StopAsync(TimeSpan.FromSeconds(1), SessionShutdownReason.ApplicationExit)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();
            }
            catch { }
        }

        private void UpdateExecutionDiagnosticsFromService()
        {
            DiagKeyboardTransport = _executionService.ActiveKeyboardTransport;
            DiagMouseTransport = _executionService.ActiveMouseTransport;
            DiagUhidStatus = _executionService.UhidInitializationStatus;
            DiagSdkFallbackStatus = _executionService.SdkFallbackActive ? "Active (Fallback engaged)" : "Standby";
            DiagInputForwardingState = InputEnabled
                ? (_executionService.IsRunning ? "Forwarding via scrcpy" : "Ready")
                : "Disabled in Settings";
            DiagLastShutdownReason = _executionService.LastShutdownReason.ToString();
            if (_executionService.LastStartupDurationMs > 0 || _executionService.LastShutdownDurationMs > 0)
            {
                DiagProcessTiming = $"Start: {_executionService.LastStartupDurationMs:0} ms | Stop: {_executionService.LastShutdownDurationMs:0} ms";
            }
        }

        private IReadOnlyList<string> BuildKnownSerialsForRedaction()
        {
            var serials = new List<string>();
            if (SelectedDevice != null)
            {
                if (!string.IsNullOrWhiteSpace(SelectedDevice.Serial)) serials.Add(SelectedDevice.Serial);
                if (!string.IsNullOrWhiteSpace(SelectedDevice.HardwareSerial)) serials.Add(SelectedDevice.HardwareSerial);
            }
            foreach (var d in DeviceList)
            {
                if (!string.IsNullOrWhiteSpace(d.Serial)) serials.Add(d.Serial);
                if (!string.IsNullOrWhiteSpace(d.HardwareSerial)) serials.Add(d.HardwareSerial);
            }
            return serials;
        }

        [RelayCommand]
        public async Task ChangeLanguageAsync(string? cultureCode)
        {
            if (string.IsNullOrWhiteSpace(cultureCode))
            {
                return;
            }

            SetLanguageInternal(cultureCode);
            await SaveCurrentSettingsAsync().ConfigureAwait(false);
        }

        private void SetLanguageInternal(string cultureCode)
        {
            LocalizationManager.Instance.SetCulture(cultureCode);
            CurrentLanguage = LocalizationManager.Instance.CurrentCulture.Name;
            CurrentLanguageCode = ResolveLanguageCode(CurrentLanguage);

            _isSyncingLanguageOption = true;
            try
            {
                SelectedLanguageOption = CurrentLanguageCode switch
                {
                    "PT" => AvailableLanguageOptions[1],
                    "ES" => AvailableLanguageOptions[2],
                    "FR" => AvailableLanguageOptions[3],
                    "DE" => AvailableLanguageOptions[4],
                    "ZH" => AvailableLanguageOptions[5],
                    _ => AvailableLanguageOptions[0]
                };
            }
            finally
            {
                _isSyncingLanguageOption = false;
            }

            OnPropertyChanged(nameof(StartSessionButtonText));
            OnPropertyChanged(nameof(CriticalErrorTitle));
            OnPropertyChanged(nameof(CriticalErrorDescription));
            OnPropertyChanged(nameof(StatusPillText));
            OnPropertyChanged(nameof(ModeIndicatorText));
            OnPropertyChanged(nameof(SelectedDeviceSummary));
            OnPropertyChanged(nameof(DeviceDisplayName));
            OnPropertyChanged(nameof(DeviceFrameLabel));
            OnPropertyChanged(nameof(ConnectionStatusText));
            OnPropertyChanged(nameof(HardwareModelDisplay));
            OnPropertyChanged(nameof(ScrcpyPathDisplay));
            OnPropertyChanged(nameof(AdbPathDisplay));

            if (!IsScrcpyDetected)
            {
                StatusWarning = LocalizationManager.Instance.GetString("Status_ScrcpyNotDetected");
            }
            else if (!IsAdbDetected)
            {
                StatusWarning = LocalizationManager.Instance.GetString("Status_AdbNotDetected");
            }

            if (ConnectionState == SessionState.Idle)
            {
                if (!string.IsNullOrWhiteSpace(StatusWarning))
                {
                    SessionStatusText = StatusWarning;
                }
                else if (DeviceList.Count > 0)
                {
                    SessionStatusText = string.Format(LocalizationManager.Instance.GetString("Status_FoundDevices"), DeviceList.Count);
                }
                else if (_hasCompletedInitialScan)
                {
                    SessionStatusText = LocalizationManager.Instance.GetString("Status_NoDevicesDetected");
                }
                else
                {
                    SessionStatusText = LocalizationManager.Instance.GetString("Status_IdleReady");
                }
            }

            foreach (var cat in FaqCategories)
            {
                cat.RefreshLocalizedStrings();
            }
            foreach (var item in AllFaqItems)
            {
                item.RefreshLocalizedStrings();
            }
            ApplyFaqFilter();
        }

        [RelayCommand]
        public void ToggleSettings()
        {
            if (IsSettingsOpen)
            {
                CloseSettings();
            }
            else
            {
                IsFaqOpen = false;
                IsSettingsOpen = true;
            }
        }

        [RelayCommand]
        public void OpenSettings()
        {
            IsFaqOpen = false;
            IsSettingsOpen = true;
        }

        [RelayCommand]
        public void CloseSettings()
        {
            IsSettingsOpen = false;
            _ = SaveCurrentSettingsAsync();
        }

        [RelayCommand]
        public void OpenConsoleWindow()
        {
            OpenConsoleWindowRequested?.Invoke();
        }

        [RelayCommand]
        public void OpenFaqFromSettings()
        {
            IsSettingsOpen = false;
            IsFaqOpen = true;
            _ = RunDoctorAsync();
        }

        [RelayCommand]
        public async Task RevalidateEnvironmentAsync()
        {
            LastSessionError = null;
            IsCriticalErrorDismissed = false;
            if (IsScrcpyDetected && IsAdbDetected)
            {
                StatusWarning = null;
            }
            if (_stateMachine.CurrentState == SessionState.Error)
            {
                await _stateMachine.FireAsync(SessionTrigger.Reset, "User revalidated after error").ConfigureAwait(false);
            }
            await VerifyScrcpyExecutableAsync().ConfigureAwait(false);
            await RefreshDevicesAsync().ConfigureAwait(false);
        }

        [RelayCommand]
        public async Task DismissCriticalErrorAsync()
        {
            LastSessionError = null;
            IsCriticalErrorDismissed = true;
            if (IsScrcpyDetected && IsAdbDetected)
            {
                StatusWarning = null;
            }
            if (_stateMachine.CurrentState == SessionState.Error)
            {
                await _stateMachine.FireAsync(SessionTrigger.Reset, "User dismissed session error").ConfigureAwait(false);
            }
        }

        [RelayCommand]
        public void OpenSettingsFromError()
        {
            IsFaqOpen = false;
            IsSettingsOpen = true;
        }

        [RelayCommand]
        public void ToggleFaq()
        {
            if (IsFaqOpen)
            {
                IsFaqOpen = false;
            }
            else
            {
                IsSettingsOpen = false;
                IsFaqOpen = true;
                _ = RunDoctorAsync();
            }
        }

        [RelayCommand]
        public void CloseFaq()
        {
            IsFaqOpen = false;
        }

        [RelayCommand]
        public void SelectFaqCategory(string? categoryId)
        {
            if (string.IsNullOrWhiteSpace(categoryId)) return;

            SelectedFaqCategoryId = categoryId;
            foreach (var cat in FaqCategories)
            {
                cat.IsSelected = string.Equals(cat.Id, categoryId, StringComparison.OrdinalIgnoreCase);
            }
            ApplyFaqFilter();
        }

        [RelayCommand]
        public void ToggleFaqItemExpanded(FaqItem? item)
        {
            if (item != null)
            {
                item.IsExpanded = !item.IsExpanded;
            }
        }

        [RelayCommand]
        public async Task CopyFaqCommandTextAsync(string? commandText)
        {
            if (string.IsNullOrWhiteSpace(commandText)) return;

            try
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
                {
                    var clipboard = desktop.MainWindow.Clipboard;
                    if (clipboard != null)
                    {
                        await clipboard.SetTextAsync(commandText).ConfigureAwait(false);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Command copied to clipboard: {commandText}", false));
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                LogEntries.Push(new ProcessLogEntry(DateTime.Now, $"Failed to copy command: {ex.Message}", true));
            }
        }

        private void ApplyFaqFilter()
        {
            FilteredFaqItems.Clear();
            string query = (FaqSearchQuery ?? string.Empty).Trim();
            string category = SelectedFaqCategoryId ?? "All";

            var culture = LocalizationManager.Instance.CurrentCulture;

            foreach (var item in AllFaqItems)
            {
                if (category != "All" && !string.Equals(item.CategoryId, category, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(query))
                {
                    bool matchTitle = culture.CompareInfo.IndexOf(item.Title, query, CompareOptions.IgnoreCase) >= 0;
                    bool matchSymptom = culture.CompareInfo.IndexOf(item.Symptom, query, CompareOptions.IgnoreCase) >= 0;
                    bool matchCause = culture.CompareInfo.IndexOf(item.Cause, query, CompareOptions.IgnoreCase) >= 0;
                    bool matchSolution = culture.CompareInfo.IndexOf(item.Solution, query, CompareOptions.IgnoreCase) >= 0;
                    bool matchCommand = item.CommandCode != null && item.CommandCode.Contains(query, StringComparison.OrdinalIgnoreCase);

                    if (!matchTitle && !matchSymptom && !matchCause && !matchSolution && !matchCommand)
                    {
                        continue;
                    }
                }

                FilteredFaqItems.Add(item);
            }

            OnPropertyChanged(nameof(HasNoFaqResults));
        }

        public bool HasNoFaqResults => FilteredFaqItems.Count == 0;

        private static string ResolveLanguageCode(string cultureCode)
        {
            if (cultureCode.StartsWith("pt", StringComparison.OrdinalIgnoreCase))
            {
                return "PT";
            }
            if (cultureCode.StartsWith("es", StringComparison.OrdinalIgnoreCase))
            {
                return "ES";
            }
            if (cultureCode.StartsWith("de", StringComparison.OrdinalIgnoreCase))
            {
                return "DE";
            }
            if (cultureCode.StartsWith("fr", StringComparison.OrdinalIgnoreCase))
            {
                return "FR";
            }
            if (cultureCode.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return "ZH";
            }
            return "EN";
        }

        private IStorageProvider? GetStorageProvider()
        {
            if (_storageProvider != null) return _storageProvider;

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow != null)
            {
                return TopLevel.GetTopLevel(desktop.MainWindow)?.StorageProvider;
            }

            return null;
        }

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _telemetryTimer?.Stop();
            StopWirelessPairing();
            _stateMachine.StateChanged -= OnStateMachineStateChanged;
            _executionService.StreamingStarted -= OnExecutionStreamingStarted;
            _executionService.ProcessExited -= OnExecutionProcessExited;
            _executionService.SessionStopped -= OnExecutionSessionStopped;
            _executionService.ErrorOccurred -= OnExecutionErrorOccurred;
            _executionService.LogReceived -= OnExecutionLogReceived;
            _deviceTracker.DevicesChanged -= OnDeviceTrackerDevicesChanged;
            _wirelessPairingService.StateChanged -= OnWirelessPairingStateChanged;

            _ = _deviceTracker.DisposeAsync();
            _executionService.Dispose();
            _diagnosticLog.Dispose();
            _sessionLock.Dispose();
        }

        #endregion
    }
}
