using System;
using System.Windows;
using LegionFanControl.Services;

namespace LegionFanControl.Windows
{
    public partial class ProfileNameDialog : Window
    {
        public string ProfileName { get; private set; }

        public ProfileNameDialog(string initialName)
        {
            InitializeComponent();
            TxtProfileName.Text = string.IsNullOrWhiteSpace(initialName) ? "My Custom Curve" : initialName;
            Loaded += (s, e) =>
            {
                TxtProfileName.Focus();
                TxtProfileName.SelectAll();
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            WindowThemeHelper.ApplyDarkTitleBar(this);
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            string trimmed = (TxtProfileName.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                LblError.Text = "Profile name cannot be empty.";
                return;
            }
            if (ConfigService.IsBuiltInProfileName(trimmed))
            {
                LblError.Text = $"\"{trimmed}\" is reserved for a built-in preset.";
                return;
            }

            ProfileName = trimmed;
            DialogResult = true;
        }
    }
}
