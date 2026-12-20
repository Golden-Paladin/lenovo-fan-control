using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using LegionFanControlSetup.Services;

namespace LegionFanControlSetup
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            string exeName = Path.GetFileName(Assembly.GetExecutingAssembly().Location);
            bool isUninstall = string.Equals(exeName, "Uninstall.exe", StringComparison.OrdinalIgnoreCase) ||
                               (e.Args != null && e.Args.Any(a =>
                                   string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase)));

            bool isQuiet = e.Args != null && e.Args.Any(a =>
                string.Equals(a, "--quiet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/quiet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase));

            if (isUninstall && isQuiet)
            {
                try
                {
                    InstallerService svc = new InstallerService();
                    string dir = InstallerService.GetExistingInstallLocation();
                    bool needsSelfDelete = svc.Uninstall(dir, false);
                    if (needsSelfDelete)
                    {
                        InstallerService.ScheduleSelfDelete(dir);
                    }
                    Shutdown(0);
                }
                catch
                {
                    Shutdown(1);
                }
                return;
            }

            MainWindow window = new MainWindow(isUninstall);
            MainWindow = window;
            window.Show();
        }
    }
}
