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
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ScrcpyDex.Core.IO;

namespace ScrcpyDex.Core.Diagnostics
{
    public sealed record PhysicalHidInventory(
        int KeyboardCount,
        int MouseCount,
        IReadOnlyList<string> KeyboardNames,
        IReadOnlyList<string> MouseNames,
        string DetectionSource);

    public sealed record UhidVerificationResult(
        bool KeyboardDetected,
        bool KeyboardEnabled,
        bool MouseDetected,
        bool MouseEnabled,
        string Summary);

    /// <summary>
    /// Detects physical keyboard and mouse HID devices via Windows Raw Input API (read-only enumeration,
    /// zero global hooks or keylogging) and provides safe, non-sensitive input diagnostics.
    /// </summary>
    public static class InputDiagnosticsService
    {
        private const uint RIM_TYPEMOUSE = 0;
        private const uint RIM_TYPEKEYBOARD = 1;
        private const uint RIDI_DEVICENAME = 0x20000007;

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputDeviceList(
            [Out] RAWINPUTDEVICELIST[]? pRawInputDeviceList,
            ref uint puiNumDevices,
            uint cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetRawInputDeviceInfo(
            IntPtr hDevice,
            uint uiCommand,
            [Out] char[]? pData,
            ref uint pcbSize);

        public static PhysicalHidInventory DetectPhysicalInputDevices()
        {
            if (OperatingSystem.IsWindows())
            {
                return DetectWindowsRawInputDevices();
            }

            return new PhysicalHidInventory(0, 0, Array.Empty<string>(), Array.Empty<string>(), "Non-Windows Host");
        }

        [SupportedOSPlatform("windows")]
        private static PhysicalHidInventory DetectWindowsRawInputDevices()
        {
            var keyboards = new List<string>();
            var mice = new List<string>();

            try
            {
                uint count = 0;
                uint size = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
                if (GetRawInputDeviceList(null, ref count, size) != 0 || count == 0)
                {
                    return new PhysicalHidInventory(0, 0, keyboards, mice, "Windows RawInput API");
                }

                var list = new RAWINPUTDEVICELIST[count];
                uint fetched = GetRawInputDeviceList(list, ref count, size);
                if (fetched == uint.MaxValue)
                {
                    return new PhysicalHidInventory(0, 0, keyboards, mice, "Windows RawInput API");
                }

                for (int i = 0; i < fetched; i++)
                {
                    var dev = list[i];
                    if (dev.dwType != RIM_TYPEKEYBOARD && dev.dwType != RIM_TYPEMOUSE)
                    {
                        continue;
                    }

                    string label = DescribeRawDevice(dev.hDevice, dev.dwType);
                    if (dev.dwType == RIM_TYPEKEYBOARD)
                    {
                        keyboards.Add(label);
                    }
                    else
                    {
                        mice.Add(label);
                    }
                }
            }
            catch
            {
                // Best-effort read-only enumeration
            }

            return new PhysicalHidInventory(
                keyboards.Count,
                mice.Count,
                keyboards.Distinct().ToList(),
                mice.Distinct().ToList(),
                "Windows RawInput API");
        }

        [SupportedOSPlatform("windows")]
        private static string DescribeRawDevice(IntPtr hDevice, uint dwType)
        {
            string fallback = dwType == RIM_TYPEKEYBOARD ? "HID Keyboard" : "HID Mouse/Touchpad";
            try
            {
                uint charCount = 0;
                GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, null, ref charCount);
                if (charCount == 0 || charCount > 1024)
                {
                    return fallback;
                }

                var buffer = new char[charCount];
                uint res = GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, buffer, ref charCount);
                if (res == uint.MaxValue)
                {
                    return fallback;
                }

                string rawName = new string(buffer).TrimEnd('\0');
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    return fallback;
                }

                // Summarize transport type without exposing sensitive machine identifiers
                if (rawName.Contains("VID_", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = rawName.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
                    int end = Math.Min(rawName.Length, idx + 17);
                    string vidPid = rawName.Substring(idx, end - idx);
                    return $"{fallback} (USB {vidPid})";
                }
                if (rawName.Contains("ASUP", StringComparison.OrdinalIgnoreCase) ||
                    rawName.Contains("PTP", StringComparison.OrdinalIgnoreCase))
                {
                    return "Precision Touchpad";
                }
                if (rawName.Contains("ACPI", StringComparison.OrdinalIgnoreCase) ||
                    rawName.Contains("PS2", StringComparison.OrdinalIgnoreCase))
                {
                    return dwType == RIM_TYPEKEYBOARD ? "Built-in Laptop Keyboard (PS/2)" : "Built-in Pointing Device";
                }

                return fallback;
            }
            catch
            {
                return fallback;
            }
        }

