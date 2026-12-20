using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace LegionFanControlSetup.Services
{
    public sealed class InstallOptions
    {
        public string InstallDirectory { get; set; } = InstallerService.DefaultInstallDirectory;
        public bool CreateStartMenuShortcut { get; set; } = true;
        public bool CreateDesktopShortcut { get; set; } = true;
        public bool EnableStartupTask { get; set; }
        public bool LaunchAfterInstall { get; set; } = true;
    }

    public sealed class InstallerService
    {
        public const string AppName = "Legion Fan Control";
        public const string AppVersion = "1.0.0";
        public const string UninstallRegistryKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LegionFanControl";
        public const string StartupTaskName = "LegionFanControlAutoStart";
        private const string PayloadExeResource = "LegionFanControl.Payload.exe";
        private const string PayloadIconResource = "LegionFanControl.Payload.ico";

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public static string DefaultInstallDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

        public static string ProgramDataDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LegionFanControl");

        public static void ApplyDarkTitleBar(Window window)
        {
            if (window == null) return;
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                int dark = 1;
                DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            }
            catch
            {
                // Ignore on older Windows versions
            }
        }

        public static string GetExistingInstallLocation()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UninstallRegistryKey))
                {
                    string loc = key?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc)) return loc;
                }
            }
            catch
            {
                // Ignore registry read failure
            }
            return DefaultInstallDirectory;
        }

        public static bool IsUnsafeInstallDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string root = Path.GetPathRoot(full).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;

            string[] forbidden =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            foreach (string dir in forbidden)
            {
                if (!string.IsNullOrEmpty(dir) &&
                    string.Equals(full, dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public void Install(InstallOptions options, Action<string, int> progress = null)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            string installDir = Path.GetFullPath(options.InstallDirectory.Trim());
            if (IsUnsafeInstallDirectory(installDir))
            {
                throw new InvalidOperationException("Please choose a dedicated subfolder (for example C:\\Program Files\\Legion Fan Control).");
            }

            progress?.Invoke("Stopping any running instances...", 15);
            StopRunningApp();

            progress?.Invoke("Creating installation directory...", 30);
            Directory.CreateDirectory(installDir);

            string targetExe = Path.Combine(installDir, "LegionFanControl.exe");
            string targetIcon = Path.Combine(installDir, "fan.ico");
            string uninstallExe = Path.Combine(installDir, "Uninstall.exe");

            progress?.Invoke("Extracting application files...", 50);
            long exeBytes = ExtractResourceToFile(PayloadExeResource, targetExe);
            ExtractResourceToFile(PayloadIconResource, targetIcon);

            string currentExe = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(uninstallExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(currentExe, uninstallExe, true);
            }

            progress?.Invoke("Creating shortcuts...", 70);
            string startMenuPath = string.Empty;
            if (options.CreateStartMenuShortcut)
            {
                string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
                startMenuPath = Path.Combine(programsDir, AppName + ".lnk");
                CreateShortcut(startMenuPath, targetExe, installDir, targetIcon, "Lenovo Legion fan curve controller");
            }

            string desktopPath = string.Empty;
            if (options.CreateDesktopShortcut)
            {
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrWhiteSpace(desktopDir))
                {
                    desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                }
                desktopPath = Path.Combine(desktopDir, AppName + ".lnk");
                CreateShortcut(desktopPath, targetExe, installDir, targetIcon, "Lenovo Legion fan curve controller");
            }

            progress?.Invoke("Registering application with Windows...", 85);
            RegisterUninstallEntry(installDir, targetExe, uninstallExe, startMenuPath, desktopPath, exeBytes);

            if (options.EnableStartupTask)
            {
                progress?.Invoke("Configuring Windows logon startup task...", 94);
                RegisterStartupTask(targetExe);
            }

            progress?.Invoke("Installation complete.", 100);
        }

        public bool Uninstall(string installDir, bool removeUserConfig, Action<string, int> progress = null)
        {
            if (string.IsNullOrWhiteSpace(installDir))
            {
                installDir = GetExistingInstallLocation();
            }
            installDir = Path.GetFullPath(installDir.Trim());

            progress?.Invoke("Stopping running application...", 15);
            StopRunningApp();

            progress?.Invoke("Removing scheduled startup task...", 30);
            RemoveStartupTask();

            progress?.Invoke("Removing shortcuts...", 45);
            DeleteShortcutsFromRegistryAndDefaults();

            progress?.Invoke("Removing Windows registry entry...", 65);
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree(UninstallRegistryKey, false);
            }
            catch
            {
                // Ignore if already absent
            }

            progress?.Invoke("Removing installed files...", 80);
            string appExe = Path.Combine(installDir, "LegionFanControl.exe");
            string iconFile = Path.Combine(installDir, "fan.ico");
            if (File.Exists(appExe)) File.Delete(appExe);
            if (File.Exists(iconFile)) File.Delete(iconFile);

            if (removeUserConfig && Directory.Exists(ProgramDataDirectory))
            {
                try { Directory.Delete(ProgramDataDirectory, true); } catch { }
            }

            string currentExe = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            string uninstallExe = Path.GetFullPath(Path.Combine(installDir, "Uninstall.exe"));
            bool needsSelfDelete = File.Exists(uninstallExe) &&
                                   string.Equals(currentExe, uninstallExe, StringComparison.OrdinalIgnoreCase);

            if (!needsSelfDelete && File.Exists(uninstallExe))
            {
                File.Delete(uninstallExe);
                TryDeleteEmptyDirectory(installDir);
            }

            progress?.Invoke("Uninstallation complete.", 100);
            return needsSelfDelete;
        }

        public static void ScheduleSelfDelete(string installDir)
        {
            string uninstallExe = Path.Combine(installDir, "Uninstall.exe");
            string args = $"/c ping 127.0.0.1 -n 2 > nul & del /f /q \"{uninstallExe}\" & rmdir \"{installDir}\"";
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }

        public static void LaunchInstalledApp(string installDir)
        {
            string targetExe = Path.Combine(installDir, "LegionFanControl.exe");
            if (!File.Exists(targetExe)) return;

            Process.Start(new ProcessStartInfo
            {
                FileName = targetExe,
                WorkingDirectory = installDir,
                UseShellExecute = true
            });
        }

        private static long ExtractResourceToFile(string resourceName, string destinationPath)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream stream = asm.GetManifestResourceStream(resourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException($"Embedded installer payload '{resourceName}' was not found.");
                }

                using (FileStream fs = File.Create(destinationPath))
                {
                    stream.CopyTo(fs);
                }
                return stream.Length;
            }
        }

        private static void StopRunningApp()
        {
            foreach (Process proc in Process.GetProcessesByName("LegionFanControl"))
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        proc.WaitForExit(4000);
                    }
                }
                catch
                {
                    // Best effort
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }

        private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description)
        {
            string dir = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            try
            {
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                try
                {
                    Type scType = shortcut.GetType();
                    scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                    scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workingDir });
                    scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconPath + ",0" });
                    scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                    scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                }
                finally
                {
                    if (Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                }
            }
            finally
            {
                if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }

        private static void RegisterUninstallEntry(
            string installDir,
            string targetExe,
            string uninstallExe,
            string startMenuShortcut,
            string desktopShortcut,
            long exeSizeBytes)
        {
            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(UninstallRegistryKey))
            {
                if (key == null)
                {
                    throw new InvalidOperationException("Failed to create Windows Uninstall registry entry.");
                }

                key.SetValue("DisplayName", AppName);
                key.SetValue("DisplayVersion", AppVersion);
                key.SetValue("Publisher", AppName);
                key.SetValue("DisplayIcon", targetExe + ",0");
                key.SetValue("InstallLocation", installDir);
                key.SetValue("UninstallString", $"\"{uninstallExe}\" --uninstall");
                key.SetValue("QuietUninstallString", $"\"{uninstallExe}\" --uninstall --quiet");
                key.SetValue("EstimatedSize", Math.Max(1, (int)(exeSizeBytes / 1024)), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                key.SetValue("StartMenuShortcut", startMenuShortcut ?? string.Empty);
                key.SetValue("DesktopShortcut", desktopShortcut ?? string.Empty);
            }
        }

        private static void DeleteShortcutsFromRegistryAndDefaults()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UninstallRegistryKey))
                {
                    if (key != null)
                    {
                        TryDeleteFile(key.GetValue("StartMenuShortcut") as string);
                        TryDeleteFile(key.GetValue("DesktopShortcut") as string);
                    }
                }
            }
            catch
            {
                // Ignore
            }

            TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), AppName + ".lnk"));
            TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppName + ".lnk"));
            TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), AppName + ".lnk"));
        }

        private static void RegisterStartupTask(string exePath)
        {
            string workDir = Path.GetDirectoryName(exePath) ?? DefaultInstallDirectory;
            string currentUser = WindowsIdentity.GetCurrent().Name;

            string xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Automatically starts Legion Fan Control in the tray with Administrator privileges and applies your saved fan curve.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{SecurityElement.Escape(currentUser)}</UserId>
      <Delay>PT3S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{SecurityElement.Escape(currentUser)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{SecurityElement.Escape(exePath)}</Command>
      <Arguments>--startup</Arguments>
      <WorkingDirectory>{SecurityElement.Escape(workDir)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

            string tempXml = Path.Combine(Path.GetTempPath(), $"legion_task_{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(tempXml, xml, Encoding.Unicode);
                RunSchtasks($"/Create /TN \"{StartupTaskName}\" /XML \"{tempXml}\" /F");
            }
            finally
            {
                TryDeleteFile(tempXml);
            }
        }

        private static void RemoveStartupTask()
        {
            RunSchtasks($"/Delete /TN \"{StartupTaskName}\" /F");
        }

        private static void RunSchtasks(string arguments)
        {
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }))
                {
                    p?.WaitForExit(8000);
                }
            }
            catch
            {
                // Ignore if task doesn't exist
            }
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Ignore
            }
        }

        private static void TryDeleteEmptyDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch
            {
                // Ignore
            }
        }
    }
}
