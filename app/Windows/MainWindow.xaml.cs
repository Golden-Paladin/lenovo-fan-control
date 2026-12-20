using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LegionFanControl.Models;
using LegionFanControl.Services;
using Microsoft.Win32;

namespace LegionFanControl.Windows
{
    public partial class MainWindow : Window
    {
        private const int MaxTelemetrySamples = 240;

        private readonly LenovoWmiService _wmi;
        private readonly ConfigService _config;
        private readonly StartupTaskService _startup;
        private readonly TrayIconService _tray;

        private readonly DispatcherTimer _refreshTimer;
        private readonly DispatcherTimer _reapplyTimer;
        private readonly DispatcherTimer _feedbackClearTimer;
        private readonly List<TelemetrySample> _samples = new List<TelemetrySample>();

        private FanStatus _lastStatus = new FanStatus();
        private AppSettings _settings;
        private FanTableInfo _tableInfo;
        private List<FanProfile> _profiles = new List<FanProfile>();
        private int[] _appliedCurve;
        private DateTime? _lastAppliedTime;
        private DiagnosticReport _lastDiagnosticReport;
        private bool _wmiConnected;
        private bool _isUpdatingUi;
        private bool _isBusyApplying;
        private bool _allowClose;

        public MainWindow(
            LenovoWmiService wmi,
            ConfigService config,
            StartupTaskService startup,
            TrayIconService tray)
        {
            InitializeComponent();

            _wmi = wmi;
            _config = config;
            _startup = startup;
            _tray = tray;

            _refreshTimer = new DispatcherTimer();
            _refreshTimer.Tick += async (s, e) => await RefreshTelemetryAsync();

            _reapplyTimer = new DispatcherTimer();
            _reapplyTimer.Tick += async (s, e) => await RunReapplyTickAsync();

            _feedbackClearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _feedbackClearTimer.Tick += (s, e) =>
            {
                _feedbackClearTimer.Stop();
                TxtActionFeedback.Text = string.Empty;
            };

            CurveEditor.CurveChanged += OnCurveEdited;
            WireTrayEvents();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowThemeHelper.ApplyDarkTitleBar(this);
        }

        public async Task InitializeAsync(bool isStartupLaunch)
        {
            var probe = await _wmi.ProbeConnectionAsync();
            _wmiConnected = probe.Ok;

            if (_wmiConnected)
            {
                _tableInfo = await _wmi.GetFanTableInfoAsync();
            }
            else if (isStartupLaunch)
            {
                // At Windows logon, ACPI/WMI can finish initializing a few seconds after desktop startup
                for (int attempt = 0; attempt < 3 && !_wmiConnected; attempt++)
                {
                    await Task.Delay(2000);
                    probe = await _wmi.ProbeConnectionAsync();
                    _wmiConnected = probe.Ok;
                }

                _tableInfo = _wmiConnected
                    ? await _wmi.GetFanTableInfoAsync()
                    : await _wmi.GetFanTableInfoAsync();
            }
            else
            {
                _tableInfo = await _wmi.GetFanTableInfoAsync();
            }

            _settings = _config.Load(_tableInfo.MaxLevel);
            CurveEditor.SetTableInfo(_tableInfo);

            // Initial curve: saved curve -> current BIOS table -> Default preset
            int[] initialCurve = _settings.ActiveCurve;
            if ((initialCurve == null || initialCurve.Length == 0) && _wmiConnected)
            {
                initialCurve = await _wmi.ReadCurrentCurveAsync(_tableInfo.MaxLevel);
            }
            if (initialCurve == null || initialCurve.Length == 0)
            {
                initialCurve = LenovoWmiService.GetBuiltInPresets(_tableInfo.MaxLevel)
                    .First(p => p.Name == "Default").Levels;
            }

            CurveEditor.SetLevels(initialCurve);
            ApplySettingsToUi();
            ReloadProfilesList(_settings.ActiveProfileName);
            UpdateWmiStatusBanner(probe.Ok, probe.Error);
            RefreshStartupTaskStatus();

            ConfigureTimers();
            _refreshTimer.Start();
            _reapplyTimer.Start();

            if (_wmiConnected && (isStartupLaunch || _settings.AutoApplyOnLaunch))
            {
                await ApplyCurveAsync(CurveEditor.Levels, _settings.ActiveProfileName, silent: true);
            }

            await RefreshTelemetryAsync();

            if (!isStartupLaunch)
            {
                if (_settings.StartMinimized)
                {
                    _tray.ShowBalloon("Legion Fan Control", "Running in the system tray.");
                }
                else
                {
                    RestoreFromTray();
                }
            }
        }