        /// <summary>
        /// Parses Android 'dumpsys input' output to verify whether scrcpy UHID keyboard and mouse
        /// virtual devices are registered AND enabled in Android's InputReader.
        /// </summary>
        public static UhidVerificationResult ParseDumpsysInputForScrcpy(string? dumpsysInput)
        {
            if (string.IsNullOrWhiteSpace(dumpsysInput))
            {
                return new UhidVerificationResult(false, false, false, false, "dumpsys input returned empty output.");
            }

            bool kbdFound = false;
            bool kbdEnabled = false;
            bool mouseFound = false;
            bool mouseEnabled = false;

            var lines = dumpsysInput.Split(new[] { '\r', '\n' }, StringSplitOptions.None);
            bool inScrcpyBlock = false;
            bool isKeyboard = false;
            bool isMouse = false;
            bool blockEnabled = false;

            void CommitBlock()
            {
                if (!inScrcpyBlock) return;
                if (isKeyboard)
                {
                    kbdFound = true;
                    if (blockEnabled) kbdEnabled = true;
                }
                if (isMouse)
                {
                    mouseFound = true;
                    if (blockEnabled) mouseEnabled = true;
                }
            }

            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.Trim();

                // New EventHub device block header, e.g. "31: scrcpy" or "2: sec_e-pen"
                if (rawLine.Length >= 4 && char.IsWhiteSpace(rawLine[0]) && trimmed.Contains(": ") && !trimmed.StartsWith("Path:") && !trimmed.StartsWith("Classes:") && !trimmed.StartsWith("Enabled:") && !trimmed.StartsWith("Location:") && !trimmed.StartsWith("Identifier:"))
                {
                    int colonIdx = trimmed.IndexOf(':');
                    if (colonIdx > 0 && int.TryParse(trimmed.Substring(0, colonIdx), out _))
                    {
                        CommitBlock();
                        inScrcpyBlock = trimmed.EndsWith(": scrcpy", StringComparison.OrdinalIgnoreCase);
                        isKeyboard = false;
                        isMouse = false;
                        blockEnabled = false;
                        continue;
                    }
                }

                if (!inScrcpyBlock)
                {
                    continue;
                }

                if (trimmed.StartsWith("Classes:", StringComparison.OrdinalIgnoreCase))
                {
                    if (trimmed.Contains("KEYBOARD", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Contains("ALPHAKEY", StringComparison.OrdinalIgnoreCase))
                    {
                        isKeyboard = true;
                    }
                    if (trimmed.Contains("CURSOR", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.Contains("MOUSE", StringComparison.OrdinalIgnoreCase))
                    {
                        isMouse = true;
                    }
                }
                else if (trimmed.StartsWith("Enabled:", StringComparison.OrdinalIgnoreCase))
                {
                    blockEnabled = trimmed.EndsWith("true", StringComparison.OrdinalIgnoreCase);
                }
            }

            CommitBlock();

            string summary =
                $"Keyboard(detected={kbdFound}, enabled={kbdEnabled}), Mouse(detected={mouseFound}, enabled={mouseEnabled})";
            return new UhidVerificationResult(kbdFound, kbdEnabled, mouseFound, mouseEnabled, summary);
        }
    }

    /// <summary>
    /// Asynchronous, bounded, rate-limited diagnostic logger with background TXT/JSON export,
    /// log rotation, configurable minimum severity, and automatic privacy redaction.
    /// </summary>
    public sealed class DiagnosticLogService : IDisposable
    {
        private readonly string _logDirectory;
        private readonly string _activeLogFile;
        private readonly object _bufferLock = new object();
        private readonly List<ProcessLogEntry> _history = new List<ProcessLogEntry>(2048);
        private readonly ConcurrentDictionary<string, DateTime> _rateLimitMap = new(StringComparer.Ordinal);
        private readonly int _maxHistory;
        private readonly long _maxFileBytes;
        private readonly int _maxRotatedFiles;
        private readonly ConcurrentQueue<string> _pendingDiskLines = new();
        private readonly SemaphoreSlim _flushLock = new(1, 1);
        private readonly Timer _flushTimer;
        private bool _disposed;

        public ProcessLogLevel MinimumLevel { get; set; } = ProcessLogLevel.Info;

        public event Action<ProcessLogEntry>? EntryLogged;

