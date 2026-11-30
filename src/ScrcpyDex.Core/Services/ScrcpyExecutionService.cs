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
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScrcpyDex.Core.Configuration;
using ScrcpyDex.Core.Diagnostics;
using ScrcpyDex.Core.IO;
using ScrcpyDex.Core.Lifecycle;
using ScrcpyDex.Core.Platform;
using ScrcpyDex.Models;

namespace ScrcpyDex.Services
{
    public interface IScrcpyExecutionService : IAsyncDisposable, IDisposable
    {
        bool IsRunning { get; }
        int? CurrentProcessId { get; }
        string? ResolvedScrcpyPath { get; }
        string? ResolvedServerJarPath { get; }
        string ActiveKeyboardTransport => "unknown";
        string ActiveMouseTransport => "unknown";
        string UhidInitializationStatus => "Not Started";
        bool SdkFallbackActive => false;
        int? LastExitCode => null;
        SessionShutdownReason LastShutdownReason => SessionShutdownReason.None;
        double LastStartupDurationMs => 0;
        double LastShutdownDurationMs => 0;

        event EventHandler? StreamingStarted;
        event EventHandler<int>? ProcessExited;
        event EventHandler<SessionShutdownReason>? SessionStopped { add { } remove { } }
        event EventHandler<string>? ErrorOccurred;
        event EventHandler<ProcessLogEntry>? LogReceived;

        Task<bool> StartAsync(ScrcpyDeXSettings settings, string? serial = null, int? displayId = null, CancellationToken ct = default);
        Task<bool> StartAsync(DisplayConfig config, string? serial = null, int? displayId = null, CancellationToken ct = default);
        Task StopAsync(TimeSpan? timeout = null);
        Task StopAsync(TimeSpan? timeout, SessionShutdownReason reason) => StopAsync(timeout);
    }

    /// <summary>
    /// Service for launching and managing the scrcpy process.
    /// Spawns the scrcpy process, assigns it to a Windows Job Object for process cleanup, and streams I/O asynchronously.
    /// </summary>
    public sealed class ScrcpyExecutionService : IScrcpyExecutionService
    {
        private readonly IProcessLifetimeManager _lifetimeManager;
        private readonly AdbService? _adbService;
        private readonly string? _customScrcpyPath;
        private readonly string? _customServerJarPath;

        private Process? _currentProcess;
        private NonBlockingProcessStream? _processStream;
        private TaskCompletionSource<int>? _exitTcs;
        private readonly object _stateLock = new object();
        private bool _isDisposed;
        private bool _streamingStartedFired;
        private bool _stopping;
        private bool _uhidFailureDetected;
        private bool _suppressStartupFallbackEvents;

        public bool IsRunning
        {
            get
            {
                lock (_stateLock)
                {
                    return _currentProcess != null && !_currentProcess.HasExited;
                }
            }
        }

        public int? CurrentProcessId
        {
            get
            {
                lock (_stateLock)
                {
                    try
                    {
                        return (_currentProcess != null && !_currentProcess.HasExited) ? _currentProcess.Id : null;
                    }
                    catch
                    {
                        return null;
                    }
                }
            }
        }

        public string? ResolvedScrcpyPath { get; private set; }
        public string? ResolvedServerJarPath { get; private set; }
        public string ActiveKeyboardTransport { get; private set; } = "unknown";
        public string ActiveMouseTransport { get; private set; } = "unknown";
        public string UhidInitializationStatus { get; private set; } = "Not Started";
        public bool SdkFallbackActive { get; private set; }
        public int? LastExitCode { get; private set; }
        public SessionShutdownReason LastShutdownReason { get; private set; } = SessionShutdownReason.None;
        public double LastStartupDurationMs { get; private set; }
        public double LastShutdownDurationMs { get; private set; }

        public event EventHandler? StreamingStarted;
        public event EventHandler<int>? ProcessExited;
        public event EventHandler<SessionShutdownReason>? SessionStopped;
        public event EventHandler<string>? ErrorOccurred;
        public event EventHandler<ProcessLogEntry>? LogReceived;

        public ScrcpyExecutionService(
            IProcessLifetimeManager? lifetimeManager = null,
            AdbService? adbService = null,
            string? customScrcpyPath = null,
            string? customServerJarPath = null)
        {
            _lifetimeManager = lifetimeManager ?? PlatformLifetimeManager.Default;
            _adbService = adbService;
            _customScrcpyPath = customScrcpyPath;
            _customServerJarPath = customServerJarPath;

            ResolvedScrcpyPath = ScrcpyPathResolver.ResolveScrcpyExecutable(_customScrcpyPath);
            ResolvedServerJarPath = ScrcpyPathResolver.ResolveServerJar(_customServerJarPath);
        }

