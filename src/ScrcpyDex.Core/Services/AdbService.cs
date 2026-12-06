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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ScrcpyDex.Core.Adb;
using ScrcpyDex.Core.Diagnostics;
using ScrcpyDex.Core.IO;
using ScrcpyDex.Core.Lifecycle;
using ScrcpyDex.Core.Platform;
using ScrcpyDex.Models;

namespace ScrcpyDex.Services
{
    public interface IAdbService
    {
        string AdbPath { get; }
        void ConfigurePaths(string? customAdbPath = null, string? scrcpyPath = null);
        Task<DeviceInfo> DetectDeviceAsync(CancellationToken ct = default);
        Task<IReadOnlyList<DeviceInfo>> GetConnectedDevicesAsync(CancellationToken ct = default);
        Task<DeviceInfo> QueryDeviceInfoAsync(string serial, CancellationToken ct = default);
        Task<int?> FindDeXDisplayIdAsync(string serial, CancellationToken ct = default);
        Task<int?> WaitForDeXDisplayIdAsync(string serial, TimeSpan timeout, CancellationToken ct = default);
        Task<int?> DeployAndActivateDeXAsync(string serial, string? serverJarPath = null, CancellationToken ct = default);
        Task<bool> SetDisplaySizeAsync(string serial, int displayId, int width, int height, CancellationToken ct = default);
        Task<bool> SetDisplayDpiAsync(string serial, int displayId, int dpi, CancellationToken ct = default);
        Task StopDeXSessionAsync(string? serial = null, CancellationToken ct = default);
        Task<AdbExecutionResult> RunCommandAsync(string arguments, CancellationToken ct = default);
        Task<string?> GetDeviceLanIpAddressAsync(string serial, CancellationToken ct = default);
        Task<string?> GetHardwareSerialAsync(string serial, CancellationToken ct = default);
        Task<int?> GetWirelessTlsPortAsync(string usbSerial, CancellationToken ct = default);
        Task DisableTcpIpModeAsync(string? usbSerial, string? tcpIpSerial = null, CancellationToken ct = default);
        Task<WirelessTransitionResult> SwitchToTcpIpAsync(string usbSerial, int port = 5555, CancellationToken ct = default);
        Task<bool> PairWirelessDeviceAsync(string host, int port, string pairingCode, CancellationToken ct = default);
        Task<bool> ConnectWirelessDeviceAsync(string host, int port, CancellationToken ct = default);
        Task<bool> DisconnectWirelessDeviceAsync(string targetSerial, CancellationToken ct = default);
        Task<IReadOnlyList<MdnsAdbServiceEndpoint>> GetMdnsServicesAsync(CancellationToken ct = default);
        Task<int?> GetAndroidSdkVersionAsync(string serial, CancellationToken ct = default) => Task.FromResult<int?>(null);
        Task<int?> GetPointerSpeedAsync(string serial, CancellationToken ct = default) => Task.FromResult<int?>(null);
        Task<bool> SetPointerSpeedAsync(string serial, int speed, CancellationToken ct = default) => Task.FromResult(false);
        Task<UhidVerificationResult> VerifyUhidInputDevicesAsync(string serial, CancellationToken ct = default) =>
            Task.FromResult(new UhidVerificationResult(false, false, false, false, "Not verified"));
        Task<bool> IsSplitDesktopDisplayActiveAsync(string serial, int displayId, CancellationToken ct = default) =>
            Task.FromResult(false);
        Task<string?> GetAdbVersionAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        void ResetResilienceState();
    }

    /// <summary>
    /// Service for managing ADB communication, device discovery, DeX display detection, and process management.
    /// </summary>
    public class AdbService : IAdbService
    {
        private string _adbPath;
        private readonly IProcessLifetimeManager _jobTracker;
        private readonly AdbResilienceService _resilience;
        private readonly ConcurrentDictionary<string, byte> _knownTlsEndpoints = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _wirelessTransitionLock = new(1, 1);
        private Process? _activatorProcess;
        private NonBlockingProcessStream? _activatorStream;

        private static readonly Lazy<AdbService> _defaultInstance = new Lazy<AdbService>(() => new AdbService());
        public static AdbService Instance => _defaultInstance.Value;

        public string AdbPath => _adbPath;

        public void ResetResilienceState() => _resilience.ResetCircuitBreaker();

        public AdbService(string? adbPath = null, IProcessLifetimeManager? jobTracker = null, string? scrcpyPath = null)
        {
            _jobTracker = jobTracker ?? PlatformLifetimeManager.Default;
            _adbPath = ScrcpyPathResolver.IsValidCustomAdbPath(adbPath) && File.Exists(adbPath)
                ? Path.GetFullPath(adbPath!)
                : ScrcpyPathResolver.ResolveAdbExecutable(adbPath, scrcpyPath);

            _resilience = new AdbResilienceService(_adbPath, _jobTracker);
        }

        public void ConfigurePaths(string? customAdbPath = null, string? scrcpyPath = null)
        {
            string resolved = ScrcpyPathResolver.IsValidCustomAdbPath(customAdbPath) && File.Exists(customAdbPath)
                ? Path.GetFullPath(customAdbPath!)
                : ScrcpyPathResolver.ResolveAdbExecutable(customAdbPath, scrcpyPath);

            _adbPath = resolved;
            _resilience.AdbPath = resolved;
        }

        #region Device Detection & Properties

        /// <summary>
        /// Asynchronously detects the primary connected Android device without blocking the caller.
        /// </summary>
        public async Task<DeviceInfo> DetectDeviceAsync(CancellationToken ct = default)
        {
            try
            {
                var result = await _resilience.ExecuteWithRetryAsync("devices -l", 2, TimeSpan.FromSeconds(5), ct)
                    .ConfigureAwait(false);

                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
                {
                    return new DeviceInfo { State = "disconnected" };
                }

                var lines = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                DeviceInfo? unauthorizedDevice = null;
                foreach (var line in lines)
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;

                    var parts = trimmed.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        if (parts[1].Equals("device", StringComparison.OrdinalIgnoreCase))
                        {
                            string serial = parts[0];
                            return await QueryDeviceInfoAsync(serial, ct).ConfigureAwait(false);
                        }
                        else if (parts[1].Equals("unauthorized", StringComparison.OrdinalIgnoreCase) && unauthorizedDevice == null)
                        {
                            string serial = parts[0];
                            unauthorizedDevice = new DeviceInfo(serial, "Unknown", "unauthorized");
                        }
                    }
                }

                if (unauthorizedDevice != null)
                {
                    return unauthorizedDevice;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fallback on unexpected failure
            }

            return new DeviceInfo { State = "disconnected" };
        }

        /// <summary>
        /// Retrieves all connected devices with their full properties queried concurrently.
        /// </summary>
        public async Task<IReadOnlyList<DeviceInfo>> GetConnectedDevicesAsync(CancellationToken ct = default)
        {
            var list = new List<DeviceInfo>();

            try
            {
                var result = await _resilience.ExecuteWithRetryAsync("devices -l", 2, TimeSpan.FromSeconds(5), ct)
                    .ConfigureAwait(false);

                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
                {
                    return list;
                }

                var queryTasks = new List<Task<DeviceInfo>>();
                var lines = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                foreach (var line in lines)
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase)) continue;

