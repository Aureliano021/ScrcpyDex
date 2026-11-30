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
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using ScrcpyDex.Core.IO;

namespace ScrcpyDex.App.Converters
{
    /// <summary>
    /// Converts a ProcessLogEntry or ProcessLogLevel to a foreground brush for terminal display.
    /// </summary>
    public sealed class LogEntryBrushConverter : IValueConverter
    {
        private static readonly IBrush TraceBrush = new SolidColorBrush(Color.Parse("#6E6E78"));
        private static readonly IBrush DebugBrush = new SolidColorBrush(Color.Parse("#94A3B8"));
        private static readonly IBrush StandardBrush = new SolidColorBrush(Color.Parse("#E2E8F0"));
        private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#34D399"));
        private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#FBBF24"));
        private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#FB7185"));
        private static readonly IBrush CriticalBrush = new SolidColorBrush(Color.Parse("#FF453A"));

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is ProcessLogEntry entry)
            {
                return ConvertLevel(entry.Level);
            }

            if (value is ProcessLogLevel level)
            {
                return ConvertLevel(level);
            }

            if (value is bool isError)
            {
                return isError ? ErrorBrush : StandardBrush;
            }

            return StandardBrush;
        }

        private static IBrush ConvertLevel(ProcessLogLevel level) => level switch
        {
            ProcessLogLevel.Trace => TraceBrush,
            ProcessLogLevel.Debug => DebugBrush,
            ProcessLogLevel.Success => SuccessBrush,
            ProcessLogLevel.Warning => WarningBrush,
            ProcessLogLevel.Error => ErrorBrush,
            ProcessLogLevel.Critical => CriticalBrush,
            _ => StandardBrush
        };

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