        /// <summary>
        /// Starts scrcpy directly with parameters mapped from ScrcpyDeXSettings.
        /// Supports automatic UHID -> SDK fallback when keyboard or mouse mode is set to 'auto'.
        /// </summary>
        public async Task<bool> StartAsync(
            ScrcpyDeXSettings settings,
            string? serial = null,
            int? displayId = null,
            CancellationToken ct = default)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            // Resolve scrcpy binary
            string scrcpyPath = ScrcpyPathResolver.ResolveScrcpyExecutable(settings.Paths?.ScrcpyPath ?? _customScrcpyPath);
            ResolvedScrcpyPath = scrcpyPath;

            if (!File.Exists(scrcpyPath) && scrcpyPath != "scrcpy.exe" && scrcpyPath != "scrcpy")
            {
                throw new FileNotFoundException($"scrcpy executable not found at '{scrcpyPath}'. Please verify installation.", scrcpyPath);
            }

            // Resolve or query DeX display ID and Android SDK level if not provided
            int? effectiveDisplayId = displayId;
            int? androidSdkVersion = null;
            if (!string.IsNullOrWhiteSpace(serial) && _adbService != null)
            {
                if (!effectiveDisplayId.HasValue)
                {
                    try
                    {
                        effectiveDisplayId = await _adbService.FindDeXDisplayIdAsync(serial, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Fallback to scrcpy autodetection
                    }
                }

                try
                {
                    androidSdkVersion = await _adbService.GetAndroidSdkVersionAsync(serial, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Best effort SDK detection
                }
            }

            bool isSplitDesktopDisplay = false;
            if (!string.IsNullOrWhiteSpace(serial) &&
                _adbService != null &&
                effectiveDisplayId.HasValue &&
                effectiveDisplayId.Value > 0 &&
                settings.Input?.Enabled == true)
            {
                try
                {
                    isSplitDesktopDisplay = await _adbService.IsSplitDesktopDisplayActiveAsync(
                        serial, effectiveDisplayId.Value, ct).ConfigureAwait(false);
                }
                catch { }
            }

            ScrcpyDeXSettings launchSettings = settings;
            bool allowFallback = true;
            if (isSplitDesktopDisplay)
            {
                launchSettings = CreateSdkTransportSettings(settings);
                allowFallback = false;
                LogReceived?.Invoke(this, new ProcessLogEntry(
                    DateTimeOffset.Now,
                    $"One UI split Desktop display detected (Display ID: {effectiveDisplayId}). Selecting SDK keyboard & mouse transport for full video and input compatibility.",
                    ProcessLogLevel.Info,
                    LogCategory.Diagnostics,
                    LogClockSource.HostLocal));
            }

            return await StartCoreAsync(
                scrcpyPath,
                launchSettings,
                serial,
                effectiveDisplayId,
                androidSdkVersion,
                allowUhidFallback: allowFallback,
                ct).ConfigureAwait(false);
        }

        private async Task<bool> StartCoreAsync(
            string scrcpyPath,
            ScrcpyDeXSettings settings,
            string? serial,
            int? effectiveDisplayId,
            int? androidSdkVersion,
            bool allowUhidFallback,
            CancellationToken ct)
        {
            var startupSw = Stopwatch.StartNew();
            TaskCompletionSource<int> exitTcs;
            lock (_stateLock)
            {
                if (IsRunning)
                {
                    throw new InvalidOperationException("A scrcpy session is already running. Call StopAsync() first.");
                }
                _stopping = false;
                _streamingStartedFired = false;
                _uhidFailureDetected = false;
                _suppressStartupFallbackEvents = allowUhidFallback && CanAttemptUhidFallback(settings);
                exitTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                _exitTcs = exitTcs;
            }

            bool inputEnabled = settings.Input?.Enabled ?? true;
            ActiveKeyboardTransport = inputEnabled ? ResolveEffectiveKeyboardDriver(settings.Input, androidSdkVersion) : "disabled";
            ActiveMouseTransport = inputEnabled ? ResolveEffectiveMouseDriver(settings.Input, androidSdkVersion) : "disabled";
            SdkFallbackActive = !allowUhidFallback;
            UhidInitializationStatus = (ActiveKeyboardTransport == "uhid" || ActiveMouseTransport == "uhid")
                ? "Initializing..."
                : (SdkFallbackActive ? "Fallback to SDK" : "Not Used (SDK/Disabled)");

            // Build argument list and SDL3 input environment variables
            var argsList = BuildArgumentsList(settings, serial, effectiveDisplayId, androidSdkVersion);
            var envVars = BuildEnvironmentVariables(settings);

            var psi = new ProcessStartInfo
            {
                FileName = scrcpyPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (File.Exists(scrcpyPath))
            {
                psi.WorkingDirectory = Path.GetDirectoryName(scrcpyPath) ?? AppContext.BaseDirectory;
            }

            foreach (var kvp in envVars)
            {
                psi.EnvironmentVariables[kvp.Key] = kvp.Value;
            }

            foreach (string arg in argsList)
            {
                psi.ArgumentList.Add(arg);
            }

            var process = new Process
            {
                StartInfo = psi,
                EnableRaisingEvents = true
            };

            process.Exited += OnProcessExitedInternal;

            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException("Process.Start failed to launch scrcpy.exe.");
                }

                // Register with platform process lifetime manager immediately for orphan termination
                _lifetimeManager.AssignProcess(process);

                // Initialize non-blocking asynchronous stream pumping
                var processStream = new NonBlockingProcessStream(4096, LogCategory.Scrcpy);
                processStream.EntryReceived += OnProcessLogEntryReceived;
                processStream.Bind(process);

                lock (_stateLock)
                {
                    _currentProcess = process;
                    _processStream = processStream;
                }

                // Monitor early startup for UHID initialization failure; if in 'auto' mode, retry with SDK fallback
                var startupDelayTask = Task.Delay(750, ct);
                var completedTask = await Task.WhenAny(exitTcs.Task, startupDelayTask).ConfigureAwait(false);

                if (completedTask == exitTcs.Task)
                {
                    int earlyExitCode = await exitTcs.Task.ConfigureAwait(false);
                    bool shouldFallback = allowUhidFallback &&
                                          earlyExitCode != 0 &&
                                          _uhidFailureDetected &&
                                          CanAttemptUhidFallback(settings);

                    if (shouldFallback)
                    {
                        await StopAsync(TimeSpan.FromMilliseconds(250), SessionShutdownReason.None).ConfigureAwait(false);
                        lock (_stateLock)
                        {
                            _suppressStartupFallbackEvents = false;
                        }

                        UhidInitializationStatus = "UHID startup failed -> SDK fallback";
                        LogReceived?.Invoke(this, new ProcessLogEntry(
                            DateTimeOffset.Now,
                            "UHID input initialization failed on device; automatically falling back to SDK input mode.",
                            ProcessLogLevel.Warning,
                            LogCategory.InputKeyboard,
                            LogClockSource.HostLocal));

                        var fallbackSettings = CreateSdkFallbackSettings(settings);
                        return await StartCoreAsync(
                            scrcpyPath,
                            fallbackSettings,
                            serial,
                            effectiveDisplayId,
                            androidSdkVersion,
                            allowUhidFallback: false,
                            ct).ConfigureAwait(false);
                    }

                    bool suppressed;
                    lock (_stateLock)
                    {
                        suppressed = _suppressStartupFallbackEvents;
                        _suppressStartupFallbackEvents = false;
                    }
                    if (suppressed)
                    {
                        ProcessExited?.Invoke(this, earlyExitCode);
                    }

                    return earlyExitCode == 0;
                }

                // Verify live UHID device registration in Android InputReader (catches silent Enabled=false on One UI)
                if ((ActiveKeyboardTransport == "uhid" || ActiveMouseTransport == "uhid") &&
                    _adbService != null &&
                    !string.IsNullOrWhiteSpace(serial))
                {
                    await Task.Delay(450, ct).ConfigureAwait(false);
                    if (IsRunning)
                    {
                        var verification = await _adbService.VerifyUhidInputDevicesAsync(serial, ct).ConfigureAwait(false);
                        bool kbdOk = ActiveKeyboardTransport != "uhid" || (verification.KeyboardDetected && verification.KeyboardEnabled);
                        bool mouseOk = ActiveMouseTransport != "uhid" || (verification.MouseDetected && verification.MouseEnabled);

                        if (!kbdOk || !mouseOk)
                        {
                            string reason = $"UHID verification failed ({verification.Summary})";
                            UhidInitializationStatus = reason;

                            if (allowUhidFallback && CanAttemptUhidFallback(settings))
                            {
                                LogReceived?.Invoke(this, new ProcessLogEntry(
                                    DateTimeOffset.Now,
                                    $"{reason}; falling back to SDK input mode.",
                                    ProcessLogLevel.Warning,
                                    LogCategory.Diagnostics,
                                    LogClockSource.HostLocal));

                                await StopAsync(TimeSpan.FromMilliseconds(400), SessionShutdownReason.None).ConfigureAwait(false);
                                var fallbackSettings = CreateSdkFallbackSettings(settings);
                                return await StartCoreAsync(
                                    scrcpyPath,
                                    fallbackSettings,
                                    serial,
                                    effectiveDisplayId,
                                    androidSdkVersion,
                                    allowUhidFallback: false,
                                    ct).ConfigureAwait(false);
                            }

                            LogReceived?.Invoke(this, new ProcessLogEntry(
                                DateTimeOffset.Now,
                                $"Warning: {reason}. Manual SDK mode recommended in Settings.",
                                ProcessLogLevel.Warning,
                                LogCategory.Diagnostics,
                                LogClockSource.HostLocal));
                        }
                        else
                        {
                            UhidInitializationStatus = $"Verified Enabled ({verification.Summary})";
                        }
                    }
                }

                startupSw.Stop();
                LastStartupDurationMs = startupSw.Elapsed.TotalMilliseconds;

                lock (_stateLock)
                {
                    _suppressStartupFallbackEvents = false;
                    if (!_streamingStartedFired && _currentProcess != null && !_currentProcess.HasExited)
                    {
                        _streamingStartedFired = true;
                        StreamingStarted?.Invoke(this, EventArgs.Empty);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch { }

                process.Dispose();
                ErrorOccurred?.Invoke(this, $"Failed to launch scrcpy: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Overload to start scrcpy from DisplayConfig model.
        /// </summary>
        public Task<bool> StartAsync(
            DisplayConfig config,
            string? serial = null,
            int? displayId = null,
            CancellationToken ct = default)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            var settings = MapConfigToSettings(config);
            return StartAsync(settings, serial, displayId, ct);
        }

        /// <summary>
        /// Stops the running scrcpy session gracefully, then forces termination if unresponsive.
        /// Detaches process exit handlers so explicit session teardown never triggers duplicate exit events or closes the host app.
        /// </summary>
        public Task StopAsync(TimeSpan? timeout = null) =>
            StopAsync(timeout, SessionShutdownReason.UserStop);

        public async Task StopAsync(TimeSpan? timeout, SessionShutdownReason reason)
        {
            var stopSw = Stopwatch.StartNew();
            Process? proc;
            NonBlockingProcessStream? stream;

            lock (_stateLock)
            {
                if (_stopping) return;
                if (_currentProcess == null)
                {
                    if (reason != SessionShutdownReason.None)
                    {
                        LastShutdownReason = reason;
                        SessionStopped?.Invoke(this, reason);
                    }
                    return;
                }
                _stopping = true;
                proc = _currentProcess;
                stream = _processStream;
            }

            // Detach Exited handler before intentional stop so TerminateProcess exit code -1
            // does not emit a false crash or trigger duplicate teardown.
            proc.Exited -= OnProcessExitedInternal;

            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(800);
            int? exitCode = null;

            if (!proc.HasExited)
            {
                try
                {
                    proc.CloseMainWindow();
                }
                catch { }

                using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch { }

                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                    }
                }
                catch { }
            }

            try
            {
                if (proc.HasExited) exitCode = proc.ExitCode;
            }
            catch { }

            if (stream != null)
            {
                try
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch { }
            }

            try { proc.Dispose(); } catch { }

            stopSw.Stop();
            LastShutdownDurationMs = stopSw.Elapsed.TotalMilliseconds;
            LastExitCode = exitCode;
            if (reason != SessionShutdownReason.None)
            {
                LastShutdownReason = reason;
            }

            lock (_stateLock)
            {
                _currentProcess = null;
                _processStream = null;
                _stopping = false;
                _streamingStartedFired = false;
                _suppressStartupFallbackEvents = false;
            }

            if (reason != SessionShutdownReason.None)
            {
                SessionStopped?.Invoke(this, reason);
            }
        }


        /// <summary>
        /// Builds the list of scrcpy command line arguments based on ScrcpyDeXSettings.
        /// </summary>
        public static List<string> BuildArgumentsList(
            ScrcpyDeXSettings settings,
            string? serial = null,
            int? displayId = null) =>
            BuildArgumentsList(settings, serial, displayId, androidSdkVersion: null);

        /// <summary>
        /// Builds the list of scrcpy command line arguments based on ScrcpyDeXSettings and target Android SDK level.
        /// </summary>
        public static List<string> BuildArgumentsList(
            ScrcpyDeXSettings settings,
            string? serial,
            int? displayId,
            int? androidSdkVersion)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            var args = new List<string>();

            // Target specific device if serial is provided
            if (!string.IsNullOrWhiteSpace(serial))
            {
                args.Add("-s");
                args.Add(serial);
            }

            // Rendering driver negotiation
            string? renderDriver = NormalizeRenderDriver(settings.Display?.RenderDriver);
            if (string.IsNullOrWhiteSpace(renderDriver) ||
                string.Equals(renderDriver, "auto", StringComparison.OrdinalIgnoreCase))
            {
                // When "auto" or unset:
                // On Windows: omit --render-driver entirely so SDL chooses the best driver and automatically falls back if D3D11 is unsupported
                // On Linux/POSIX: enforce opengl to prevent invalid driver selections
                if (!OperatingSystem.IsWindows())
                {
                    args.Add("--render-driver=opengl");
                }
            }
            else
            {
                if (!OperatingSystem.IsWindows() &&
                    (string.Equals(renderDriver, "direct3d11", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(renderDriver, "direct3d", StringComparison.OrdinalIgnoreCase)))
                {
                    renderDriver = "opengl";
                }
                args.Add($"--render-driver={renderDriver}");
            }

            // Input forwarding configuration (Keyboard, Mouse/Touchpad, Shortcut Modifier, Gamepad)
            bool inputEnabled = settings.Input?.Enabled ?? true;
            if (!inputEnabled)
            {
                args.Add("--no-control");
            }
            else
            {
                string mouseDriver = ResolveEffectiveMouseDriver(settings.Input, androidSdkVersion);
                if (mouseDriver == "disabled")
                {
                    args.Add("--no-mouse");
                }
                else
                {
                    args.Add($"--mouse={mouseDriver}");
                    // Ensure right-click, middle-click, and extra mouse buttons forward directly to DeX
                    // in both UHID and SDK modes (Shift+Right-Click triggers Android Back).
                    args.Add("--mouse-bind=++++:bhsn");
                }

                string keyboardDriver = ResolveEffectiveKeyboardDriver(settings.Input, androidSdkVersion);
                args.Add($"--keyboard={keyboardDriver}");

                string shortcutMod = NormalizeShortcutMod(
                    settings.Input?.ReleaseKey,
                    settings.Input?.ForwardShortcuts ?? true);
                if (!string.IsNullOrWhiteSpace(shortcutMod))
                {
                    args.Add($"--shortcut-mod={shortcutMod}");
                }

                if (settings.Input?.ForwardGamepad == true)
                {
                    string gamepadDriver = (mouseDriver == "aoa" || keyboardDriver == "aoa") ? "aoa" : "uhid";
                    args.Add($"--gamepad={gamepadDriver}");
                }
            }

            // Video Bitrate
            int bitrate = settings.Display?.Bitrate ?? 8000000;
            if (bitrate > 0)
            {
                args.Add($"--video-bit-rate={bitrate}");
            }

            // Max FPS
            int fps = settings.Display?.Fps ?? 30;
            if (fps > 0)
            {
                args.Add($"--max-fps={fps}");
            }

            // Max size / resolution dimension
            int maxSize = ResolveMaxSize(settings.Display);
            if (maxSize > 0)
            {
                args.Add($"--max-size={maxSize}");
            }

            // Video Codec
            string codec = !string.IsNullOrWhiteSpace(settings.Display?.Codec)
                ? settings.Display.Codec
                : "h264";
            args.Add($"--video-codec={codec}");

            // Audio configuration
            if (settings.Audio != null && !settings.Audio.Enabled)
            {
                args.Add("--no-audio");
            }
            else if (settings.Audio != null && settings.Audio.BufferMs > 0)
            {
                args.Add($"--audio-buffer={settings.Audio.BufferMs}");
            }

            // Device flags
            if (settings.Device?.TurnScreenOff == true)
            {
                args.Add("--turn-screen-off");
            }

            if (settings.Device?.StayAwake == true)
            {
                args.Add("--stay-awake");
            }

            // DeX Display selection
            if (displayId.HasValue && displayId.Value >= 0)
            {
                args.Add($"--display-id={displayId.Value}");
            }

            // Recording to MP4 file
            if (!string.IsNullOrWhiteSpace(settings.Display?.RecordFile))
            {
                args.Add($"--record={settings.Display.RecordFile}");
            }

            // Window mode
            string windowMode = settings.Display?.WindowMode?.ToLowerInvariant() ?? "normal";
            if (windowMode == "fullscreen")
            {
                args.Add("--fullscreen");
            }
            else if (windowMode == "borderless")
            {
                args.Add("--window-borderless");
            }

            // Window title
            args.Add("--window-title=ScrcpyDeX - Samsung DeX Compatible Client");

            return args;
        }

        /// <summary>
        /// Builds verified SDL3 environment variables for mouse/touchpad sensitivity scaling.
        /// Note: SDL_MOUSE_FOCUS_CLICKTHROUGH is intentionally omitted because scrcpy 5.0.1 sets
        /// SDL_HINT_MOUSE_FOCUS_CLICKTHROUGH internally; overriding via env causes a benign SDL3 warning.
        /// </summary>
        public static Dictionary<string, string> BuildEnvironmentVariables(ScrcpyDeXSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["SDL_MOUSE_RELATIVE_SYSTEM_SCALE"] = "1"
            };

            if (settings.Input?.Enabled != false)
            {
                double sensitivity = Math.Clamp(settings.Input?.MouseSensitivity ?? 1.0, 0.25, 3.0);
                string formatted = sensitivity.ToString("0.##", CultureInfo.InvariantCulture);
                env["SDL_MOUSE_RELATIVE_SPEED_SCALE"] = formatted;
                env["SDL_MOUSE_NORMAL_SPEED_SCALE"] = formatted;
            }

            return env;
        }

        public static string? NormalizeRenderDriver(string? renderDriver)
        {
            if (string.IsNullOrWhiteSpace(renderDriver)) return "auto";

            string trimmed = renderDriver.Trim();
            if (trimmed.StartsWith("Auto", StringComparison.OrdinalIgnoreCase))
            {
                return "auto";
            }
            if (trimmed.Equals("Direct3D 11", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("d3d11", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("direct3d11", StringComparison.OrdinalIgnoreCase))
            {
                return "direct3d11";
            }
            if (trimmed.Equals("Direct3D 9", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("direct3d9", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("d3d9", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("direct3d", StringComparison.OrdinalIgnoreCase))
            {
                return "direct3d";
            }
            if (trimmed.Equals("OpenGL", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("opengl", StringComparison.OrdinalIgnoreCase))
            {
                return "opengl";
            }
            if (trimmed.Equals("Software", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("software", StringComparison.OrdinalIgnoreCase))
            {
                return "software";
            }
            if (trimmed.Equals("Vulkan", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("vulkan", StringComparison.OrdinalIgnoreCase))
            {
                return "vulkan";
            }

            return trimmed.ToLowerInvariant();
        }

        public static string NormalizeMouseDriver(string? mouseDriver)
        {
            if (string.IsNullOrWhiteSpace(mouseDriver))
            {
                return "auto";
            }

            string trimmed = mouseDriver.Trim();
            if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Automatic", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Auto", StringComparison.OrdinalIgnoreCase))
            {
                return "auto";
            }
            if (trimmed.Equals("uhid", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("UHID", StringComparison.OrdinalIgnoreCase))
            {
                return "uhid";
            }
            if (trimmed.Equals("sdk", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("touch", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("touchscreen", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("SDK", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Touchscreen", StringComparison.OrdinalIgnoreCase))
            {
                return "sdk";
            }
            if (trimmed.Equals("aoa", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("AOA", StringComparison.OrdinalIgnoreCase))
            {
                return "aoa";
            }
            if (trimmed.Equals("disabled", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                return "disabled";
            }

            return trimmed.ToLowerInvariant();
        }

        public static string NormalizeKeyboardDriver(string? keyboardDriver)
        {
            if (string.IsNullOrWhiteSpace(keyboardDriver))
            {
                return "auto";
            }

            string trimmed = keyboardDriver.Trim();
            if (trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Automatic", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Auto", StringComparison.OrdinalIgnoreCase))
            {
                return "auto";
            }
            if (trimmed.Equals("uhid", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("UHID", StringComparison.OrdinalIgnoreCase))
            {
                return "uhid";
            }
            if (trimmed.Equals("sdk", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("SDK", StringComparison.OrdinalIgnoreCase))
            {
                return "sdk";
            }
            if (trimmed.Equals("aoa", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("AOA", StringComparison.OrdinalIgnoreCase))
            {
                return "aoa";
            }
            if (trimmed.Equals("disabled", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                return "disabled";
            }

            return trimmed.ToLowerInvariant();
        }

        public static string ResolveEffectiveMouseDriver(InputSection? input, int? androidSdkVersion = null)
        {
            if (input?.Enabled == false)
            {
                return "disabled";
            }

            string normalized = NormalizeMouseDriver(input?.MouseDriver);
            if (normalized == "auto")
            {
                // UHID requires Android 9 (API 28) or newer; fall back to SDK on older devices
                return (androidSdkVersion.HasValue && androidSdkVersion.Value < 28) ? "sdk" : "uhid";
            }

            return normalized;
        }

        public static string ResolveEffectiveKeyboardDriver(InputSection? input, int? androidSdkVersion = null)
        {
            if (input?.Enabled == false)
            {
                return "disabled";
            }

            string normalized = NormalizeKeyboardDriver(input?.KeyboardDriver);
            if (normalized == "auto")
            {
                // UHID requires Android 9 (API 28) or newer; fall back to SDK on older devices
                return (androidSdkVersion.HasValue && androidSdkVersion.Value < 28) ? "sdk" : "uhid";
            }

            return normalized;
        }

        public static string NormalizeShortcutMod(string? releaseKey, bool forwardShortcuts)
        {
            string trimmed = releaseKey?.Trim() ?? string.Empty;

            if (trimmed.Equals("RightCtrl", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("RightControl", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("rctrl", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Right Ctrl", StringComparison.OrdinalIgnoreCase))
            {
                return "rctrl";
            }

            if (trimmed.Equals("RightAlt", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("ralt", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Right Alt", StringComparison.OrdinalIgnoreCase))
            {
                return "ralt";
            }

            if (trimmed.Equals("WindowsKey", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("LeftSuper", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("lsuper", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Windows", StringComparison.OrdinalIgnoreCase))
            {
                return "lsuper";
            }

            if (trimmed.Equals("LeftAlt", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("lalt", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("Left Alt", StringComparison.OrdinalIgnoreCase))
            {
                // When forwarding OS shortcuts, map to lalt so Win/Super remains free for DeX;
                // otherwise use scrcpy's default lalt,lsuper pair.
                return forwardShortcuts ? "lalt" : "lalt,lsuper";
            }

            return forwardShortcuts ? "lalt" : "lalt,lsuper";
        }

        public static bool CanAttemptUhidFallback(ScrcpyDeXSettings? settings)
        {
            if (settings?.Input == null || !settings.Input.Enabled)
            {
                return false;
            }

            return NormalizeKeyboardDriver(settings.Input.KeyboardDriver) == "auto" ||
                   NormalizeMouseDriver(settings.Input.MouseDriver) == "auto";
        }

        public static bool IsUhidInitializationFailure(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            if (text.Contains("Could not push UHID_INPUT message", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return text.Contains("UHID_CREATE", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("sc_mouse_uhid_init", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("sc_keyboard_uhid_init", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("/dev/uhid", StringComparison.OrdinalIgnoreCase) ||
                   (text.Contains("uhid", StringComparison.OrdinalIgnoreCase) &&
                    (text.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("permission", StringComparison.OrdinalIgnoreCase)));
        }

        public static ScrcpyDeXSettings CreateSdkTransportSettings(ScrcpyDeXSettings source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            return new ScrcpyDeXSettings
            {
                Version = source.Version,
                Language = source.Language,
                Display = source.Display,
                Audio = source.Audio,
                Device = source.Device,
                Paths = source.Paths,
                Ui = source.Ui,
                Input = new InputSection
                {
                    Enabled = source.Input?.Enabled ?? true,
                    KeyboardDriver = (source.Input?.Enabled ?? true) ? "sdk" : "disabled",
                    MouseDriver = (source.Input?.Enabled ?? true) ? "sdk" : "disabled",
                    ReleaseKey = source.Input?.ReleaseKey ?? "LeftAlt",
                    MouseSensitivity = source.Input?.MouseSensitivity ?? 1.0,
                    ScrollSensitivity = source.Input?.ScrollSensitivity ?? 1.0,
                    ForwardGamepad = source.Input?.ForwardGamepad ?? false,
                    ForwardShortcuts = source.Input?.ForwardShortcuts ?? true,
                    RestoreInputOnReconnect = source.Input?.RestoreInputOnReconnect ?? true
                }
            };
        }

        public static ScrcpyDeXSettings CreateSdkFallbackSettings(ScrcpyDeXSettings source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));

            return new ScrcpyDeXSettings
            {
                Version = source.Version,
                Language = source.Language,
                Display = source.Display,
                Audio = source.Audio,
                Device = source.Device,
                Paths = source.Paths,
                Ui = source.Ui,
                Input = new InputSection
                {
                    Enabled = source.Input?.Enabled ?? true,
                    KeyboardDriver = NormalizeKeyboardDriver(source.Input?.KeyboardDriver) == "auto"
                        ? "sdk"
                        : source.Input?.KeyboardDriver ?? "sdk",
                    MouseDriver = NormalizeMouseDriver(source.Input?.MouseDriver) == "auto"
                        ? "sdk"
                        : source.Input?.MouseDriver ?? "sdk",
                    ReleaseKey = source.Input?.ReleaseKey ?? "LeftAlt",
                    MouseSensitivity = source.Input?.MouseSensitivity ?? 1.0,
                    ScrollSensitivity = source.Input?.ScrollSensitivity ?? 1.0,
                    ForwardGamepad = source.Input?.ForwardGamepad ?? false,
                    ForwardShortcuts = source.Input?.ForwardShortcuts ?? true,
                    RestoreInputOnReconnect = source.Input?.RestoreInputOnReconnect ?? true
                }
            };
        }

        public static bool TryResolveDisplayDimensions(DisplaySection? display, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (display == null || DisplaySection.IsNativeResolution(display.Resolution))
            {
                return false;
            }

            bool hasParsedResolution = DisplaySection.TryParseResolutionDimensions(display.Resolution, out int resW, out int resH);

            if (display.Width.HasValue && display.Height.HasValue && display.Width.Value > 0 && display.Height.Value > 0)
            {
                bool isDefaultWidthHeight = display.Width.Value == 1920 && display.Height.Value == 1080;
                if (!hasParsedResolution || (!isDefaultWidthHeight && resW == 1920 && resH == 1080))
                {
                    width = display.Width.Value;
                    height = display.Height.Value;
                    return true;
                }
            }

            if (hasParsedResolution)
            {
                width = resW;
                height = resH;
                return true;
            }

            if (display.Width.HasValue && display.Height.HasValue && display.Width.Value > 0 && display.Height.Value > 0)
            {
                width = display.Width.Value;
                height = display.Height.Value;
                return true;
            }

            return false;
        }

        public static int ResolveMaxSize(DisplaySection? display)
        {
            if (display == null) return 1920;

            if (DisplaySection.IsNativeResolution(display.Resolution))
            {
                return 0;
            }

            bool hasParsedResolution = DisplaySection.TryParseResolutionDimensions(display.Resolution, out int resW, out int resH);

            if (display.Width.HasValue && display.Height.HasValue && display.Width.Value > 0 && display.Height.Value > 0)
            {
                bool isDefaultWidthHeight = display.Width.Value == 1920 && display.Height.Value == 1080;
                if (!hasParsedResolution || (!isDefaultWidthHeight && resW == 1920 && resH == 1080))
                {
                    return Math.Max(display.Width.Value, display.Height.Value);
                }
            }

            if (hasParsedResolution)
            {
                return Math.Max(resW, resH);
            }

            if (!string.IsNullOrWhiteSpace(display.Resolution))
            {
                string res = display.Resolution.Trim();
                int parenIdx = res.IndexOf('(');
                if (parenIdx > 0)
                {
                    res = res.Substring(0, parenIdx).Trim();
                }

                if (int.TryParse(res, out int singleVal) && singleVal > 0)
                {
                    return singleVal;
                }
            }

            if (display.Width.HasValue && display.Height.HasValue && display.Width.Value > 0 && display.Height.Value > 0)
            {
                return Math.Max(display.Width.Value, display.Height.Value);
            }

            return 1920;
        }

        public static ScrcpyDeXSettings MapConfigToSettings(DisplayConfig config)
        {
            return new ScrcpyDeXSettings
            {
                Display = new DisplaySection
                {
                    Resolution = config.Resolution,
                    Width = config.Width,
                    Height = config.Height,
                    Dpi = config.Dpi,
                    Fps = config.Fps,
                    Bitrate = config.Bitrate,
                    Codec = config.Codec,
                    WindowMode = config.WindowMode,
                    RenderDriver = config.RenderDriver,
                    RecordFile = config.RecordFile
                },
                Audio = new AudioSection
                {
                    Enabled = config.AudioEnabled,
                    BufferMs = 50
                },
                Input = new InputSection
                {
                    Enabled = config.InputEnabled,
                    KeyboardDriver = config.KeyboardDriver,
                    MouseDriver = config.MouseDriver,
                    ReleaseKey = config.ReleaseKey,
                    MouseSensitivity = config.MouseSensitivity,
                    ScrollSensitivity = config.ScrollSensitivity,
                    ForwardGamepad = config.ForwardGamepad,
                    ForwardShortcuts = config.ForwardShortcuts,
                    RestoreInputOnReconnect = config.RestoreInputOnReconnect
                },
                Device = new DeviceSection
                {
                    TurnScreenOff = config.TurnScreenOff,
                    StayAwake = config.StayAwake
                }
            };
        }

        private void OnProcessLogEntryReceived(ProcessLogEntry entry)
        {
            LogReceived?.Invoke(this, entry);

            // Detect successful streaming activation
            if (!_streamingStartedFired && IsStreamingStartedIndicator(entry.Text))
            {
                _streamingStartedFired = true;
                StreamingStarted?.Invoke(this, EventArgs.Empty);
            }

            // Detect true fatal errors in process log stream (do not trigger on benign stderr logs or warnings)
            bool isUhidFail = IsUhidInitializationFailure(entry.Text);
            if (isUhidFail)
            {
                _uhidFailureDetected = true;
            }

            bool suppressFallbackError = isUhidFail && _suppressStartupFallbackEvents;
            if (!suppressFallbackError && IsFatalErrorIndicator(entry.Text))
            {
                if (entry.Text.Contains("D3D11CreateDevice", StringComparison.OrdinalIgnoreCase) ||
                    entry.Text.Contains("glBlendFuncSeparate", StringComparison.OrdinalIgnoreCase) ||
                    entry.Text.Contains("Could not create renderer", StringComparison.OrdinalIgnoreCase))
                {
                    LogReceived?.Invoke(this, new ProcessLogEntry(
                        DateTime.Now,
                        "Graphics renderer initialization failed on this host configuration. Try selecting 'Direct3D 9', 'OpenGL', or 'Software' as the Render Driver in settings.",
                        true));
                }
                ErrorOccurred?.Invoke(this, entry.Text);
            }
        }

        private static bool IsStreamingStartedIndicator(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            return text.Contains("Renderer: direct3d11", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Renderer:", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Initial texture", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Texture:", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Display: ", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsFatalErrorIndicator(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            // Benign ADB push progress, warnings, info lines, and recoverable scrcpy fallbacks are not fatal
            if (text.Contains("file pushed", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("WARN:", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("INFO:", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Could not create VA-API device", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Could not push UHID_INPUT message", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return text.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("[server] ERROR:", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Exception in thread", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Could not open video stream", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("Failed to start", StringComparison.OrdinalIgnoreCase);
        }

        private void OnProcessExitedInternal(object? sender, EventArgs e)
        {
            int exitCode = -1;
            try
            {
                if (sender is Process proc && proc.HasExited)
                {
                    exitCode = proc.ExitCode;
                }
            }
            catch { }

            bool suppressExit;
            lock (_stateLock)
            {
                suppressExit = _suppressStartupFallbackEvents || _stopping;
                _currentProcess = null;
                _processStream = null;
                _stopping = false;
                _streamingStartedFired = false;
            }

            LastExitCode = exitCode;
            if (!suppressExit)
            {
                LastShutdownReason = exitCode == 0
                    ? SessionShutdownReason.UserStop
                    : SessionShutdownReason.UnexpectedProcessTermination;
            }

            _exitTcs?.TrySetResult(exitCode);
            if (!suppressExit)
            {
                ProcessExited?.Invoke(this, exitCode);
            }

            try
            {
                if (sender is Process proc) proc.Dispose();
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            await StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            try
            {
                StopAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            }
            catch { }

            GC.SuppressFinalize(this);
        }
    }
}
