using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using LegionFanControlSetup.Services;

namespace LegionFanControlSetup
{
    public partial class MainWindow : Window
    {
        private readonly InstallerService _installer = new InstallerService();
        private readonly bool _isUninstallMode;
        private bool _completed;
        private bool _needsSelfDelete;
        private string _activeInstallDir;

        public MainWindow(bool isUninstallMode = false)
        {
            InitializeComponent();
            _isUninstallMode = isUninstallMode;

            if (_isUninstallMode)
            {
                _activeInstallDir = InstallerService.GetExistingInstallLocation();
                Title = "Uninstall Legion Fan Control";
                TxtHeaderTitle.Text = "Uninstall Legion Fan Control";
                TxtHeaderSubtitle.Text = "Remove application files, shortcuts, and Windows registration";
                TxtUninstallDir.Text = $"Install location: {_activeInstallDir}";
                PanelInstall.Visibility = Visibility.Collapsed;
                PanelUninstall.Visibility = Visibility.Visible;
                BtnPrimary.Content = "Uninstall";
                BtnPrimary.Style = (Style)FindResource("DangerButtonStyle");
            }
            else
            {
                TxtInstallDir.Text = InstallerService.GetExistingInstallLocation();
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            InstallerService.ApplyDarkTitleBar(this);
        }

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Choose the installation folder for Legion Fan Control";
                dlg.SelectedPath = Directory.Exists(TxtInstallDir.Text) ? TxtInstallDir.Text : InstallerService.DefaultInstallDirectory;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    string picked = dlg.SelectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!string.Equals(Path.GetFileName(picked), InstallerService.AppName, StringComparison.OrdinalIgnoreCase))
                    {
                        picked = Path.Combine(picked, InstallerService.AppName);
                    }
                    TxtInstallDir.Text = picked;
                }
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private async void BtnPrimary_Click(object sender, RoutedEventArgs e)
        {
            if (_completed)
            {
                if (!_isUninstallMode && ChkLaunch.IsChecked == true)
                {
                    try
                    {
                        InstallerService.LaunchInstalledApp(_activeInstallDir);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, $"Installed successfully, but failed to launch:\n\n{ex.Message}", "Legion Fan Control Setup", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                else if (_isUninstallMode && _needsSelfDelete)
                {
                    InstallerService.ScheduleSelfDelete(_activeInstallDir);
                }
                Close();
                return;
            }

            if (_isUninstallMode)
            {
                await RunUninstallAsync();
            }
            else
            {
                await RunInstallAsync();
            }
        }

        private async Task RunInstallAsync()
        {
            string dir = (TxtInstallDir.Text ?? string.Empty).Trim();
            if (InstallerService.IsUnsafeInstallDirectory(dir))
            {
                MessageBox.Show(this, "Please choose a dedicated folder (for example C:\\Program Files\\Legion Fan Control).", "Invalid Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _activeInstallDir = dir;
            InstallOptions options = new InstallOptions
            {
                InstallDirectory = dir,
                CreateStartMenuShortcut = ChkStartMenu.IsChecked == true,
                CreateDesktopShortcut = ChkDesktop.IsChecked == true,
                EnableStartupTask = ChkStartup.IsChecked == true,
                LaunchAfterInstall = ChkLaunch.IsChecked == true
            };

            PanelInstall.Visibility = Visibility.Collapsed;
            PanelProgress.Visibility = Visibility.Visible;
            BtnCancel.IsEnabled = false;
            BtnPrimary.IsEnabled = false;

            try
            {
                await Task.Run(() =>
                {
                    _installer.Install(options, (msg, pct) => Dispatcher.Invoke(() =>
                    {
                        TxtProgressStatus.Text = msg;
                        ProgressBar.Value = pct;
                    }));
                });

                _completed = true;
                TxtCompleteDetails.Text =
                    $"Legion Fan Control has been installed to:\n{options.InstallDirectory}\n\n" +
                    "You can launch it from the Start Menu or Desktop shortcut, and uninstall anytime from Windows Settings > Installed apps.";
                BtnPrimary.Content = "Finish";
                BtnPrimary.IsEnabled = true;
            }
            catch (Exception ex)
            {
                PanelProgress.Visibility = Visibility.Collapsed;
                PanelInstall.Visibility = Visibility.Visible;
                BtnCancel.IsEnabled = true;
                BtnPrimary.IsEnabled = true;
                MessageBox.Show(this, $"Installation failed:\n\n{ex.Message}", "Installation Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task RunUninstallAsync()
        {
            bool removeConfig = ChkRemoveConfig.IsChecked == true;
            PanelUninstall.Visibility = Visibility.Collapsed;
            PanelProgress.Visibility = Visibility.Visible;
            BtnCancel.IsEnabled = false;
            BtnPrimary.IsEnabled = false;

            try
            {
                _needsSelfDelete = await Task.Run(() =>
                    _installer.Uninstall(_activeInstallDir, removeConfig, (msg, pct) => Dispatcher.Invoke(() =>
                    {
                        TxtProgressStatus.Text = msg;
                        ProgressBar.Value = pct;
                    })));

                _completed = true;
                TxtCompleteDetails.Text = "Legion Fan Control has been removed from your computer.";
                BtnPrimary.Style = (Style)FindResource("PrimaryButtonStyle");
                BtnPrimary.Content = "Close";
                BtnPrimary.IsEnabled = true;
            }
            catch (Exception ex)
            {
                PanelProgress.Visibility = Visibility.Collapsed;
                PanelUninstall.Visibility = Visibility.Visible;
                BtnCancel.IsEnabled = true;
                BtnPrimary.IsEnabled = true;
                MessageBox.Show(this, $"Uninstallation failed:\n\n{ex.Message}", "Uninstall Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
