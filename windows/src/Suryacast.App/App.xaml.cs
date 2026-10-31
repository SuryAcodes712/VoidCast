using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace Suryacast.App
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                try
                {
                    string log = $"[{DateTime.Now}] AppDomain UnhandledException:\n{args.ExceptionObject}\n\n";
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "suryacast_crash.log"), log);
                }
                catch {}
            };

            DispatcherUnhandledException += (s, args) =>
            {
                try
                {
                    string log = $"[{DateTime.Now}] DispatcherUnhandledException:\n{args.Exception}\n\n";
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "suryacast_crash.log"), log);
                    MessageBox.Show($"Startup Error:\n{args.Exception.Message}\n\n{args.Exception.StackTrace}", "Suryacast Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    args.Handled = true;
                }
                catch {}
            };

            base.OnStartup(e);
        }
    }
}
