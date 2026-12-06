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
using System.Text.Json.Serialization;

namespace ScrcpyDex.Core.IO
{
    public enum LogCategory
    {
        General,
        Application,
        Session,
        InputKeyboard,
        InputMouse,
        Adb,
        Scrcpy,
        Diagnostics
    }

    public enum LogClockSource
    {
        HostLocal,
        ProcessStreamUtc,
        Device
    }

    public readonly struct ProcessLogEntry : IEquatable<ProcessLogEntry>
    {
        public DateTime Timestamp { get; }
        public DateTimeOffset TimestampOffset { get; }
        public string Text { get; }
        public ProcessLogLevel Level { get; }
        public LogCategory Category { get; }
        public LogClockSource ClockSource { get; }

        [JsonIgnore]
        public bool IsError => Level == ProcessLogLevel.Error || Level == ProcessLogLevel.Critical;

        [JsonIgnore]
        public bool IsWarning => Level == ProcessLogLevel.Warning;

        [JsonIgnore]
        public bool IsSuccess => Level == ProcessLogLevel.Success;

        [JsonIgnore]
        public string LevelTag => Level switch
        {
            ProcessLogLevel.Trace => "TRACE",
            ProcessLogLevel.Debug => "DEBUG",
            ProcessLogLevel.Info => "INFO",
            ProcessLogLevel.Success => "SUCCESS",
            ProcessLogLevel.Warning => "WARN",
            ProcessLogLevel.Error => "ERR",
            ProcessLogLevel.Critical => "CRIT",
            _ => "INFO"
        };

        [JsonIgnore]
        public string CategoryTag => Category switch
        {
            LogCategory.Application => "APP",
            LogCategory.Session => "SESSION",
            LogCategory.InputKeyboard => "KBD",
            LogCategory.InputMouse => "MOUSE",
            LogCategory.Adb => "ADB",
            LogCategory.Scrcpy => "SCRCPY",
            LogCategory.Diagnostics => "DIAG",
            _ => "SYS"
        };

        public ProcessLogEntry(DateTime timestamp, string text, ProcessLogLevel level)
            : this(NormalizeToLocalOffset(timestamp), text, level, LogCategory.General, LogClockSource.HostLocal)
        {
        }

        public ProcessLogEntry(DateTime timestamp, string text, bool isError)
            : this(timestamp, text, isError ? ProcessLogLevel.Error : ProcessLogLevel.Info)
        {
        }

        public ProcessLogEntry(
            DateTimeOffset timestampOffset,
            string text,
            ProcessLogLevel level,
            LogCategory category = LogCategory.General,
            LogClockSource clockSource = LogClockSource.HostLocal)
        {
            TimestampOffset = timestampOffset.ToLocalTime();
            Timestamp = TimestampOffset.DateTime;
            Text = text ?? string.Empty;
            Level = level;
            Category = category;
            ClockSource = clockSource;
        }

        private static DateTimeOffset NormalizeToLocalOffset(DateTime timestamp)
        {
            return timestamp.Kind == DateTimeKind.Utc
                ? new DateTimeOffset(timestamp, TimeSpan.Zero).ToLocalTime()
                : new DateTimeOffset(DateTime.SpecifyKind(timestamp, DateTimeKind.Local));
        }

        public override string ToString() =>
            $"[{Timestamp:HH:mm:ss.fff}] [{LevelTag}] [{CategoryTag}] {Text}";

        public bool Equals(ProcessLogEntry other) =>
            TimestampOffset == other.TimestampOffset &&
            Text == other.Text &&
            Level == other.Level &&
            Category == other.Category &&
            ClockSource == other.ClockSource;

        public override bool Equals(object? obj) => obj is ProcessLogEntry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(TimestampOffset, Text, Level, Category, ClockSource);

        public static bool operator ==(ProcessLogEntry left, ProcessLogEntry right) => left.Equals(right);
        public static bool operator !=(ProcessLogEntry left, ProcessLogEntry right) => !left.Equals(right);
    }
}