        public void RestoreFromTray()
        {
            if (!IsVisible)
            {
                Show();
            }
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        public void PrepareForShutdown()
        {
            _allowClose = true;
            _refreshTimer.Stop();
            _reapplyTimer.Stop();
            _feedbackClearTimer.Stop();
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (WindowState == WindowState.Minimized && _settings != null && _settings.MinimizeToTray)
            {
                Hide();
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_allowClose && _settings != null && _settings.CloseToTray)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            PrepareForShutdown();
            base.OnClosing(e);
        }

        private void WireTrayEvents()
        {
            _tray.OpenRequested += () => Dispatcher.Invoke(RestoreFromTray);
            _tray.ModeRequested += mode => Dispatcher.Invoke(async () => await HandleTrayModeAsync(mode));
            _tray.ApplyProfileRequested += profile => Dispatcher.Invoke(async () =>
            {
                if (profile == null) return;
                CurveEditor.SetLevels(profile.Levels);
                SelectProfileInCombo(profile.Name);
                await ApplyCurveAsync(profile.Levels, profile.Name, silent: true);
            });
            _tray.ToggleFullSpeedRequested += () => Dispatcher.Invoke(async () => await ToggleFullSpeedAsync());
            _tray.ToggleReapplyRequested += () => Dispatcher.Invoke(() =>
            {
                ChkReapply.IsChecked = !_settings.ReapplyOn;
            });
            _tray.ExitRequested += () => Dispatcher.Invoke(() =>
            {
                PrepareForShutdown();
                Close();
                Application.Current.Shutdown();
            });
        }

        private async Task HandleTrayModeAsync(SmartFanMode mode)
        {
            if (mode == SmartFanMode.Custom)
            {
                await ApplyCurveAsync(CurveEditor.Levels, _settings.ActiveProfileName, silent: true);
            }
            else
            {
                await SetBiosModeAsync(mode, silent: true);
            }
        }

        private void ApplySettingsToUi()
        {
            _isUpdatingUi = true;
            try
            {
                TxtRefreshSec.Text = _settings.RefreshSec.ToString("0.0", CultureInfo.InvariantCulture);
                TxtReapplySec.Text = _settings.ReapplySec.ToString(CultureInfo.InvariantCulture);
                ChkReapply.IsChecked = _settings.ReapplyOn;
                ChkMinimizeToTray.IsChecked = _settings.MinimizeToTray;
                ChkCloseToTray.IsChecked = _settings.CloseToTray;
                ChkStartMinimized.IsChecked = _settings.StartMinimized;
                ChkAutoApplyOnLaunch.IsChecked = _settings.AutoApplyOnLaunch;
                TxtConfigLocation.Text = $"Config file: {_config.ConfigPath}";
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void ConfigureTimers()
        {
            _refreshTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.5, _settings.RefreshSec));
            _reapplyTimer.Interval = TimeSpan.FromSeconds(Math.Max(5, _settings.ReapplySec));
        }

        private void ReloadProfilesList(string preferredSelection)
        {
            _isUpdatingUi = true;
            try
            {
                _profiles = ConfigService.GetAllProfiles(_settings, _tableInfo.MaxLevel);
                CmbProfiles.ItemsSource = null;
                CmbProfiles.ItemsSource = _profiles;
                SelectProfileInCombo(preferredSelection);
                _tray.UpdateProfiles(_profiles, _settings.ActiveProfileName);
                UpdateProfileButtonsState();
            }
            finally
            {
                _isUpdatingUi = false;
            }
        }

        private void SelectProfileInCombo(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                CmbProfiles.SelectedIndex = -1;
                UpdateProfileButtonsState();
                return;
            }

            FanProfile match = _profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            CmbProfiles.SelectedItem = match;
            UpdateProfileButtonsState();
        }

        private void UpdateProfileButtonsState()
        {
            FanProfile selected = CmbProfiles.SelectedItem as FanProfile;
            bool isCustomSelected = selected != null && !selected.IsBuiltIn;
            BtnSaveProfile.IsEnabled = isCustomSelected;
            BtnDeleteProfile.IsEnabled = isCustomSelected;
        }

