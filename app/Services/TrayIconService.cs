using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using LegionFanControl.Models;

namespace LegionFanControl.Services
{
    public sealed class TrayIconService : IDisposable
    {
        private readonly NotifyIcon _notifyIcon;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _modeMenu;
        private readonly ToolStripMenuItem _profilesMenu;
        private readonly ToolStripMenuItem _fullSpeedItem;
        private readonly ToolStripMenuItem _reapplyItem;
        private readonly Dictionary<SmartFanMode, ToolStripMenuItem> _modeItems = new Dictionary<SmartFanMode, ToolStripMenuItem>();

        public event Action OpenRequested;
        public event Action<SmartFanMode> ModeRequested;
        public event Action<FanProfile> ApplyProfileRequested;
        public event Action ToggleFullSpeedRequested;
        public event Action ToggleReapplyRequested;
        public event Action ExitRequested;

        public TrayIconService()
        {
            _menu = new ContextMenuStrip
            {
                Renderer = new DarkMenuRenderer(),
                ShowImageMargin = false
            };

            ToolStripMenuItem header = new ToolStripMenuItem("Legion Fan Control")
            {
                Enabled = false,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
            _statusItem = new ToolStripMenuItem("Initializing telemetry...")
            {
                Enabled = false
            };

            ToolStripMenuItem openItem = new ToolStripMenuItem("Open Dashboard");
            openItem.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            openItem.Click += (s, e) => OpenRequested?.Invoke();

            _modeMenu = new ToolStripMenuItem("Smart Fan Mode");
            AddModeItem("Quiet", SmartFanMode.Quiet);
            AddModeItem("Balanced", SmartFanMode.Balanced);
            AddModeItem("Performance", SmartFanMode.Performance);
            AddModeItem("Custom (Active Curve)", SmartFanMode.Custom);

            _profilesMenu = new ToolStripMenuItem("Apply Profile");

            _fullSpeedItem = new ToolStripMenuItem("Max Fans Override") { CheckOnClick = false };
            _fullSpeedItem.Click += (s, e) => ToggleFullSpeedRequested?.Invoke();

            _reapplyItem = new ToolStripMenuItem("Auto Re-apply Watchdog") { CheckOnClick = false };
            _reapplyItem.Click += (s, e) => ToggleReapplyRequested?.Invoke();

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += (s, e) => ExitRequested?.Invoke();

            _menu.Items.Add(header);
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(openItem);
            _menu.Items.Add(_modeMenu);
            _menu.Items.Add(_profilesMenu);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_fullSpeedItem);
            _menu.Items.Add(_reapplyItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon
            {
                Icon = LoadAppIcon(),
                Text = "Legion Fan Control",
                Visible = true,
                ContextMenuStrip = _menu
            };
            _notifyIcon.DoubleClick += (s, e) => OpenRequested?.Invoke();
        }

        public void UpdateStatus(FanStatus status, bool reapplyEnabled, string activeProfileName)
        {
            if (status == null) return;

            string cpu = status.CpuTemp.HasValue ? $"{status.CpuTemp}°C" : "--";
            string gpu = status.GpuTemp.HasValue ? $"{status.GpuTemp}°C" : "--";
            string f1 = status.Fan1Rpm.HasValue ? $"{status.Fan1Rpm}" : "--";
            string f2 = status.Fan2Rpm.HasValue ? $"{status.Fan2Rpm}" : "--";
            string mode = LenovoWmiService.FormatModeName(status.Mode, status.RawMode);

            _statusItem.Text = $"CPU {cpu} ({f1} rpm) | GPU {gpu} ({f2} rpm)";
            string tooltip = $"Legion Fan | CPU {cpu} GPU {gpu} | {mode}";
            if (tooltip.Length > 63)
            {
                tooltip = tooltip.Substring(0, 63);
            }
            _notifyIcon.Text = tooltip;

            foreach (var kv in _modeItems)
            {
                kv.Value.Checked = status.Mode == kv.Key;
            }

            _fullSpeedItem.Checked = status.FullSpeed == true;
            _reapplyItem.Checked = reapplyEnabled;
            _profilesMenu.Text = string.IsNullOrWhiteSpace(activeProfileName)
                ? "Apply Profile"
                : $"Apply Profile ({activeProfileName})";
        }

        public void UpdateProfiles(IReadOnlyList<FanProfile> profiles, string activeProfileName)
        {
            _profilesMenu.DropDownItems.Clear();
            if (profiles == null) return;

            foreach (FanProfile profile in profiles)
            {
                FanProfile captured = profile;
                ToolStripMenuItem item = new ToolStripMenuItem(profile.Name)
                {
                    Checked = string.Equals(profile.Name, activeProfileName, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (s, e) => ApplyProfileRequested?.Invoke(captured);
                _profilesMenu.DropDownItems.Add(item);
            }
        }

        public void ShowBalloon(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
        {
            _notifyIcon.ShowBalloonTip(2500, title, message, icon);
        }

        private void AddModeItem(string label, SmartFanMode mode)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(label);
            item.Click += (s, e) => ModeRequested?.Invoke(mode);
            _modeItems[mode] = item;
            _modeMenu.DropDownItems.Add(item);
        }

        private static Icon LoadAppIcon()
        {
            try
            {
                var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/fan.ico"));
                if (streamInfo?.Stream != null)
                {
                    using (Stream stream = streamInfo.Stream)
                    {
                        return new Icon(stream);
                    }
                }
            }
            catch
            {
                // Fallback to executable icon
            }

            try
            {
                return Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location) ?? SystemIcons.Application;
            }
            catch
            {
                return SystemIcons.Application;
            }
        }

        public void Dispose()
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
        }

        private sealed class DarkColorTable : ProfessionalColorTable
        {
            private static readonly Color Bg = Color.FromArgb(24, 28, 38);
            private static readonly Color BgHover = Color.FromArgb(46, 52, 74);
            private static readonly Color Border = Color.FromArgb(52, 60, 82);

            public override Color ToolStripDropDownBackground => Bg;
            public override Color ImageMarginGradientBegin => Bg;
            public override Color ImageMarginGradientMiddle => Bg;
            public override Color ImageMarginGradientEnd => Bg;
            public override Color MenuBorder => Border;
            public override Color MenuItemBorder => BgHover;
            public override Color MenuItemSelected => BgHover;
            public override Color MenuItemSelectedGradientBegin => BgHover;
            public override Color MenuItemSelectedGradientEnd => BgHover;
            public override Color SeparatorDark => Border;
            public override Color SeparatorLight => Border;
            public override Color CheckBackground => Color.FromArgb(124, 58, 237);
            public override Color CheckSelectedBackground => Color.FromArgb(139, 92, 246);
        }

        private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer() : base(new DarkColorTable()) { }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Enabled ? Color.FromArgb(238, 242, 250) : Color.FromArgb(148, 163, 184);
                base.OnRenderItemText(e);
            }

            protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
            {
                e.ArrowColor = Color.FromArgb(203, 213, 225);
                base.OnRenderArrow(e);
            }
        }
    }
}
