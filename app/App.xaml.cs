using System;
using System.Linq;
using System.Windows;
using LegionFanControl.Services;
using LegionFanControl.Windows;

namespace LegionFanControl
{
    public partial class App : Application
    {
        private SingleInstanceService _singleInstance;
        private LenovoWmiService _wmi;
        private TrayIconService _tray;
        private MainWindow _mainWindow;

        protected override async void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            bool isStartupLaunch = e.Args != null && e.Args.Any(a =>
                string.Equals(a, "--startup", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/startup", StringComparison.OrdinalIgnoreCase));

            _singleInstance = new SingleInstanceService();
            if (!_singleInstance.TryAcquireOrActivateExisting(() => Dispatcher.Invoke(() => _mainWindow?.RestoreFromTray())))
            {
                Shutdown();
                return;
            }

            DispatcherUnhandledException += (s, ex) =>
            {
                MessageBox.Show($"Unexpected error:\n\n{ex.Exception.Message}", "Legion Fan Control", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };

            try
            {
                _wmi = new LenovoWmiService();
                ConfigService config = new ConfigService();
                StartupTaskService startup = new StartupTaskService();
                _tray = new TrayIconService();

                _mainWindow = new MainWindow(_wmi, config, startup, _tray);
                MainWindow = _mainWindow;

                await _mainWindow.InitializeAsync(isStartupLaunch);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to initialize Legion Fan Control:\n\n{ex.Message}", "Legion Fan Control", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _mainWindow?.PrepareForShutdown();
            _tray?.Dispose();
            _wmi?.Dispose();
            _singleInstance?.Dispose();
            base.OnExit(e);
        }
    }
}