        private void UpdateWmiStatusBanner(bool ok, string error)
        {
            _wmiConnected = ok;
            if (ok)
            {
                WmiStatusDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                TxtWmiStatus.Text = _tableInfo != null && _tableInfo.IsFallback
                    ? "WMI Connected (generic RPM table fallback)"
                    : "Lenovo WMI Connected";
                WmiAlertBanner.Visibility = Visibility.Collapsed;
            }
            else
            {
                WmiStatusDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                TxtWmiStatus.Text = "Lenovo WMI Unavailable";
                TxtWmiAlert.Text = string.IsNullOrWhiteSpace(error)
                    ? "Could not connect to Lenovo BIOS WMI interface (root\\WMI). Make sure you are running as Administrator on a supported Legion device."
                    : $"Could not connect to Lenovo BIOS WMI interface: {error}";
                WmiAlertBanner.Visibility = Visibility.Visible;
            }
        }

        private async Task RefreshTelemetryAsync()
        {
            if (!_wmiConnected)
            {
                _tray.UpdateStatus(_lastStatus, _settings.ReapplyOn, _settings.ActiveProfileName);
                return;
            }

            FanStatus status = await _wmi.GetStatusAsync();
            _lastStatus = status;
            if (!string.IsNullOrEmpty(status.Error))
            {
                UpdateWmiStatusBanner(false, status.Error);
                _tray.UpdateStatus(status, _settings.ReapplyOn, _settings.ActiveProfileName);
                return;
            }

            UpdateTelemetryUi(status);
            _tray.UpdateStatus(status, _settings.ReapplyOn, _settings.ActiveProfileName);
        }

        private void UpdateTelemetryUi(FanStatus status)
        {
            TxtCpuTemp.Text = status.CpuTemp.HasValue ? $"{status.CpuTemp} °C" : "-- °C";
            TxtCpuTemp.Foreground = GetTempBrush(status.CpuTemp, 82, 93);
            TxtFan1Rpm.Text = status.Fan1Rpm.HasValue ? $"{status.Fan1Rpm} rpm" : "-- rpm";

            TxtGpuTemp.Text = status.GpuTemp.HasValue ? $"{status.GpuTemp} °C" : "-- °C";
            TxtGpuTemp.Foreground = GetTempBrush(status.GpuTemp, 78, 87);
            TxtFan2Rpm.Text = status.Fan2Rpm.HasValue ? $"{status.Fan2Rpm} rpm" : "-- rpm";

            TxtMode.Text = LenovoWmiService.FormatModeName(status.Mode, status.RawMode);
            UpdateModeVisuals(status.Mode);

            bool full = status.FullSpeed == true;
            MaxFanBadge.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
            BtnFullSpeed.IsChecked = full;

            CurveEditor.SetLiveTemps(status.CpuTemp, status.GpuTemp);

            if (status.CpuTemp.HasValue || status.GpuTemp.HasValue || status.Fan1Rpm.HasValue || status.Fan2Rpm.HasValue)
            {
                _samples.Add(new TelemetrySample
                {
                    Timestamp = status.Timestamp,
                    CpuTemp = status.CpuTemp,
                    GpuTemp = status.GpuTemp,
                    Fan1Rpm = status.Fan1Rpm,
                    Fan2Rpm = status.Fan2Rpm
                });
                if (_samples.Count > MaxTelemetrySamples)
                {
                    _samples.RemoveAt(0);
                }

                UpdateMonitorStats();
            }

            UpdateCurveSyncIndicator();
        }

        private void UpdateMonitorStats()
        {
            int maxRpmHint = _tableInfo?.CpuRpm != null && _tableInfo.CpuRpm.Length > 0
                ? _tableInfo.CpuRpm.Max()
                : 5000;
            TelemetryChart.SetSamples(_samples, maxRpmHint);

            var cpuTemps = _samples.Where(s => s.CpuTemp.HasValue).Select(s => s.CpuTemp.Value).ToList();
            var gpuTemps = _samples.Where(s => s.GpuTemp.HasValue).Select(s => s.GpuTemp.Value).ToList();
            var fan1s = _samples.Where(s => s.Fan1Rpm.HasValue).Select(s => s.Fan1Rpm.Value).ToList();
            var fan2s = _samples.Where(s => s.Fan2Rpm.HasValue).Select(s => s.Fan2Rpm.Value).ToList();

            TxtMonCpuStats.Text = cpuTemps.Count > 0 ? $"{cpuTemps.Min()}° / {cpuTemps.Max()} °C" : "-- / -- °C";
            TxtMonGpuStats.Text = gpuTemps.Count > 0 ? $"{gpuTemps.Min()}° / {gpuTemps.Max()} °C" : "-- / -- °C";
            TxtMonFan1Stats.Text = fan1s.Count > 0 ? $"{fan1s.Max()} RPM" : "-- RPM";
            TxtMonFan2Stats.Text = fan2s.Count > 0 ? $"{fan2s.Max()} RPM" : "-- RPM";
        }

