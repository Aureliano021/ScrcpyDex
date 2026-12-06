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
using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using ScrcpyDex.App.ViewModels;
using ScrcpyDex.Core.IO;

namespace ScrcpyDex.App.Views
{
    /// <summary>
    /// Dedicated real-time diagnostic console and telemetry dashboard window for ScrcpyDeX, ADB, and scrcpy streams.
    /// </summary>
    public partial class ConsoleWindow : Window
    {
        private static readonly IBrush TimestampBrush = new SolidColorBrush(Color.Parse("#86868B"));
        private static readonly IBrush CategoryBrush = new SolidColorBrush(Color.Parse("#8E9AAE"));
        private static readonly IBrush TraceBrush = new SolidColorBrush(Color.Parse("#7D8590"));
        private static readonly IBrush DebugBrush = new SolidColorBrush(Color.Parse("#60A5FA"));
        private static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#D0D0D7"));
        private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#34D399"));
        private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#FFAA00"));
        private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#FF453A"));
        private static readonly IBrush CriticalBrush = new SolidColorBrush(Color.Parse("#FF2D55"));

        private INotifyCollectionChanged? _subscribedLogEntries;
        private ScrollViewer? _terminalScroller;
        private SelectableTextBlock? _terminalTextBlock;
        private MainWindowViewModel? _viewModel;
        private int _scrollRequestsPending;

        public ConsoleWindow()
        {
            InitializeComponent();
        }

        public ConsoleWindow(MainWindowViewModel viewModel) : this()
        {
            DataContext = viewModel;
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);

            _terminalScroller = this.FindControl<ScrollViewer>("TerminalScrollViewer");
            _terminalTextBlock = this.FindControl<SelectableTextBlock>("TerminalTextBlock");

            if (_terminalScroller != null)
            {
                _terminalScroller.LayoutUpdated += OnTerminalLayoutUpdated;
            }

            if (DataContext is MainWindowViewModel vm)
            {
                _viewModel = vm;
                _viewModel.ConsoleFilterChanged -= OnConsoleFilterChanged;
                _viewModel.ConsoleFilterChanged += OnConsoleFilterChanged;

                if (_subscribedLogEntries != null)
                {
                    _subscribedLogEntries.CollectionChanged -= OnLogEntriesChanged;
                }

                _subscribedLogEntries = vm.LogEntries as INotifyCollectionChanged;
                if (_subscribedLogEntries != null)
                {
                    _subscribedLogEntries.CollectionChanged += OnLogEntriesChanged;
                }

                RenderAllLogs();
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.ConsoleFilterChanged -= OnConsoleFilterChanged;
            }

            if (_subscribedLogEntries != null)
            {
                _subscribedLogEntries.CollectionChanged -= OnLogEntriesChanged;
                _subscribedLogEntries = null;
            }

            if (_terminalScroller != null)
            {
                _terminalScroller.LayoutUpdated -= OnTerminalLayoutUpdated;
            }

            base.OnClosed(e);
        }

        private void OnConsoleFilterChanged(object? sender, EventArgs e)
        {
            Dispatcher.UIThread.Post(RenderAllLogs);
        }

        private void OnCopySelectedClicked(object? sender, RoutedEventArgs e)
        {
            string? selected = _terminalTextBlock?.SelectedText;
            _ = _viewModel?.CopySelectedLogsAsync(selected);
        }

        private void OnTerminalLayoutUpdated(object? sender, EventArgs e)
        {
            if (_scrollRequestsPending > 0 && _terminalScroller != null)
            {
                _scrollRequestsPending--;
                if (_viewModel == null || _viewModel.AutoScrollEnabled)
                {
                    _terminalScroller.ScrollToEnd();
                }
            }
        }

        private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => OnLogEntriesChanged(sender, e));
                return;
            }

            if (_terminalTextBlock == null || _viewModel == null) return;

            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                _terminalTextBlock.Inlines?.Clear();
                return;
            }

            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems != null)
            {
                var inlines = _terminalTextBlock.Inlines ??= new InlineCollection();
                bool addedAny = false;
                foreach (ProcessLogEntry entry in e.NewItems)
                {
                    if (MatchesFilter(entry))
                    {
                        AppendLogEntry(inlines, entry, _viewModel.RedactSensitiveLogs);
                        addedAny = true;
                    }
                }
                if (addedAny)
                {
                    RequestTerminalScroll();
                }
            }
            else
            {
                RenderAllLogs();
            }
        }

        private bool MatchesFilter(ProcessLogEntry entry)
        {
            if (_viewModel == null) return true;

            if (entry.Level < _viewModel.GetMinimumFilteredLogLevel())
            {
                return false;
            }

            string query = _viewModel.ConsoleSearchQuery?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(query))
            {
                return true;
            }

            return entry.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   entry.CategoryTag.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                   entry.LevelTag.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        private void RenderAllLogs()
        {
            if (_terminalTextBlock == null || _viewModel == null) return;

            var inlines = _terminalTextBlock.Inlines ??= new InlineCollection();
            inlines.Clear();
            foreach (var entry in _viewModel.LogEntries)
            {
                if (MatchesFilter(entry))
                {
                    AppendLogEntry(inlines, entry, _viewModel.RedactSensitiveLogs);
                }
            }
            RequestTerminalScroll();
        }

        private static void AppendLogEntry(InlineCollection inlines, ProcessLogEntry entry, bool redact)
        {
            string clockTag = entry.ClockSource switch
            {
                LogClockSource.ProcessStreamUtc => "PROC->LOC",
                LogClockSource.Device => "DEV",
                _ => "LOCAL"
            };

            inlines.Add(new Run($"[{entry.TimestampOffset:HH:mm:ss.fff}] ")
            {
                Foreground = TimestampBrush
            });

            var levelBrush = entry.Level switch
            {
                ProcessLogLevel.Trace => TraceBrush,
                ProcessLogLevel.Debug => DebugBrush,
                ProcessLogLevel.Success => SuccessBrush,
                ProcessLogLevel.Warning => WarningBrush,
                ProcessLogLevel.Error => ErrorBrush,
                ProcessLogLevel.Critical => CriticalBrush,
                _ => InfoBrush
            };

            inlines.Add(new Run($"[{entry.LevelTag}] ")
            {
                Foreground = levelBrush,
                FontWeight = entry.Level >= ProcessLogLevel.Warning || entry.Level == ProcessLogLevel.Success
                    ? FontWeight.Bold
                    : FontWeight.SemiBold
            });

            inlines.Add(new Run($"[{entry.CategoryTag}|{clockTag}] ")
            {
                Foreground = CategoryBrush
            });

            string displayMessage = redact ? LogRedactor.Redact(entry.Text) : entry.Text;
            inlines.Add(new Run(displayMessage)
            {
                Foreground = levelBrush
            });

            inlines.Add(new LineBreak());
        }

        private void RequestTerminalScroll()
        {
            if (_terminalScroller == null) return;
            if (_viewModel != null && !_viewModel.AutoScrollEnabled) return;

            _scrollRequestsPending = 2;
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel == null || _viewModel.AutoScrollEnabled)
                {
                    _terminalScroller.ScrollToEnd();
                }
            }, DispatcherPriority.Loaded);
        }
    }
}
