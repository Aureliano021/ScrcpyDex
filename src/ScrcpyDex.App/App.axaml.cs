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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ScrcpyDex.App.ViewModels;
using ScrcpyDex.App.Views;

namespace ScrcpyDex.App
{
    public partial class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // Explicitly tie desktop application lifetime ONLY to main window closure,
                // never to child scrcpy session termination.
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

                var viewModel = new MainWindowViewModel();
                var window = new MainWindow
                {
                    DataContext = viewModel
                };
                viewModel.SetStorageProvider(window.StorageProvider);
                viewModel.OpenConsoleWindowRequested = window.OpenOrActivateConsoleWindow;
                desktop.MainWindow = window;

                Dispatcher.UIThread.UnhandledException += (_, e) =>
                {
                    viewModel.ReportUnexpectedException(e.Exception, "UIThread");
                    e.Handled = true;
                };

                Program.GlobalExceptionCaptured += (ex, source) =>
                {
                    viewModel.ReportUnexpectedException(ex, source);
                };

                desktop.Exit += (_, _) =>
                {
                    viewModel.RecordApplicationExit();
                    viewModel.Dispose();
                };
            }

            base.OnFrameworkInitializationCompleted();
        }
    }
}