        private void UpdateModeVisuals(SmartFanMode activeMode)
        {
            switch (activeMode)
            {
                case SmartFanMode.Custom:
                    ModePillBorder.Background = new SolidColorBrush(Color.FromRgb(59, 36, 102));
                    TxtMode.Foreground = new SolidColorBrush(Color.FromRgb(221, 214, 254));
                    break;
                case SmartFanMode.Quiet:
                    ModePillBorder.Background = new SolidColorBrush(Color.FromRgb(22, 54, 77));
                    TxtMode.Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253));
                    break;
                case SmartFanMode.Balanced:
                    ModePillBorder.Background = new SolidColorBrush(Color.FromRgb(20, 59, 49));
                    TxtMode.Foreground = new SolidColorBrush(Color.FromRgb(110, 231, 183));
                    break;
                case SmartFanMode.Performance:
                    ModePillBorder.Background = new SolidColorBrush(Color.FromRgb(79, 34, 34));
                    TxtMode.Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165));
                    break;
                default:
                    ModePillBorder.Background = (Brush)FindResource("BgElevatedBrush");
                    TxtMode.Foreground = (Brush)FindResource("TextPrimaryBrush");
                    break;
            }

            SetModeButtonHighlight(BtnModeQuiet, activeMode == SmartFanMode.Quiet);
            SetModeButtonHighlight(BtnModeBalanced, activeMode == SmartFanMode.Balanced);
            SetModeButtonHighlight(BtnModePerformance, activeMode == SmartFanMode.Performance);
        }

        private void SetModeButtonHighlight(Button btn, bool active)
        {
            btn.BorderBrush = active
                ? new SolidColorBrush(Color.FromRgb(139, 92, 246))
                : (Brush)FindResource("BorderBrush");
        }

        private static Brush GetTempBrush(int? temp, int warnAt, int hotAt)
        {
            if (!temp.HasValue) return (Brush)Application.Current.FindResource("TextPrimaryBrush");
            if (temp.Value >= hotAt) return new SolidColorBrush(Color.FromRgb(248, 113, 113));
            if (temp.Value >= warnAt) return new SolidColorBrush(Color.FromRgb(251, 191, 36));
            return (Brush)Application.Current.FindResource("TextPrimaryBrush");
        }

        private void UpdateCurveSyncIndicator()
        {
            if (_lastAppliedTime.HasValue)
            {
                TxtAppliedTime.Text = _lastAppliedTime.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            }
            else
            {
                TxtAppliedTime.Text = "Not applied";
            }

            if (_appliedCurve == null)
            {
                TxtCurveSyncState.Text = "Click Apply to activate";
                TxtCurveSyncState.Foreground = (Brush)FindResource("TextMutedBrush");
            }
            else if (_appliedCurve.SequenceEqual(CurveEditor.Levels))
            {
                TxtCurveSyncState.Text = "Active curve synced";
                TxtCurveSyncState.Foreground = new SolidColorBrush(Color.FromRgb(110, 231, 183));
            }
            else
            {
                TxtCurveSyncState.Text = "Unapplied changes";
                TxtCurveSyncState.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            }
        }

        private void OnCurveEdited(int[] levels)
        {
            UpdateCurveSyncIndicator();
        }

        private async Task ApplyCurveAsync(int[] levels, string profileName, bool silent)
        {
            if (_isBusyApplying) return;
            if (!_wmiConnected)
            {
                if (!silent) ShowMessage("Lenovo WMI is not connected. Open Diagnostics for details.", MessageBoxImage.Warning);
                return;
            }

            _isBusyApplying = true;
            BtnApplyCurve.IsEnabled = false;
            try
            {
                int[] fixedLevels = LenovoWmiService.FixCurve(levels, _tableInfo.MaxLevel);
                await _wmi.SetFanCurveAsync(fixedLevels, _tableInfo.MaxLevel);

                _appliedCurve = fixedLevels;
                _lastAppliedTime = DateTime.Now;
                _settings.ActiveCurve = (int[])fixedLevels.Clone();
                if (!string.IsNullOrWhiteSpace(profileName))
                {
                    _settings.ActiveProfileName = profileName;
                }
                _config.Save(_settings);

                _tray.UpdateProfiles(_profiles, _settings.ActiveProfileName);
                UpdateCurveSyncIndicator();
                ShowFeedback("Fan curve applied");
                await RefreshTelemetryAsync();
            }
            catch (Exception ex)
            {
                if (!silent) ShowMessage($"Failed to apply fan curve:\n\n{ex.Message}", MessageBoxImage.Error);
                else ShowFeedback("Apply failed: " + ex.Message);
            }
            finally
            {
                BtnApplyCurve.IsEnabled = true;
                _isBusyApplying = false;
            }
        }

        private async Task RunReapplyTickAsync()
        {
            if (!_settings.ReapplyOn || !_wmiConnected || _isBusyApplying) return;
            int[] curve = _appliedCurve ?? _settings.ActiveCurve;
            if (curve == null || curve.Length == 0) return;

            await ApplyCurveAsync(curve, _settings.ActiveProfileName, silent: true);
        }

        private async Task SetBiosModeAsync(SmartFanMode mode, bool silent)
        {
            if (!_wmiConnected)
            {
                if (!silent) ShowMessage("Lenovo WMI is not connected.", MessageBoxImage.Warning);
                return;
            }

            try
            {
                // Disable auto re-apply so watchdog doesn't immediately revert the BIOS mode back to Custom
                if (_settings.ReapplyOn)
                {
                    _settings.ReapplyOn = false;
                    _config.Save(_settings);
                    ApplySettingsToUi();
                }

                await _wmi.SetSmartFanModeAsync(mode);
                ShowFeedback($"Switched to {mode} mode");
                await RefreshTelemetryAsync();
            }
            catch (Exception ex)
            {
                if (!silent) ShowMessage($"Failed to switch Smart Fan Mode:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }

        private async Task ToggleFullSpeedAsync()
        {
            if (!_wmiConnected)
            {
                BtnFullSpeed.IsChecked = false;
                ShowMessage("Lenovo WMI is not connected.", MessageBoxImage.Warning);
                return;
            }

            try
            {
                bool active = await _wmi.ToggleFullSpeedAsync();
                ShowFeedback(active ? "Max Fans Override ON" : "Max Fans Override OFF");
                await RefreshTelemetryAsync();
            }
            catch (Exception ex)
            {
                ShowMessage($"Failed to toggle Max Fans:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }

        private void ShowFeedback(string text)
        {
            TxtActionFeedback.Text = text;
            _feedbackClearTimer.Stop();
            _feedbackClearTimer.Start();
        }

        private void ShowMessage(string text, MessageBoxImage icon)
        {
            MessageBox.Show(this, text, "Legion Fan Control", MessageBoxButton.OK, icon);
        }

        // ---------------- Navigation ----------------

        private void NavTab_Checked(object sender, RoutedEventArgs e)
        {
            if (PanelCurve == null) return;
            PanelCurve.Visibility = NavCurve.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelMonitor.Visibility = NavMonitor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelDiagnostics.Visibility = NavDiagnostics.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            if (NavDiagnostics.IsChecked == true && _lastDiagnosticReport == null)
            {
                _ = RefreshDiagnosticsAsync();
            }
        }

        private void BtnMinimizeToTray_Click(object sender, RoutedEventArgs e)
        {
            Hide();
        }

        private async void BtnRetryWmi_Click(object sender, RoutedEventArgs e)
        {
            var probe = await _wmi.ProbeConnectionAsync();
            if (probe.Ok)
            {
                _tableInfo = await _wmi.GetFanTableInfoAsync();
                CurveEditor.SetTableInfo(_tableInfo);
            }
            UpdateWmiStatusBanner(probe.Ok, probe.Error);
            await RefreshTelemetryAsync();
            if (probe.Ok) ShowFeedback("WMI reconnected");
        }

        private void BtnOpenDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            NavDiagnostics.IsChecked = true;
        }

        // ---------------- Curve & Profile Actions ----------------

        private void CmbProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingUi) return;
            FanProfile selected = CmbProfiles.SelectedItem as FanProfile;
            UpdateProfileButtonsState();
            if (selected == null) return;

            CurveEditor.SetLevels(selected.Levels);
            _settings.ActiveProfileName = selected.Name;
            _settings.ActiveCurve = (int[])CurveEditor.Levels.Clone();
            _config.Save(_settings);
            _tray.UpdateProfiles(_profiles, _settings.ActiveProfileName);
            UpdateCurveSyncIndicator();
            ShowFeedback($"Loaded profile \"{selected.Name}\"");
        }

        private void BtnPreset_Click(object sender, RoutedEventArgs e)
        {
            string name = (sender as FrameworkElement)?.Tag as string;
            if (string.IsNullOrEmpty(name)) return;

            FanProfile preset = _profiles.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (preset == null) return;

            SelectProfileInCombo(preset.Name);
        }

        private void BtnSaveProfile_Click(object sender, RoutedEventArgs e)
        {
            FanProfile selected = CmbProfiles.SelectedItem as FanProfile;
            if (selected == null || selected.IsBuiltIn)
            {
                BtnSaveAsProfile_Click(sender, e);
                return;
            }

            try
            {
                _config.SaveCustomProfile(_settings, selected.Name, CurveEditor.Levels, _tableInfo.MaxLevel);
                ReloadProfilesList(selected.Name);
                ShowFeedback($"Saved \"{selected.Name}\"");
            }
            catch (Exception ex)
            {
                ShowMessage(ex.Message, MessageBoxImage.Error);
            }
        }

        private void BtnSaveAsProfile_Click(object sender, RoutedEventArgs e)
        {
            FanProfile current = CmbProfiles.SelectedItem as FanProfile;
            string suggestion = current != null && !current.IsBuiltIn ? current.Name : "Custom Curve";
            ProfileNameDialog dlg = new ProfileNameDialog(suggestion) { Owner = this };
            if (dlg.ShowDialog() != true) return;

            try
            {
                _config.SaveCustomProfile(_settings, dlg.ProfileName, CurveEditor.Levels, _tableInfo.MaxLevel);
                ReloadProfilesList(dlg.ProfileName);
                ShowFeedback($"Saved profile \"{dlg.ProfileName}\"");
            }
            catch (Exception ex)
            {
                ShowMessage(ex.Message, MessageBoxImage.Error);
            }
        }

        private void BtnDeleteProfile_Click(object sender, RoutedEventArgs e)
        {
            FanProfile selected = CmbProfiles.SelectedItem as FanProfile;
            if (selected == null || selected.IsBuiltIn) return;

            MessageBoxResult confirm = MessageBox.Show(
                this,
                $"Delete custom profile \"{selected.Name}\"?",
                "Confirm Delete",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            if (_config.DeleteCustomProfile(_settings, selected.Name))
            {
                ReloadProfilesList(null);
                ShowFeedback($"Deleted \"{selected.Name}\"");
            }
        }

        private async void BtnReadBios_Click(object sender, RoutedEventArgs e)
        {
            if (!_wmiConnected)
            {
                ShowMessage("Lenovo WMI is not connected.", MessageBoxImage.Warning);
                return;
            }

            try
            {
                int[] biosCurve = await _wmi.ReadCurrentCurveAsync(_tableInfo.MaxLevel);
                if (biosCurve == null)
                {
                    ShowMessage("Could not read a valid curve from BIOS (Fan_Get_Table returned empty).", MessageBoxImage.Information);
                    return;
                }

                _isUpdatingUi = true;
                CmbProfiles.SelectedIndex = -1;
                _isUpdatingUi = false;
                UpdateProfileButtonsState();

                CurveEditor.SetLevels(biosCurve);
                UpdateCurveSyncIndicator();
                ShowFeedback("Loaded current BIOS fan table");
            }
            catch (Exception ex)
            {
                ShowMessage($"Failed to read BIOS table:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }

        private async void BtnApplyCurve_Click(object sender, RoutedEventArgs e)
        {
            string activeName = (CmbProfiles.SelectedItem as FanProfile)?.Name ?? _settings.ActiveProfileName;
            await ApplyCurveAsync(CurveEditor.Levels, activeName, silent: false);
        }

        private async void BtnMode_Click(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string;
            if (Enum.TryParse(tag, out SmartFanMode mode))
            {
                await SetBiosModeAsync(mode, silent: false);
            }
        }

        private async void BtnFullSpeed_Click(object sender, RoutedEventArgs e)
        {
            await ToggleFullSpeedAsync();
        }

        private void BtnImport_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog
            {
                Filter = "JSON curve files (*.json)|*.json|All files (*.*)|*.*",
                Title = "Import Fan Curve JSON"
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                int[] imported = ConfigService.ImportCurveJson(dlg.FileName, _tableInfo.MaxLevel);
                _isUpdatingUi = true;
                CmbProfiles.SelectedIndex = -1;
                _isUpdatingUi = false;
                UpdateProfileButtonsState();

                CurveEditor.SetLevels(imported);
                _settings.ActiveCurve = (int[])imported.Clone();
                _settings.ActiveProfileName = "Imported";
                _config.Save(_settings);
                UpdateCurveSyncIndicator();
                ShowFeedback("Imported fan curve");
            }
            catch (Exception ex)
            {
                ShowMessage($"Import failed:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }

        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            SaveFileDialog dlg = new SaveFileDialog
            {
                Filter = "JSON curve files (*.json)|*.json",
                FileName = "curve.json",
                Title = "Export Fan Curve JSON"
            };
            if (dlg.ShowDialog(this) != true) return;

            try
            {
                ConfigService.ExportCurveJson(dlg.FileName, CurveEditor.Levels, _tableInfo.MaxLevel);
                ShowFeedback("Exported curve.json");
            }
            catch (Exception ex)
            {
                ShowMessage($"Export failed:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }

        // ---------------- Monitor Actions ----------------

        private void BtnClearHistory_Click(object sender, RoutedEventArgs e)
        {
            _samples.Clear();
            UpdateMonitorStats();
        }

        // ---------------- Settings & Startup ----------------

        private void CommitRefreshSec(double value)
        {
            double clamped = Math.Round(Math.Max(0.5, Math.Min(60.0, value)), 1);
            _settings.RefreshSec = clamped;
            TxtRefreshSec.Text = clamped.ToString("0.0", CultureInfo.InvariantCulture);
            ConfigureTimers();
            _config.Save(_settings);
        }

        private void CommitReapplySec(int value)
        {
            int clamped = Math.Max(5, Math.Min(3600, value));
            _settings.ReapplySec = clamped;
            TxtReapplySec.Text = clamped.ToString(CultureInfo.InvariantCulture);
            ConfigureTimers();
            _config.Save(_settings);
        }

        private void BtnRefreshMinus_Click(object sender, RoutedEventArgs e) => CommitRefreshSec(_settings.RefreshSec - 0.5);
        private void BtnRefreshPlus_Click(object sender, RoutedEventArgs e) => CommitRefreshSec(_settings.RefreshSec + 0.5);
        private void BtnReapplyMinus_Click(object sender, RoutedEventArgs e) => CommitReapplySec(_settings.ReapplySec - 5);
        private void BtnReapplyPlus_Click(object sender, RoutedEventArgs e) => CommitReapplySec(_settings.ReapplySec + 5);

        private void TxtRefreshSec_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi) return;
            if (double.TryParse(TxtRefreshSec.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
            {
                CommitRefreshSec(val);
            }
            else
            {
                TxtRefreshSec.Text = _settings.RefreshSec.ToString("0.0", CultureInfo.InvariantCulture);
            }
        }

        private void TxtReapplySec_LostFocus(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi) return;
            if (int.TryParse(TxtReapplySec.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
            {
                CommitReapplySec(val);
            }
            else
            {
                TxtReapplySec.Text = _settings.ReapplySec.ToString(CultureInfo.InvariantCulture);
            }
        }

        private void SettingsTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                Keyboard.ClearFocus();
            }
        }

        private void SettingsCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (_isUpdatingUi || _settings == null) return;
            _settings.ReapplyOn = ChkReapply.IsChecked == true;
            _settings.MinimizeToTray = ChkMinimizeToTray.IsChecked == true;
            _settings.CloseToTray = ChkCloseToTray.IsChecked == true;
            _settings.StartMinimized = ChkStartMinimized.IsChecked == true;
            _settings.AutoApplyOnLaunch = ChkAutoApplyOnLaunch.IsChecked == true;
            _config.Save(_settings);
            _tray.UpdateStatus(_lastStatus, _settings.ReapplyOn, _settings.ActiveProfileName);
        }

        private void RefreshStartupTaskStatus()
        {
            try
            {
                bool enabled = _startup.IsEnabled();
                if (enabled)
                {
                    StartupBadge.Background = new SolidColorBrush(Color.FromRgb(20, 59, 49));
                    TxtStartupStatus.Text = "Enabled (Task Scheduler)";
                    TxtStartupStatus.Foreground = new SolidColorBrush(Color.FromRgb(110, 231, 183));
                    BtnToggleStartup.Content = "Disable Start with Windows";
                }
                else
                {
                    StartupBadge.Background = (Brush)FindResource("BgElevatedBrush");
                    TxtStartupStatus.Text = "Disabled";
                    TxtStartupStatus.Foreground = (Brush)FindResource("TextSecondaryBrush");
                    BtnToggleStartup.Content = "Enable Start with Windows";
                }
            }
            catch (Exception ex)
            {
                TxtStartupStatus.Text = "Error: " + ex.Message;
            }
        }

        private void BtnToggleStartup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_startup.IsEnabled())
                {
                    _startup.Disable();
                    ShowFeedback("Windows startup task removed");
                }
                else
                {
                    _startup.Enable();
                    ShowFeedback("Windows startup task enabled");
                }
                RefreshStartupTaskStatus();
            }
            catch (Exception ex)
            {
                ShowMessage($"Failed to update Windows startup task:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }

        private void BtnOpenAppFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(_config.ConfigPath);
                if (string.IsNullOrEmpty(dir) || !System.IO.Directory.Exists(dir))
                {
                    dir = AppDomain.CurrentDomain.BaseDirectory;
                }
                Process.Start("explorer.exe", dir);
            }
            catch (Exception ex)
            {
                ShowMessage(ex.Message, MessageBoxImage.Error);
            }
        }

        // ---------------- Diagnostics ----------------

        private async void BtnRunDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            await RefreshDiagnosticsAsync();
        }

        private async Task RefreshDiagnosticsAsync()
        {
            BtnRunDiagnostics.IsEnabled = false;
            TxtDiagSummary.Text = "Running Lenovo WMI diagnostic probes...";
            try
            {
                _lastDiagnosticReport = await _wmi.RunDiagnosticsAsync();
                TxtDiagSummary.Text =
                    $"Model: {_lastDiagnosticReport.MachineModel}   |   BIOS: {_lastDiagnosticReport.BiosVersion}   |   " +
                    $"Admin: {(_lastDiagnosticReport.IsAdmin ? "Yes" : "No")}   |   " +
                    $"WMI: {(_lastDiagnosticReport.WmiAvailable ? "Connected" : "Unavailable")}";

                DiagEntriesList.ItemsSource = _lastDiagnosticReport.Entries;

                if (_lastDiagnosticReport.TableRows != null && _lastDiagnosticReport.TableRows.Count > 0)
                {
                    StringBuilder sb = new StringBuilder();
                    foreach (FanTableRow row in _lastDiagnosticReport.TableRows)
                    {
                        sb.AppendLine($"Fan={row.FanId}  Sensor={row.SensorId}  Min={row.MinSpeed}  Max={row.MaxSpeed}");
                        sb.AppendLine($"  RPM Steps:  [{string.Join(", ", row.RpmSteps)}]");
                        sb.AppendLine($"  Temp Steps: [{string.Join(", ", row.TempThresholds)}]");
                    }
                    TxtDiagTableRows.Text = sb.ToString().TrimEnd();
                }
                else
                {
                    TxtDiagTableRows.Text = "No LENOVO_FAN_TABLE_DATA rows returned.";
                }
            }
            finally
            {
                BtnRunDiagnostics.IsEnabled = true;
            }
        }

        private void BtnCopyDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            if (_lastDiagnosticReport == null)
            {
                ShowMessage("Run diagnostics first.", MessageBoxImage.Information);
                return;
            }

            try
            {
                Clipboard.SetText(LenovoWmiService.FormatDiagnosticReportText(_lastDiagnosticReport));
                ShowFeedback("Diagnostic report copied");
            }
            catch (Exception ex)
            {
                ShowMessage($"Failed to copy to clipboard:\n\n{ex.Message}", MessageBoxImage.Error);
            }
        }
    }
}
