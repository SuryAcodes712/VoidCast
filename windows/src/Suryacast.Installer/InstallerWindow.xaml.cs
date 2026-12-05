using System;
using System.Threading.Tasks;
using System.Windows;
using Suryacast.Core.Install;

namespace Suryacast.Installer
{
    public partial class InstallerWindow : Window
    {
        private readonly InstallerCliOptions _options;

        public InstallerWindow(InstallerCliOptions options)
        {
            InitializeComponent();
            _options = options;

            if (_options.Uninstall)
            {
                TxtHeader.Text = "Uninstalling VoidCast (Suryacast 4K)";
                TxtSubheader.Text = "Removing files, shortcuts, and Windows registration...";
            }
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            var progress = new Progress<string>(msg => TxtStatus.Text = msg);
            try
            {
                var installer = new VoidCastInstaller(new WindowsInstallEnvironment());
                await Task.Run(() =>
                {
                    if (_options.Uninstall)
                        App.RunUninstall(installer, _options, progress);
                    else
                        App.RunInstall(installer, _options, progress);
                });

                PrgInstall.IsIndeterminate = false;
                PrgInstall.Value = 100;
                TxtStatus.Text = _options.Uninstall
                    ? "VoidCast uninstalled cleanly."
                    : "Ready! Launching Suryacast 4K...";

                await Task.Delay(750);
                Application.Current.Shutdown(0);
            }
            catch (Exception ex)
            {
                PrgInstall.IsIndeterminate = false;
                TxtStatus.Text = $"Error: {ex.Message}";
                MessageBox.Show($"Setup failed:\n{ex.Message}", "VoidCast Setup", MessageBoxButton.OK, MessageBoxImage.Error);
                Application.Current.Shutdown(1);
            }
        }
    }
}
