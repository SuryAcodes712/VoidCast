using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Suryacast.App.Rendering;
using Suryacast.Core.App;

namespace Suryacast.App
{
    public partial class App : Application
    {
        private SingleInstanceCoordinator? _singleInstance;

        protected override void OnStartup(StartupEventArgs e)
        {
            _singleInstance = new SingleInstanceCoordinator();
            if (!_singleInstance.IsPrimaryInstance)
            {
                _singleInstance.SignalExistingInstance();
                _singleInstance.Dispose();
                _singleInstance = null;
                Shutdown(0);
                return;
            }

            base.OnStartup(e);

            // Register unhandled exception handlers FIRST
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                try
                {
                    string log = $"[{DateTime.Now}] AppDomain UnhandledException:\n{args.ExceptionObject}\n\n";
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "suryacast_crash.log"), log);
                }
                catch { }
            };

            DispatcherUnhandledException += (s, args) =>
            {
                try
                {
                    Exception? ex = args.Exception;
                    string fullError = ex?.ToString() ?? "Unknown error";
                    string rootCause = ex?.Message ?? "Unknown";
                    while (ex?.InnerException != null)
                    {
                        ex = ex.InnerException;
                        rootCause += $"\n--> Caused by: {ex.Message}";
                    }

                    string log = $"[{DateTime.Now}] DispatcherUnhandledException:\n{fullError}\n\n";
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "suryacast_crash.log"), log);
                    MessageBox.Show($"Startup Error:\n{rootCause}\n\n{args.Exception?.StackTrace}", "Suryacast Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    args.Handled = true;
                }
                catch { }
            };

            // Initialize native FFmpeg libraries BEFORE MainWindow is constructed
            // (MainWindow creates a VideoDecoder in its field initializer)
            VideoDecoder.InitializeNativeLibraries();

            // Now it is safe to create and show the main window
            var mainWindow = new MainWindow();
            MainWindow = mainWindow;
            mainWindow.Show();

            _singleInstance?.StartActivationListener(() => Dispatcher.BeginInvoke(() => ActivateExistingWindow()));
        }

        private void ActivateExistingWindow()
        {
            if (MainWindow is not Window win)
                return;

            if (win.WindowState == WindowState.Minimized)
                win.WindowState = WindowState.Normal;

            win.Show();
            bool wasTopmost = win.Topmost;
            win.Topmost = true;
            win.Topmost = wasTopmost;
            win.Activate();
            win.Focus();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _singleInstance?.Dispose();
            _singleInstance = null;
            base.OnExit(e);
        }
    }
}
