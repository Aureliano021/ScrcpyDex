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
using System.Text.RegularExpressions;

namespace ScrcpyDex.Core.IO
{
    /// <summary>
    /// Redacts private identifiers (device serials, LAN IPv4 addresses, Windows/POSIX usernames,
    /// and ADB wireless pairing codes) before exporting logs or copying diagnostic CLI commands.
    /// </summary>
    public static class LogRedactor
    {
        private static readonly Regex Ipv4WithOptionalPortRegex = new(
            @"\b(?!127\.0\.0\.1\b)(?!0\.0\.0\.0\b)(?:(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)\.){3}(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?::(\d{1,5}))?\b",
            RegexOptions.Compiled);

        private static readonly Regex WindowsUserPathRegex = new(
            @"([A-Za-z]:\\Users\\)([^\\/:*?""<>|\r\n]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PosixHomePathRegex = new(
            @"(/home/|/Users/)([^/\s]+)",
            RegexOptions.Compiled);

        private static readonly Regex AdbPairCodeRegex = new(
            @"(\b(?:pair\s+\S+\s+|pair\s+code\s*[=:]\s*))(\d{4,10})\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex AdbSerialFlagRegex = new(
            @"(-s\s+)([A-Za-z0-9._:-]{5,})",
            RegexOptions.Compiled);

        public static string Redact(string? input, IEnumerable<string>? knownSerials = null)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }

            string result = input;

            // 1. Redact explicit known hardware/wireless serials
            if (knownSerials != null)
            {
                foreach (string serial in knownSerials)
                {
                    if (string.IsNullOrWhiteSpace(serial) || serial.Length < 4) continue;
                    string masked = MaskSerial(serial);
                    result = result.Replace(serial, masked, StringComparison.OrdinalIgnoreCase);
                }
            }

            // 2. Redact -s <serial> tokens in CLI commands
            result = AdbSerialFlagRegex.Replace(result, m =>
                $"{m.Groups[1].Value}{MaskSerial(m.Groups[2].Value)}");

            // 3. Redact pairing codes
            result = AdbPairCodeRegex.Replace(result, "$1[REDACTED-CODE]");

            // 4. Redact non-loopback IPv4 addresses (preserving port if present)
            result = Ipv4WithOptionalPortRegex.Replace(result, m =>
                m.Groups[1].Success ? $"[LAN-IP]:{m.Groups[1].Value}" : "[LAN-IP]");

            // 5. Redact Windows and POSIX usernames in file paths
            result = WindowsUserPathRegex.Replace(result, "$1[USER]");
            result = PosixHomePathRegex.Replace(result, "$1[USER]");

            return result;
        }

        public static string MaskSerial(string? serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return "[SERIAL]";
            string trimmed = serial.Trim();
            if (trimmed.Length <= 4) return "[SERIAL]";
            return $"[SERIAL-***{trimmed[^4..]}]";
        }
    }
}