                    var parts = trimmed.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        string serial = parts[0];
                        string state = parts[1];

                        if (state.Equals("device", StringComparison.OrdinalIgnoreCase))
                        {
                            queryTasks.Add(QueryDeviceInfoAsync(serial, ct));
                        }
                        else
                        {
                            list.Add(new DeviceInfo(serial, "Unknown", state));
                        }
                    }
                }

                if (queryTasks.Count > 0)
                {
                    var results = await Task.WhenAll(queryTasks).ConfigureAwait(false);
                    list.AddRange(results);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }

            return list;
        }

        /// <summary>
        /// Asynchronously queries phone properties (model, manufacturer, release, OneUI) in parallel.
        /// </summary>
        public async Task<DeviceInfo> QueryDeviceInfoAsync(string serial, CancellationToken ct = default)
        {
            var info = new DeviceInfo { Serial = serial, State = "device" };
            if (_knownTlsEndpoints.ContainsKey(serial))
            {
                info.IsTlsWireless = true;
            }

            // Query ro properties and DeX display ID concurrently without blocking
            var modelTask = RunCommandAsync($"-s {serial} shell getprop ro.product.model", ct);
            var mfgTask = RunCommandAsync($"-s {serial} shell getprop ro.product.manufacturer", ct);
            var releaseTask = RunCommandAsync($"-s {serial} shell getprop ro.build.version.release", ct);
            var oneUiTask = RunCommandAsync($"-s {serial} shell getprop ro.build.version.oneui", ct);
            var hwSerialTask = string.IsNullOrWhiteSpace(info.HardwareSerial)
                ? RunCommandAsync($"-s {serial} shell getprop ro.serialno", ct)
                : Task.FromResult(new AdbExecutionResult(0, info.HardwareSerial, string.Empty));
            var dexDisplayTask = FindDeXDisplayIdAsync(serial, ct);

            try
            {
                await Task.WhenAll(modelTask, mfgTask, releaseTask, oneUiTask, hwSerialTask, dexDisplayTask).ConfigureAwait(false);

                var modelRes = await modelTask.ConfigureAwait(false);
                var mfgRes = await mfgTask.ConfigureAwait(false);
                var relRes = await releaseTask.ConfigureAwait(false);
                var oneUiRes = await oneUiTask.ConfigureAwait(false);
                var hwSerialRes = await hwSerialTask.ConfigureAwait(false);
                var dexDisplayId = await dexDisplayTask.ConfigureAwait(false);

                if (hwSerialRes.Succeeded && !string.IsNullOrWhiteSpace(hwSerialRes.Output))
                    info.HardwareSerial = hwSerialRes.Output.Trim();

                if (modelRes.Succeeded && !string.IsNullOrWhiteSpace(modelRes.Output))
                    info.Model = modelRes.Output.Trim();

                if (mfgRes.Succeeded && !string.IsNullOrWhiteSpace(mfgRes.Output))
                    info.Manufacturer = mfgRes.Output.Trim();

                if (relRes.Succeeded && !string.IsNullOrWhiteSpace(relRes.Output))
                    info.AndroidVersion = relRes.Output.Trim();

                if (oneUiRes.Succeeded && !string.IsNullOrWhiteSpace(oneUiRes.Output))
                    info.OneUiVersion = oneUiRes.Output.Trim();

                if (dexDisplayId.HasValue)
                    info.DeXDisplayId = dexDisplayId.Value;
            }
            catch (Exception)
            {
                // Best effort property assignment
            }

            return info;
        }

        #endregion

        #region Samsung DeX Display Detection

        /// <summary>
        /// Queries the device for an active Samsung DeX / ScrcpyDeX virtual display ID using dumpsys display.
        /// </summary>
        public async Task<int?> FindDeXDisplayIdAsync(string serial, CancellationToken ct = default)
        {
            try
            {
                var result = await _resilience.ExecuteWithRetryAsync(
                    $"-s {serial} shell dumpsys display",
                    maxRetries: 1,
                    timeout: TimeSpan.FromSeconds(5),
                    ct: ct).ConfigureAwait(false);

                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
                {
                    return null;
                }

                return ParseDeXDisplayId(result.Output);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Polls dumpsys display until the DeX display ID is recognized or timeout expires.
        /// </summary>
        public async Task<int?> WaitForDeXDisplayIdAsync(string serial, TimeSpan timeout, CancellationToken ct = default)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < timeout && !ct.IsCancellationRequested)
            {
                int? displayId = await FindDeXDisplayIdAsync(serial, ct).ConfigureAwait(false);
                if (displayId.HasValue) return displayId;

                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            return null;
        }

        /// <summary>
        /// Robust parser for Samsung DeX display IDs extracted from Android dumpsys display output.
        /// Strictly prioritizes ScrcpyDeX / Samsung DeX / server activation tokens and ignores dormant "Desktop" displays.
        /// </summary>
        public static int? ParseDeXDisplayId(string dumpsysOutput)
        {
            if (string.IsNullOrWhiteSpace(dumpsysOutput)) return null;

            // Priority 1: Authoritative server activation output tokens (DisplayWatch strictly filters ScrcpyDeX)
            var matchServer = Regex.Match(dumpsysOutput, @"(?:DEX_ACTIVATED_DISPLAY_ID|ready for streaming!\s*ID)=(\d+)", RegexOptions.IgnoreCase);
            if (matchServer.Success && int.TryParse(matchServer.Groups[1].Value, out int idServer))
                return idServer;

            // Priority 2: DisplayInfo{"ScrcpyDeX", displayId 48, ...} or {"Samsung DeX", displayId ...}
            var match1 = Regex.Match(dumpsysOutput, @"DisplayInfo\{""(?:ScrcpyDeX|Samsung DeX)[^""]*"",\s*displayId\s+(\d+)", RegexOptions.IgnoreCase);
            if (match1.Success && int.TryParse(match1.Groups[1].Value, out int id1))
                return id1;

            // Priority 3: Display 48: ... mPrimaryDisplayDevice=ScrcpyDeX or name="ScrcpyDeX"
            var match2 = Regex.Match(dumpsysOutput, @"Display\s+(\d+)[\s\S]*?(?:mPrimaryDisplayDevice=ScrcpyDeX|name=""ScrcpyDeX""|name=""Samsung DeX"")", RegexOptions.IgnoreCase);
            if (match2.Success && int.TryParse(match2.Groups[1].Value, out int id2))
                return id2;

            // Priority 4: DisplayDeviceInfo{"ScrcpyDeX"... displayId = 48 or displayId 48
            var match3 = Regex.Match(dumpsysOutput, @"DisplayDeviceInfo\{""(?:ScrcpyDeX|Samsung DeX)""[^}]*?displayId\s*[:=]?\s*(\d+)", RegexOptions.IgnoreCase);
            if (match3.Success && int.TryParse(match3.Groups[1].Value, out int id3))
                return id3;

            // Priority 5: mDisplayId=48 ... ScrcpyDeX
            var match4 = Regex.Match(dumpsysOutput, @"mDisplayId=(\d+)[\s\S]{1,200}?(?:ScrcpyDeX|Samsung DeX)", RegexOptions.IgnoreCase);
            if (match4.Success && int.TryParse(match4.Groups[1].Value, out int id4))
                return id4;

            return null;
        }

        #endregion

        #region DeX Server Deployment & Lifecycle

        /// <summary>
        /// Pushes scrcpydex-server.jar to the device, cleans previous sessions, launches activator,
        /// keeps the activator daemon alive, and returns the acquired DeX display ID.
        /// </summary>
        public async Task<int?> DeployAndActivateDeXAsync(string serial, string? serverJarPath = null, CancellationToken ct = default)
        {
            string? jar = serverJarPath ?? ScrcpyPathResolver.ResolveServerJar();
            if (string.IsNullOrEmpty(jar) || !File.Exists(jar))
            {
                throw new FileNotFoundException($"scrcpydex-server.jar not found at '{jar}'.", jar);
            }

            // Always ensure resilience circuit breaker is clear before fresh deployment
            ResetResilienceState();

            // 1. Clean up stale sessions on device
            await StopDeXSessionAsync(serial, ct).ConfigureAwait(false);
            ResetResilienceState();

            // 2. Push server jar to /data/local/tmp/scrcpydex-server.jar
            var pushResult = await _resilience.ExecuteWithRetryAsync(
                $"-s {serial} push \"{jar}\" /data/local/tmp/scrcpydex-server.jar",
                maxRetries: 2,
                timeout: TimeSpan.FromSeconds(15),
                ct: ct).ConfigureAwait(false);

            if (!pushResult.Succeeded)
            {
                throw new InvalidOperationException($"Failed to push server JAR to device: {pushResult.Error}");
            }

            // 3. Launch activator background process on device
            var psi = new ProcessStartInfo
            {
                FileName = _adbPath,
                Arguments = $"-s {serial} shell \"CLASSPATH=/data/local/tmp/scrcpydex-server.jar app_process /data/local/tmp com.scrcpydex.server.Server activate\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!proc.Start())
            {
                throw new InvalidOperationException("Failed to start ADB activator process.");
            }

            // Assign spawned process directly to Windows Job Object
            _jobTracker.AssignProcess(proc);

            var stream = new NonBlockingProcessStream(1024, LogCategory.Adb);
            int? detectedId = null;

            stream.EntryReceived += entry =>
            {
                if (entry.Text.Contains("DEX_ACTIVATED_DISPLAY_ID=") || entry.Text.Contains("ready for streaming! ID="))
                {
                    int? parsed = ParseDeXDisplayId(entry.Text);
                    if (parsed.HasValue) detectedId = parsed;
                }
            };
            stream.Bind(proc);

            // Keep reference so garbage collection or pipe closure doesn't kill the activator daemon
            _activatorProcess = proc;
            _activatorStream = stream;

            // 4. Poll for active display ID up to 8 seconds
            var timeout = TimeSpan.FromSeconds(8);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout && !detectedId.HasValue && !ct.IsCancellationRequested)
            {
                if (proc.HasExited)
                {
                    break;
                }
                int? dumpId = await FindDeXDisplayIdAsync(serial, ct).ConfigureAwait(false);
                if (dumpId.HasValue)
                {
                    detectedId = dumpId;
                    break;
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            // 5. Check whether One UI 7 split-display mode is active:
            // On One UI 7 (Android 15), ScrcpyDeX (e.g. displayId 79) acts as the Wi-Fi trigger display
            // whose own layerStack has mHasContent=false (black screen or frozen "Samsung DeX" loading splash),
            // while Samsung DesktopModeService boots the real rendered DeX desktop onto Display 2 ("Desktop",
            // state ON, mHasContent=true) ~1.5-2.5s after activation.
            if (detectedId.HasValue)
            {
                var splitSw = Stopwatch.StartNew();
                TimeSpan splitTimeout = TimeSpan.FromMilliseconds(4000);
                while (splitSw.Elapsed < splitTimeout && !ct.IsCancellationRequested)
                {
                    var dumpRes = await _resilience.ExecuteWithRetryAsync(
                        $"-s {serial} shell dumpsys display",
                        maxRetries: 1,
                        timeout: TimeSpan.FromSeconds(5),
                        ct: ct).ConfigureAwait(false);

                    if (dumpRes.Succeeded && !string.IsNullOrWhiteSpace(dumpRes.Output))
                    {
                        int? splitDesktopId = ParseActiveSplitDesktopDisplayId(dumpRes.Output);
                        if (splitDesktopId.HasValue)
                        {
                            return splitDesktopId.Value;
                        }

                        if (IsScrcpyDeXDisplayWithContent(dumpRes.Output, detectedId.Value))
                        {
                            return detectedId.Value;
                        }
                    }

                    await Task.Delay(300, ct).ConfigureAwait(false);
                }
            }

            return detectedId;
        }

        /// <summary>
        /// Checks dumpsys display for an active Samsung One UI 7 split Desktop display (e.g. "Desktop", displayId 2)
        /// that has mHasContent=true and state ON alongside an active ScrcpyDeX Wi-Fi trigger display.
        /// Ignores dormant "Desktop" displays when state is OFF or mHasContent=false.
        /// </summary>
        public static int? ParseActiveSplitDesktopDisplayId(string dumpsysOutput)
        {
            if (string.IsNullOrWhiteSpace(dumpsysOutput))
            {
                return null;
            }

            bool hasScrcpyDeX = dumpsysOutput.Contains("ScrcpyDeX", StringComparison.OrdinalIgnoreCase);
            if (!hasScrcpyDeX)
            {
                return null;
            }

            // Inspect Logical Display sections: "Display <id>:"
            var blocks = Regex.Split(dumpsysOutput, @"(?m)(?=^\s*Display\s+\d+:)");
            foreach (string block in blocks)
            {
                var headerMatch = Regex.Match(block, @"^\s*Display\s+(\d+):");
                if (!headerMatch.Success || !int.TryParse(headerMatch.Groups[1].Value, out int dispId) || dispId <= 0)
                {
                    continue;
                }

                bool isDesktopDisplay =
                    block.Contains("mPrimaryDisplayDevice=Desktop", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(block, @"DisplayInfo\{""Desktop""", RegexOptions.IgnoreCase);

                if (!isDesktopDisplay)
                {
                    continue;
                }

                bool hasContent = Regex.IsMatch(block, @"\bmHasContent=true\b", RegexOptions.IgnoreCase);
                bool stateOn = Regex.IsMatch(block, @"\bstate\s+ON\b", RegexOptions.IgnoreCase);
                if (hasContent && stateOn)
                {
                    return dispId;
                }
            }

            return null;
        }

        public static bool IsScrcpyDeXDisplayWithContent(string dumpsysOutput, int scrcpyDexDisplayId)
        {
            if (string.IsNullOrWhiteSpace(dumpsysOutput) || scrcpyDexDisplayId <= 0)
            {
                return false;
            }

            var blocks = Regex.Split(dumpsysOutput, @"(?m)(?=^\s*Display\s+\d+:)");
            foreach (string block in blocks)
            {
                var headerMatch = Regex.Match(block, @"^\s*Display\s+(\d+):");
                if (!headerMatch.Success || !int.TryParse(headerMatch.Groups[1].Value, out int dispId) || dispId != scrcpyDexDisplayId)
                {
                    continue;
                }

                bool isScrcpyDeX =
                    block.Contains("mPrimaryDisplayDevice=ScrcpyDeX", StringComparison.OrdinalIgnoreCase) ||
                    block.Contains("DisplayInfo{\"ScrcpyDeX\"", StringComparison.OrdinalIgnoreCase);

                if (!isScrcpyDeX)
                {
                    return false;
                }

                bool hasContent = Regex.IsMatch(block, @"\bmHasContent=true\b", RegexOptions.IgnoreCase);
                bool stateOn = Regex.IsMatch(block, @"\bstate\s+ON\b", RegexOptions.IgnoreCase);
                return hasContent && stateOn;
            }

            return false;
        }

        public async Task<bool> IsSplitDesktopDisplayActiveAsync(string serial, int displayId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial) || displayId <= 0)
            {
                return false;
            }

            try
            {
                var result = await _resilience.ExecuteWithRetryAsync(
                    $"-s {serial} shell dumpsys display",
                    maxRetries: 1,
                    timeout: TimeSpan.FromSeconds(5),
                    ct: ct).ConfigureAwait(false);

                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
                {
                    return false;
                }

                int? splitId = ParseActiveSplitDesktopDisplayId(result.Output);
                return splitId.HasValue && splitId.Value == displayId;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Applies a custom logical resolution to a specific virtual display via 'wm size'.
        /// Restricted to virtual displays (displayId > 0) to avoid altering the primary phone screen.
        /// </summary>
        public async Task<bool> SetDisplaySizeAsync(string serial, int displayId, int width, int height, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial) || displayId <= 0 || width < 640 || width > 7680 || height < 480 || height > 4320)
            {
                return false;
            }

            try
            {
                var result = await _resilience.ExecuteWithRetryAsync(
                    $"-s {serial} shell wm size {width}x{height} -d {displayId}",
                    maxRetries: 2,
                    timeout: TimeSpan.FromSeconds(5),
                    ct: ct).ConfigureAwait(false);

                return result.Succeeded;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Applies a custom logical density (DPI) to a specific virtual display via 'wm density'.
        /// Restricted to virtual displays (displayId > 0) to avoid altering the primary phone screen.
        /// </summary>
        public async Task<bool> SetDisplayDpiAsync(string serial, int displayId, int dpi, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial) || displayId <= 0 || dpi < 72 || dpi > 640)
            {
                return false;
            }

            try
            {
                var result = await _resilience.ExecuteWithRetryAsync(
                    $"-s {serial} shell wm density {dpi} -d {displayId}",
                    maxRetries: 2,
                    timeout: TimeSpan.FromSeconds(5),
                    ct: ct).ConfigureAwait(false);

                return result.Succeeded;
            }
            catch
            {
                return false;
            }
        }

        public async Task<int?> GetAndroidSdkVersionAsync(string serial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial)) return null;

            try
            {
                var result = await _resilience.ExecuteDirectAsync(
                    $"-s {serial.Trim()} shell getprop ro.build.version.sdk",
                    TimeSpan.FromSeconds(3),
                    ct).ConfigureAwait(false);

                if (result.Succeeded && int.TryParse(result.Output?.Trim(), out int sdk) && sdk > 0)
                {
                    return sdk;
                }
            }
            catch
            {
                // Best effort query
            }

            return null;
        }

        public async Task<int?> GetPointerSpeedAsync(string serial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial)) return null;

            try
            {
                var result = await _resilience.ExecuteDirectAsync(
                    $"-s {serial.Trim()} shell settings get system pointer_speed",
                    TimeSpan.FromSeconds(3),
                    ct).ConfigureAwait(false);

                if (result.Succeeded && int.TryParse(result.Output?.Trim(), out int speed))
                {
                    return Math.Clamp(speed, -7, 7);
                }
            }
            catch
            {
                // Best effort query
            }

            return null;
        }

        public async Task<bool> SetPointerSpeedAsync(string serial, int speed, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial)) return false;
            int clamped = Math.Clamp(speed, -7, 7);

            try
            {
                var result = await _resilience.ExecuteDirectAsync(
                    $"-s {serial.Trim()} shell settings put system pointer_speed {clamped}",
                    TimeSpan.FromSeconds(3),
                    ct).ConfigureAwait(false);

                return result.Succeeded;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Maps a host mouse sensitivity multiplier (0.25x - 3.0x) to Android's system pointer_speed (-7 to +7).
        /// </summary>
        public static int MapSensitivityToAndroidPointerSpeed(double sensitivity)
        {
            double clamped = Math.Clamp(sensitivity, 0.25, 3.0);
            if (Math.Abs(clamped - 1.0) < 0.05) return 0;

            if (clamped < 1.0)
            {
                // 0.25 -> -7, 1.0 -> 0
                return (int)Math.Round((clamped - 1.0) / 0.75 * 7.0);
            }

            // 1.0 -> 0, 3.0 -> +7
            return (int)Math.Round((clamped - 1.0) / 2.0 * 7.0);
        }

        public async Task<UhidVerificationResult> VerifyUhidInputDevicesAsync(string serial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial))
            {
                return new UhidVerificationResult(false, false, false, false, "No serial provided.");
            }

            try
            {
                var result = await _resilience.ExecuteDirectAsync(
                    $"-s {serial.Trim()} shell dumpsys input",
                    TimeSpan.FromSeconds(4),
                    ct).ConfigureAwait(false);

                if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
                {
                    return new UhidVerificationResult(false, false, false, false, "Failed to query dumpsys input.");
                }

                return InputDiagnosticsService.ParseDumpsysInputForScrcpy(result.Output);
            }
            catch (Exception ex)
            {
                return new UhidVerificationResult(false, false, false, false, $"dumpsys input check failed: {ex.Message}");
            }
        }

        public async Task<string?> GetAdbVersionAsync(CancellationToken ct = default)
        {
            try
            {
                var result = await _resilience.ExecuteDirectAsync("version", TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                if (result.Succeeded && !string.IsNullOrWhiteSpace(result.Output))
                {
                    var match = Regex.Match(result.Output, @"Android Debug Bridge version\s+(\S+)", RegexOptions.IgnoreCase);
                    return match.Success ? match.Groups[1].Value : result.Output.Split('\n')[0].Trim();
                }
            }
            catch { }

            return null;
        }

        /// <summary>
        /// Cleans up DeX server processes on the device and terminates the host activator process.
        /// Performs orderly shutdown: unregisters virtual display first, then terminates background processes and removes port forwards.
        /// </summary>
        public async Task StopDeXSessionAsync(string? serial = null, CancellationToken ct = default)
        {
            string target = string.IsNullOrWhiteSpace(serial) ? string.Empty : $"-s {serial} ";

            // Terminate host-side activator process
            try
            {
                if (_activatorProcess != null && !_activatorProcess.HasExited)
                {
                    _activatorProcess.Kill(entireProcessTree: true);
                }
            }
            catch { }
            finally
            {
                _activatorProcess?.Dispose();
                _activatorProcess = null;
            }

            if (_activatorStream != null)
            {
                try { await _activatorStream.DisposeAsync().ConfigureAwait(false); } catch { }
                _activatorStream = null;
            }

            try
            {
                // Step 1: Send clean disconnect to server jar so SemWifiDisplayConfig unregisters display cleanly
                await _resilience.ExecuteDirectAsync(
                    $"{target}shell \"CLASSPATH=/data/local/tmp/scrcpydex-server.jar app_process /data/local/tmp com.scrcpydex.server.Server disconnect\"",
                    TimeSpan.FromSeconds(2),
                    ct).ConfigureAwait(false);
            }
            catch { }

            try
            {
                // Step 2: Fallback broadcast to stop desktop mode launcher and terminate remaining server processes
                await _resilience.ExecuteDirectAsync(
                    $"{target}shell \"am broadcast -a com.sec.android.app.desktoplauncher.ACTION_STOP_DESKTOP_MODE ; am broadcast -a com.samsung.android.desktopmode.action.DESKTOP_MODE_UPDATE --ez enabled false ; pkill -f com.scrcpydex.server.Server ; pkill -f scrcpy\"",
                    TimeSpan.FromSeconds(2),
                    ct).ConfigureAwait(false);
            }
            catch { }

        }

        #endregion

        #region Command Execution

        public Task<AdbExecutionResult> RunCommandAsync(string arguments, CancellationToken ct = default)
        {
            return _resilience.ExecuteWithRetryAsync(arguments, maxRetries: 2, ct: ct);
        }

        #endregion

        #region Wireless ADB & TCP/IP Transition

        public async Task<string?> GetDeviceLanIpAddressAsync(string serial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial))
            {
                return null;
            }

            var routeResult = await _resilience.ExecuteWithRetryAsync(
                $"-s {serial} shell ip route",
                maxRetries: 1,
                timeout: TimeSpan.FromSeconds(4),
                ct: ct).ConfigureAwait(false);

            if (routeResult.Succeeded && !string.IsNullOrWhiteSpace(routeResult.Output))
            {
                string? ip = ParseDeviceIpFromIpRoute(routeResult.Output);
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    return ip;
                }
            }

            var addrResult = await _resilience.ExecuteWithRetryAsync(
                $"-s {serial} shell ip -4 addr show wlan0",
                maxRetries: 1,
                timeout: TimeSpan.FromSeconds(4),
                ct: ct).ConfigureAwait(false);

            if (addrResult.Succeeded && !string.IsNullOrWhiteSpace(addrResult.Output))
            {
                string? ip = ParseDeviceIpFromIpAddr(addrResult.Output);
                if (!string.IsNullOrWhiteSpace(ip))
                {
                    return ip;
                }
            }

            return null;
        }

        public async Task<string?> GetHardwareSerialAsync(string serial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(serial)) return null;

            string extracted = DeviceTransportHelper.ExtractHardwareSerial(serial);
            if (!string.IsNullOrWhiteSpace(extracted)) return extracted;

            var res = await _resilience.ExecuteDirectAsync(
                $"-s {serial.Trim()} shell getprop ro.serialno",
                TimeSpan.FromSeconds(3),
                ct).ConfigureAwait(false);

            return res.Succeeded && !string.IsNullOrWhiteSpace(res.Output)
                ? res.Output.Trim()
                : null;
        }

        public async Task<int?> GetWirelessTlsPortAsync(string usbSerial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(usbSerial)) return null;

            var enabledRes = await _resilience.ExecuteDirectAsync(
                $"-s {usbSerial} shell settings get global adb_wifi_enabled",
                TimeSpan.FromSeconds(4),
                ct).ConfigureAwait(false);

            bool isEnabled = enabledRes.Succeeded && enabledRes.Output.Trim() == "1";
            if (!isEnabled)
            {
                var putRes = await _resilience.ExecuteDirectAsync(
                    $"-s {usbSerial} shell settings put global adb_wifi_enabled 1",
                    TimeSpan.FromSeconds(4),
                    ct).ConfigureAwait(false);

                if (!putRes.Succeeded)
                {
                    return null;
                }
            }

            // Poll dumpsys adb and /proc/net/tcp6 briefly until tls_port appears (Android 15 One UI 7 omits tls_port from dumpsys adb)
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0 || !isEnabled)
                {
                    await Task.Delay(attempt == 0 ? 600 : 500, ct).ConfigureAwait(false);
                }

                var dumpRes = await _resilience.ExecuteDirectAsync(
                    $"-s {usbSerial} shell dumpsys adb",
                    TimeSpan.FromSeconds(5),
                    ct).ConfigureAwait(false);

                if (dumpRes.Succeeded && !string.IsNullOrWhiteSpace(dumpRes.Output))
                {
                    int? port = ParseTlsPortFromDumpsysAdb(dumpRes.Output);
                    if (port.HasValue)
                    {
                        return port;
                    }
                }

                // Inspect on-device servicediscovery & adbd listening sockets when dumpsys adb omits tls_port (One UI 7)
                var nsdRes = await _resilience.ExecuteDirectAsync(
                    $"-s {usbSerial} shell dumpsys servicediscovery",
                    TimeSpan.FromSeconds(5),
                    ct).ConfigureAwait(false);

                IReadOnlySet<int>? pairingPorts = null;
                if (nsdRes.Succeeded && !string.IsNullOrWhiteSpace(nsdRes.Output))
                {
                    int? nsdConnectPort = ParseTlsConnectPortFromServiceDiscovery(nsdRes.Output);
                    if (nsdConnectPort.HasValue)
                    {
                        return nsdConnectPort;
                    }
                    pairingPorts = ParsePairingPortsFromServiceDiscovery(nsdRes.Output);
                }

                var procNetRes = await _resilience.ExecuteDirectAsync(
                    $"-s {usbSerial} shell \"cat /proc/net/tcp6 /proc/net/tcp 2>/dev/null\"",
                    TimeSpan.FromSeconds(4),
                    ct).ConfigureAwait(false);

                if (procNetRes.Succeeded && !string.IsNullOrWhiteSpace(procNetRes.Output))
                {
                    int? procPort = ParseWildcardAdbdTlsPortFromProcNetTcp(procNetRes.Output, pairingPorts);
                    if (procPort.HasValue)
                    {
                        return procPort;
                    }
                }
            }

            return null;
        }

        public async Task DisableTcpIpModeAsync(string? usbSerial, string? tcpIpSerial = null, CancellationToken ct = default)
        {
            if (!string.IsNullOrWhiteSpace(tcpIpSerial))
            {
                await DisconnectWirelessDeviceAsync(tcpIpSerial, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(usbSerial))
            {
                await _resilience.ExecuteDirectAsync(
                    $"-s {usbSerial.Trim()} usb",
                    TimeSpan.FromSeconds(5),
                    ct).ConfigureAwait(false);
            }
        }

        public async Task<WirelessTransitionResult> SwitchToTcpIpAsync(string usbSerial, int port = 5555, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(usbSerial))
            {
                return new WirelessTransitionResult(false, null, null, port, "No USB device serial specified.");
            }

            if (port is < 1 or > 65535)
            {
                return new WirelessTransitionResult(false, null, null, port, $"Invalid TCP/IP port: {port}.");
            }

            await _wirelessTransitionLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _resilience.ResetCircuitBreaker();

                string cleanUsbSerial = usbSerial.Trim();
                string hardwareSerial = await GetHardwareSerialAsync(cleanUsbSerial, ct).ConfigureAwait(false) ?? cleanUsbSerial;

                // Step 1: Reuse an existing connected native TLS target for the same hardware serial (zero disruption)
                var currentDevices = await GetConnectedDevicesAsync(ct).ConfigureAwait(false);
                var existingTls = currentDevices.FirstOrDefault(d =>
                    d.IsConnected &&
                    d.IsWireless &&
                    d.IsTlsWireless &&
                    (string.Equals(d.HardwareSerial, hardwareSerial, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(d.HardwareSerial, cleanUsbSerial, StringComparison.OrdinalIgnoreCase)));

                if (existingTls != null)
                {
                    _knownTlsEndpoints[existingTls.Serial] = 1;
                    var strayTcpIp = currentDevices.FirstOrDefault(d =>
                        d.IsLegacyTcpIp &&
                        string.Equals(d.HardwareSerial, hardwareSerial, StringComparison.OrdinalIgnoreCase));
                    if (strayTcpIp != null)
                    {
                        await DisableTcpIpModeAsync(null, strayTcpIp.Serial, ct).ConfigureAwait(false);
                    }

                    return new WirelessTransitionResult(
                        true,
                        existingTls.Serial,
                        null,
                        0,
                        $"Connected wirelessly via native TLS ({existingTls.Serial}).",
                        IsTls: true);
                }

                string? ip = await GetDeviceLanIpAddressAsync(cleanUsbSerial, ct).ConfigureAwait(false);

                // Step 2: Prefer existing Wireless Debugging TLS connect endpoint (_adb-tls-connect._tcp + dumpsys adb tls_port).
                // Never confuse _adb-tls-pairing._tcp with the connect port, and never fall back to tcpip 5555 on Winsock 10013.
                var mdnsServices = await GetMdnsServicesAsync(ct).ConfigureAwait(false);
                var bestMdnsConnect = SelectBestTlsConnectEndpoint(mdnsServices, hardwareSerial, ip);

                var tlsCandidates = new List<(string Endpoint, string? Ip, int Port)>();
                if (bestMdnsConnect != null)
                {
                    string epIp = !string.IsNullOrWhiteSpace(ip) ? ip : bestMdnsConnect.IpAddress;
                    tlsCandidates.Add(($"{epIp}:{bestMdnsConnect.Port}", epIp, bestMdnsConnect.Port));
                    if (!string.Equals(epIp, bestMdnsConnect.IpAddress, StringComparison.OrdinalIgnoreCase))
                    {
                        tlsCandidates.Add(($"{bestMdnsConnect.IpAddress}:{bestMdnsConnect.Port}", bestMdnsConnect.IpAddress, bestMdnsConnect.Port));
                    }
                }

                int? dumpsysTlsPort = await GetWirelessTlsPortAsync(cleanUsbSerial, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ip) && dumpsysTlsPort.HasValue && dumpsysTlsPort.Value is >= 1 and <= 65535)
                {
                    string dumpsysEndpoint = $"{ip}:{dumpsysTlsPort.Value}";
                    if (!tlsCandidates.Any(c => string.Equals(c.Endpoint, dumpsysEndpoint, StringComparison.OrdinalIgnoreCase)))
                    {
                        tlsCandidates.Add((dumpsysEndpoint, ip, dumpsysTlsPort.Value));
                    }
                }

                // If mDNS appeared slightly after enabling adb_wifi_enabled, re-check once if no candidate was found yet
                if (tlsCandidates.Count == 0)
                {
                    mdnsServices = await GetMdnsServicesAsync(ct).ConfigureAwait(false);
                    bestMdnsConnect = SelectBestTlsConnectEndpoint(mdnsServices, hardwareSerial, ip);
                    if (bestMdnsConnect != null)
                    {
                        string epIp = !string.IsNullOrWhiteSpace(bestMdnsConnect.IpAddress) ? bestMdnsConnect.IpAddress : (ip ?? string.Empty);
                        if (!string.IsNullOrWhiteSpace(epIp))
                        {
                            tlsCandidates.Add(($"{epIp}:{bestMdnsConnect.Port}", epIp, bestMdnsConnect.Port));
                        }
                    }
                }

                string? lastTlsError = null;
                foreach (var candidate in tlsCandidates)
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        if (attempt > 0)
                        {
                            await Task.Delay(500, ct).ConfigureAwait(false);
                        }

                        var tlsConnectResult = await _resilience.ExecuteDirectAsync(
                            $"connect {candidate.Endpoint}",
                            TimeSpan.FromSeconds(6),
                            ct).ConfigureAwait(false);

                        string tlsOut = string.IsNullOrWhiteSpace(tlsConnectResult.Output) ? tlsConnectResult.Error : tlsConnectResult.Output;
                        if (tlsConnectResult.Succeeded && IsAdbConnectSuccess(tlsOut))
                        {
                            _knownTlsEndpoints[candidate.Endpoint] = 1;
                            _resilience.ResetCircuitBreaker();

                            var strayTcpIp = currentDevices.FirstOrDefault(d =>
                                d.IsLegacyTcpIp &&
                                string.Equals(d.HardwareSerial, hardwareSerial, StringComparison.OrdinalIgnoreCase));
                            if (strayTcpIp != null)
                            {
                                await DisableTcpIpModeAsync(null, strayTcpIp.Serial, ct).ConfigureAwait(false);
                            }

                            return new WirelessTransitionResult(
                                true,
                                candidate.Endpoint,
                                candidate.Ip,
                                candidate.Port,
                                $"Connected wirelessly via TLS to {candidate.Endpoint}.",
                                IsTls: true);
                        }

                        lastTlsError = tlsOut;
                        if (IsSocketPermissionError10013(tlsOut))
                        {
                            // Critical: Windows 10013 (WSAEACCES) is an OS/Firewall outbound socket block.
                            // Do NOT restart adbd with 'adb tcpip 5555' — preserve the active USB ADB & DeX session.
                            return new WirelessTransitionResult(
                                false,
                                candidate.Endpoint,
                                candidate.Ip,
                                candidate.Port,
                                FormatWirelessConnectionError(candidate.Endpoint, tlsOut, isTlsAttempt: true),
                                IsTls: true);
                        }
                    }
                }

                // Optional mDNS service name connection attempt if IP endpoint did not answer
                if (bestMdnsConnect != null && !string.IsNullOrWhiteSpace(bestMdnsConnect.InstanceName))
                {
                    string mdnsServiceTarget = $"{bestMdnsConnect.InstanceName}._adb-tls-connect._tcp";
                    var mdnsRes = await _resilience.ExecuteDirectAsync(
                        $"connect {mdnsServiceTarget}",
                        TimeSpan.FromSeconds(6),
                        ct).ConfigureAwait(false);
                    string mdnsOut = string.IsNullOrWhiteSpace(mdnsRes.Output) ? mdnsRes.Error : mdnsRes.Output;
                    if (mdnsRes.Succeeded && IsAdbConnectSuccess(mdnsOut))
                    {
                        _knownTlsEndpoints[mdnsServiceTarget] = 1;
                        _resilience.ResetCircuitBreaker();
                        return new WirelessTransitionResult(
                            true,
                            mdnsServiceTarget,
                            ip,
                            bestMdnsConnect.Port,
                            $"Connected wirelessly via TLS mDNS ({mdnsServiceTarget}).",
                            IsTls: true);
                    }
                    if (IsSocketPermissionError10013(mdnsOut))
                    {
                        return new WirelessTransitionResult(
                            false,
                            mdnsServiceTarget,
                            ip,
                            bestMdnsConnect.Port,
                            FormatWirelessConnectionError(mdnsServiceTarget, mdnsOut, isTlsAttempt: true),
                            IsTls: true);
                    }
                }

                if (string.IsNullOrWhiteSpace(ip))
                {
                    return new WirelessTransitionResult(
                        false,
                        null,
                        null,
                        port,
                        "Could not determine device Wi-Fi IP address. Ensure the phone is connected to the same Wi-Fi network.");
                }

                // Step 3: Legacy non-TLS TCP/IP fallback only when TLS endpoint is unavailable (never after Winsock 10013)
                var tcpipResult = await _resilience.ExecuteDirectAsync(
                    $"-s {cleanUsbSerial} tcpip {port}",
                    TimeSpan.FromSeconds(8),
                    ct).ConfigureAwait(false);

                if (!tcpipResult.Succeeded)
                {
                    string detail = string.IsNullOrWhiteSpace(tcpipResult.Error) ? tcpipResult.Output : tcpipResult.Error;
                    return new WirelessTransitionResult(
                        false,
                        null,
                        ip,
                        port,
                        $"Failed to enable ADB TCP/IP mode on port {port}: {detail}".Trim());
                }

                string targetSerial = $"{ip}:{port}";

                // adbd restarts in TCP/IP mode; retry connect briefly while listening socket comes up
                string lastOutput = string.Empty;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    int delayMs = attempt == 0 ? 1500 : 1000;
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);

                    var connectResult = await _resilience.ExecuteDirectAsync(
                        $"connect {targetSerial}",
                        TimeSpan.FromSeconds(6),
                        ct).ConfigureAwait(false);

                    lastOutput = string.IsNullOrWhiteSpace(connectResult.Output) ? connectResult.Error : connectResult.Output;
                    if (connectResult.Succeeded && IsAdbConnectSuccess(lastOutput))
                    {
                        _resilience.ResetCircuitBreaker();
                        return new WirelessTransitionResult(
                            true,
                            targetSerial,
                            ip,
                            port,
                            $"Connected wirelessly (unencrypted TCP/IP) to {targetSerial}.",
                            IsTls: false);
                    }

                    if (IsSocketPermissionError10013(lastOutput))
                    {
                        return new WirelessTransitionResult(
                            false,
                            targetSerial,
                            ip,
                            port,
                            FormatWirelessConnectionError(targetSerial, lastOutput, isTlsAttempt: false));
                    }
                }

                return new WirelessTransitionResult(
                    false,
                    targetSerial,
                    ip,
                    port,
                    string.IsNullOrWhiteSpace(lastOutput)
                        ? (string.IsNullOrWhiteSpace(lastTlsError) ? $"Timed out connecting to {targetSerial}." : lastTlsError.Trim())
                        : lastOutput.Trim());
            }
            finally
            {
                _wirelessTransitionLock.Release();
            }
        }

        public async Task<bool> PairWirelessDeviceAsync(string host, int port, string pairingCode, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535 || string.IsNullOrWhiteSpace(pairingCode))
            {
                return false;
            }

            var result = await _resilience.ExecuteDirectAsync(
                $"pair {host.Trim()}:{port} {pairingCode.Trim()}",
                TimeSpan.FromSeconds(12),
                ct).ConfigureAwait(false);

            string combined = $"{result.Output}\n{result.Error}";
            return result.Succeeded && IsAdbPairSuccess(combined);
        }

        public async Task<bool> ConnectWirelessDeviceAsync(string host, int port, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            {
                return false;
            }

            var result = await _resilience.ExecuteDirectAsync(
                $"connect {host.Trim()}:{port}",
                TimeSpan.FromSeconds(6),
                ct).ConfigureAwait(false);

            string combined = $"{result.Output}\n{result.Error}";
            bool ok = result.Succeeded && IsAdbConnectSuccess(combined);
            if (ok && port != 5555)
            {
                _knownTlsEndpoints[$"{host.Trim()}:{port}"] = 1;
            }
            return ok;
        }

        public async Task<bool> DisconnectWirelessDeviceAsync(string targetSerial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(targetSerial))
            {
                return false;
            }

            var result = await _resilience.ExecuteDirectAsync(
                $"disconnect {targetSerial.Trim()}",
                TimeSpan.FromSeconds(4),
                ct).ConfigureAwait(false);

            return result.Succeeded;
        }

        public async Task<IReadOnlyList<MdnsAdbServiceEndpoint>> GetMdnsServicesAsync(CancellationToken ct = default)
        {
            var result = await _resilience.ExecuteDirectAsync(
                "mdns services",
                TimeSpan.FromSeconds(3),
                ct).ConfigureAwait(false);

            if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Output))
            {
                return Array.Empty<MdnsAdbServiceEndpoint>();
            }

            return ParseMdnsServicesOutput(result.Output);
        }

        public static string? ParseDeviceIpFromIpRoute(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;

            // Prefer wlan0 route when present, then any non-loopback src IPv4
            string? fallbackIp = null;
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                var match = Regex.Match(line, @"\bsrc\s+(\d{1,3}(?:\.\d{1,3}){3})\b");
                if (!match.Success) continue;

                string candidate = match.Groups[1].Value;
                if (!IsValidLanIpv4(candidate)) continue;

                if (line.Contains("wlan", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
                fallbackIp ??= candidate;
            }

            return fallbackIp;
        }

        public static string? ParseDeviceIpFromIpAddr(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;

            foreach (Match match in Regex.Matches(output, @"\binet\s+(\d{1,3}(?:\.\d{1,3}){3})(?:/\d+)?\b"))
            {
                string candidate = match.Groups[1].Value;
                if (IsValidLanIpv4(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        public static int? ParseTlsPortFromDumpsysAdb(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;

            var match = Regex.Match(
                output,
                @"(?:adb_wifi=\s*\{[\s\S]*?\btls_port\s*[=:]\s*|mTlsPort\s*[=:]\s*)(\d{1,5})\b",
                RegexOptions.IgnoreCase);

            if (match.Success && int.TryParse(match.Groups[1].Value, out int port) && port is >= 1 and <= 65535)
            {
                return port;
            }

            return null;
        }

        public static int? ParseTlsConnectPortFromServiceDiscovery(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;

            // Only use active connect services that have NOT been subsequently removed
            var added = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                var addMatch = Regex.Match(
                    line,
                    @"Adding service name:\s*\S+,\s*type:\s*_adb-tls-connect\._tcp\b[\s\S]*?\bport:\s*(\d{1,5})\b[\s\S]*?\bwith ID\s+(\d+)",
                    RegexOptions.IgnoreCase);
                if (addMatch.Success && int.TryParse(addMatch.Groups[1].Value, out int port) && port is >= 1024 and <= 65535)
                {
                    added[addMatch.Groups[2].Value] = port;
                    continue;
                }

                var remMatch = Regex.Match(line, @"Removing service with ID\s+(\d+)", RegexOptions.IgnoreCase);
                if (remMatch.Success)
                {
                    added.Remove(remMatch.Groups[1].Value);
                }
            }

            return added.Count > 0 ? added.Values.Last() : null;
        }

        public static IReadOnlySet<int> ParsePairingPortsFromServiceDiscovery(string output)
        {
            var ports = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(output)) return ports;

            foreach (Match match in Regex.Matches(
                output,
                @"type:\s*_adb-tls-pairing\._tcp\b[\s\S]*?\bport:\s*(\d{1,5})\b",
                RegexOptions.IgnoreCase))
            {
                if (int.TryParse(match.Groups[1].Value, out int port) && port is >= 1 and <= 65535)
                {
                    ports.Add(port);
                }
            }

            return ports;
        }

        public static int? ParseWildcardAdbdTlsPortFromProcNetTcp(
            string procNetOutput,
            IReadOnlySet<int>? pairingPortsToExclude = null)
        {
            if (string.IsNullOrWhiteSpace(procNetOutput)) return null;

            var lines = procNetOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();
                if (trimmed.StartsWith("sl", StringComparison.OrdinalIgnoreCase)) continue;

                var cols = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                // Linux /proc/net/tcp[6] columns: sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid ...
                if (cols.Length <= 7) continue;
                if (!string.Equals(cols[3], "0A", StringComparison.OrdinalIgnoreCase)) continue; // 0A = TCP_LISTEN
                if (!string.Equals(cols[7], "2000", StringComparison.Ordinal)) continue;      // 2000 = AID_SHELL (adbd)

                int colonIdx = cols[1].LastIndexOf(':');
                if (colonIdx <= 0 || colonIdx >= cols[1].Length - 1) continue;

                string addrHex = cols[1][..colonIdx];
                string portHex = cols[1][(colonIdx + 1)..];

                // Accept only wildcard bind (:: or 0.0.0.0), excluding loopback (127.0.0.1 / ::1)
                bool isWildcard =
                    string.Equals(addrHex, "00000000000000000000000000000000", StringComparison.Ordinal) ||
                    string.Equals(addrHex, "00000000", StringComparison.Ordinal);
                if (!isWildcard) continue;

                if (!int.TryParse(portHex, System.Globalization.NumberStyles.HexNumber, null, out int port)) continue;
                if (port < 1024 || port > 65535 || port == 5555) continue;
                if (pairingPortsToExclude != null && pairingPortsToExclude.Contains(port)) continue;

                return port;
            }

            return null;
        }

        public static MdnsAdbServiceEndpoint? SelectBestTlsConnectEndpoint(
            IReadOnlyList<MdnsAdbServiceEndpoint> endpoints,
            string? hardwareSerial,
            string? deviceIp)
        {
            if (endpoints == null || endpoints.Count == 0)
            {
                return null;
            }

            var connectOnly = endpoints
                .Where(e => string.Equals(e.ServiceType, "_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase) &&
                            e.Port is >= 1 and <= 65535)
                .ToList();

            if (connectOnly.Count == 0)
            {
                return null;
            }

            return connectOnly
                .OrderByDescending(e =>
                    !string.IsNullOrWhiteSpace(hardwareSerial) &&
                    e.InstanceName.Contains(hardwareSerial, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(e =>
                    !string.IsNullOrWhiteSpace(deviceIp) &&
                    string.Equals(e.IpAddress, deviceIp, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
        }

        public static bool IsSocketPermissionError10013(string? output)
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return false;
            }

            return output.Contains("(10013)", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("forbidden by its access permissions", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("WSAEACCES", StringComparison.OrdinalIgnoreCase);
        }

        public static string FormatWirelessConnectionError(string targetSerial, string? rawError, bool isTlsAttempt)
        {
            string trimmedRaw = string.IsNullOrWhiteSpace(rawError)
                ? $"Failed to connect to {targetSerial}."
                : rawError.Trim();

            if (IsSocketPermissionError10013(trimmedRaw))
            {
                string modeLabel = isTlsAttempt ? "Wireless Debugging TLS" : "ADB TCP/IP";
                return $"{trimmedRaw}\n\n" +
                       $"Diagnosis (Windows Socket Error 10013 / WSAEACCES): Outbound TCP access from adb.exe to {targetSerial} ({modeLabel}) " +
                       "was blocked by Windows Firewall outbound rules or a restricted background adb.exe server (port 5037). " +
                       "USB ADB remains active and connected. Run 'adb kill-server' in an interactive terminal (or allow outbound LAN for adb.exe in Windows Firewall) and click Retry.";
            }

            return trimmedRaw;
        }

        public static IReadOnlyList<MdnsAdbServiceEndpoint> ParseMdnsServicesOutput(string output)
        {
            var endpoints = new List<MdnsAdbServiceEndpoint>();
            if (string.IsNullOrWhiteSpace(output)) return endpoints;

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("List of", StringComparison.OrdinalIgnoreCase)) continue;

                var match = Regex.Match(
                    trimmed,
                    @"^(?<name>\S+)\s+(?<type>_(?:adb-tls-pairing|adb-tls-connect)\._tcp)\s+(?<ip>\d{1,3}(?:\.\d{1,3}){3}):(?<port>\d{1,5})$",
                    RegexOptions.IgnoreCase);

                if (match.Success &&
                    IPAddress.TryParse(match.Groups["ip"].Value, out var ip) &&
                    ip.AddressFamily == AddressFamily.InterNetwork &&
                    int.TryParse(match.Groups["port"].Value, out int port) &&
                    port is >= 1 and <= 65535)
                {
                    endpoints.Add(new MdnsAdbServiceEndpoint(
                        match.Groups["name"].Value,
                        match.Groups["type"].Value,
                        ip.ToString(),
                        port));
                }
            }

            return endpoints;
        }

        public static bool IsAdbConnectSuccess(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;

            if (output.Contains("cannot connect", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("failed to connect", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("unable to connect", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return output.Contains("connected to", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("already connected to", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsAdbPairSuccess(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;

            if (output.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("error", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return output.Contains("successfully paired", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsValidLanIpv4(string candidate)
        {
            if (!IPAddress.TryParse(candidate, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            byte[] bytes = ip.GetAddressBytes();
            if (bytes[0] == 127 || bytes[0] == 0) return false;
            return true;
        }

        #endregion

        #region Legacy Static Compatibility Methods

        /// <summary>
        /// Synchronous device detection wrapper for backward compatibility.
        /// </summary>
        public static DeviceInfo DetectDevice()
        {
            try
            {
                return Task.Run(() => Instance.DetectDeviceAsync()).GetAwaiter().GetResult();
            }
            catch
            {
                return new DeviceInfo { State = "disconnected" };
            }
        }

        /// <summary>
        /// Launches a DeX scrcpy session directly using ScrcpyExecutionService.
        /// </summary>
        public static Process? LaunchDeXSession(DisplayConfig config, string rootDir)
        {
            var executionService = new ScrcpyExecutionService(PlatformLifetimeManager.Default, Instance);
            var startTask = executionService.StartAsync(config);
            startTask.GetAwaiter().GetResult();
            return null;
        }

        /// <summary>
        /// Synchronous cleanup method for backward compatibility.
        /// </summary>
        public static void StopDeXSession(string? rootDir = null)
        {
            try
            {
                Task.Run(() => Instance.StopDeXSessionAsync()).GetAwaiter().GetResult();
            }
            catch { }
        }

        #endregion
    }
}