        public DiagnosticLogService(
            string? logDirectory = null,
            int maxHistory = 2000,
            long maxFileBytes = 2 * 1024 * 1024,
            int maxRotatedFiles = 3)
        {
            _logDirectory = string.IsNullOrWhiteSpace(logDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScrcpyDeX", "Logs")
                : logDirectory;
            _activeLogFile = Path.Combine(_logDirectory, "scrcpydex.log");
            _maxHistory = Math.Max(100, maxHistory);
            _maxFileBytes = Math.Max(64 * 1024, maxFileBytes);
            _maxRotatedFiles = Math.Max(1, maxRotatedFiles);
            _flushTimer = new Timer(_ => _ = FlushToDiskAsync(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }

        public void Record(ProcessLogEntry entry)
        {
            if (entry.Level < MinimumLevel)
            {
                return;
            }

            lock (_bufferLock)
            {
                if (_history.Count >= _maxHistory)
                {
                    _history.RemoveAt(0);
                }
                _history.Add(entry);
            }

            // Redact sensitive values before queueing for disk persistence
            string safeLine = LogRedactor.Redact(entry.ToString());
            _pendingDiskLines.Enqueue(safeLine);
            if (_pendingDiskLines.Count >= 32)
            {
                _ = FlushToDiskAsync();
            }

            EntryLogged?.Invoke(entry);
        }

        public bool RecordRateLimited(
            string rateKey,
            TimeSpan minInterval,
            string message,
            ProcessLogLevel level,
            LogCategory category)
        {
            DateTime now = DateTime.UtcNow;
            bool shouldEmit = false;

            _rateLimitMap.AddOrUpdate(
                rateKey,
                _ =>
                {
                    shouldEmit = true;
                    return now;
                },
                (_, last) =>
                {
                    if (now - last >= minInterval)
                    {
                        shouldEmit = true;
                        return now;
                    }
                    return last;
                });

            if (!shouldEmit) return false;

            Record(new ProcessLogEntry(DateTimeOffset.Now, message, level, category, LogClockSource.HostLocal));
            return true;
        }

        public IReadOnlyList<ProcessLogEntry> Snapshot()
        {
            lock (_bufferLock)
            {
                return _history.ToList();
            }
        }

        public void Clear()
        {
            lock (_bufferLock)
            {
                _history.Clear();
            }
        }

        public async Task ExportToTxtAsync(string filePath, IEnumerable<string>? knownSerials = null, bool redact = true, CancellationToken ct = default)
        {
            var entries = Snapshot();
            var sb = new StringBuilder(entries.Count * 96);
            foreach (var entry in entries)
            {
                string line = entry.ToString();
                sb.AppendLine(redact ? LogRedactor.Redact(line, knownSerials) : line);
            }

            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(filePath, sb.ToString(), Encoding.UTF8, ct).ConfigureAwait(false);
        }

        public async Task ExportToJsonAsync(string filePath, IEnumerable<string>? knownSerials = null, bool redact = true, CancellationToken ct = default)
        {
            var entries = Snapshot().Select(e => new
            {
                timestamp = e.TimestampOffset.ToString("O"),
                clockSource = e.ClockSource.ToString(),
                level = e.Level.ToString(),
                category = e.Category.ToString(),
                message = redact ? LogRedactor.Redact(e.Text, knownSerials) : e.Text
            }).ToList();

            string json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(filePath, json, Encoding.UTF8, ct).ConfigureAwait(false);
        }

        public async Task FlushToDiskAsync()
        {
            if (_disposed || _pendingDiskLines.IsEmpty) return;
            if (!await _flushLock.WaitAsync(0).ConfigureAwait(false)) return;

            try
            {
                Directory.CreateDirectory(_logDirectory);
                RotateIfNeeded();

                var lines = new List<string>();
                while (_pendingDiskLines.TryDequeue(out string? line))
                {
                    lines.Add(line);
                }

                if (lines.Count > 0)
                {
                    await File.AppendAllLinesAsync(_activeLogFile, lines, Encoding.UTF8).ConfigureAwait(false);
                }
            }
            catch
            {
                // Never crash host app on disk log failure
            }
            finally
            {
                _flushLock.Release();
            }
        }

        private void RotateIfNeeded()
        {
            if (!File.Exists(_activeLogFile)) return;
            var fi = new FileInfo(_activeLogFile);
            if (fi.Length < _maxFileBytes) return;

            for (int i = _maxRotatedFiles; i >= 1; i--)
            {
                string src = i == 1 ? _activeLogFile : $"{_activeLogFile}.{i - 1}";
                string dst = $"{_activeLogFile}.{i}";
                if (File.Exists(src))
                {
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(src, dst);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _flushTimer.Dispose();
            try
            {
                FlushToDiskAsync().GetAwaiter().GetResult();
            }
            catch { }
            _flushLock.Dispose();
        }
    }
}
