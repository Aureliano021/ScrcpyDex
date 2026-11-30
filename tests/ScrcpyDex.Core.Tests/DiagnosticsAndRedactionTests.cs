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
using System.IO;
using System.Threading.Tasks;
using ScrcpyDex.Core.Diagnostics;
using ScrcpyDex.Core.IO;
using Xunit;

namespace ScrcpyDex.Core.Tests
{
    public class DiagnosticsAndRedactionTests
    {
        [Fact]
        public void ParseDumpsysInputForScrcpy_DetectsDisabledUhidDevicesOnWrongDisplay()
        {
            const string brokenDumpsys = @"
  25: scrcpy
    Classes: KEYBOARD | ALPHAKEY
    Enabled: false
    DisplayId: -1
    UniqueId: uhid:android:25
  26: scrcpy
    Classes: CURSOR
    Enabled: false
    DisplayId: -1
    UniqueId: uhid:android:26
";

            var result = InputDiagnosticsService.ParseDumpsysInputForScrcpy(brokenDumpsys);

            Assert.True(result.KeyboardDetected);
            Assert.False(result.KeyboardEnabled);
            Assert.True(result.MouseDetected);
            Assert.False(result.MouseEnabled);
        }

        [Fact]
        public void ParseDumpsysInputForScrcpy_DetectsEnabledUhidKeyboardAndMouseOnValidDeXDisplay()
        {
            const string healthyDumpsys = @"
  31: scrcpy
    Classes: KEYBOARD | ALPHAKEY
    Enabled: true
    DisplayId: 49
    UniqueId: wifi:00:11:22:33:44:55
  32: scrcpy
    Classes: CURSOR
    Enabled: true
    DisplayId: 49
    UniqueId: wifi:00:11:22:33:44:55
";

            var result = InputDiagnosticsService.ParseDumpsysInputForScrcpy(healthyDumpsys);

            Assert.True(result.KeyboardDetected);
            Assert.True(result.KeyboardEnabled);
            Assert.True(result.MouseDetected);
            Assert.True(result.MouseEnabled);
        }

        [Fact]
        public void DetectPhysicalInputDevices_ReturnsValidInventoryWithoutThrowing()
        {
            var inv = InputDiagnosticsService.DetectPhysicalInputDevices();

            Assert.NotNull(inv);
            Assert.NotNull(inv.KeyboardNames);
            Assert.NotNull(inv.MouseNames);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(inv.KeyboardCount >= 1);
                Assert.True(inv.MouseCount >= 1);
            }
        }

        [Fact]
        public void LogRedactor_MasksSerialsLanIpsUserPathsAndPairingCodes_WhilePreservingLoopback()
        {
            string input = @"Device R5CW123456 at 192.168.1.45:5555 under C:\Users\AliceUser\Logs pair code=123456 on 127.0.0.1:27183";
            string redacted = LogRedactor.Redact(input, new[] { "R5CW123456" });

            Assert.DoesNotContain("R5CW123456", redacted);
            Assert.DoesNotContain("192.168.1.45", redacted);
            Assert.DoesNotContain("AliceUser", redacted);
            Assert.DoesNotContain("123456", redacted);
            Assert.Contains("127.0.0.1", redacted);
        }

        [Fact]
        public async Task DiagnosticLogService_RateLimitsAndExportsRedactedTxtAndJson()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "ScrcpyDeX_DiagTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                using var service = new DiagnosticLogService(tempDir, maxHistory: 50);
                service.MinimumLevel = ProcessLogLevel.Trace;

                bool first = service.RecordRateLimited("key-1", TimeSpan.FromMinutes(1), "High frequency event", ProcessLogLevel.Trace, LogCategory.InputKeyboard);
                bool second = service.RecordRateLimited("key-1", TimeSpan.FromMinutes(1), "High frequency event", ProcessLogLevel.Trace, LogCategory.InputKeyboard);

                Assert.True(first);
                Assert.False(second);

                service.Record(new ProcessLogEntry(DateTimeOffset.Now, "Connected to R5CW123456 at 10.0.0.25", ProcessLogLevel.Success, LogCategory.Adb));

                string txtPath = Path.Combine(tempDir, "export.txt");
                string jsonPath = Path.Combine(tempDir, "export.json");

                await service.ExportToTxtAsync(txtPath, new[] { "R5CW123456" }, redact: true);
                await service.ExportToJsonAsync(jsonPath, new[] { "R5CW123456" }, redact: true);

                string txt = await File.ReadAllTextAsync(txtPath);
                string json = await File.ReadAllTextAsync(jsonPath);

                Assert.DoesNotContain("R5CW123456", txt);
                Assert.DoesNotContain("10.0.0.25", txt);
                Assert.DoesNotContain("R5CW123456", json);
                Assert.DoesNotContain("10.0.0.25", json);
                Assert.Contains("clockSource", json);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
