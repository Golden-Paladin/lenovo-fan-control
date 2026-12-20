using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace LegionFanControl.Services
{
    public sealed class StartupTaskService
    {
        public const string TaskName = "LegionFanControlAutoStart";

        public static string GetExecutablePath()
        {
            return Assembly.GetExecutingAssembly().Location;
        }

        public bool IsEnabled()
        {
            var res = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return res.ExitCode == 0;
        }

        public string GetTaskDetails()
        {
            var res = RunSchtasks($"/Query /TN \"{TaskName}\" /V /FO LIST");
            if (res.ExitCode != 0)
            {
                return "Not scheduled in Windows Task Scheduler.";
            }
            return res.Output.Trim();
        }

        public void Enable(string executablePath = null)
        {
            string exe = executablePath ?? GetExecutablePath();
            string workDir = Path.GetDirectoryName(exe) ?? AppDomain.CurrentDomain.BaseDirectory;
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
      <Command>{SecurityElement.Escape(exe)}</Command>
      <Arguments>--startup</Arguments>
      <WorkingDirectory>{SecurityElement.Escape(workDir)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

            string tempXml = Path.Combine(Path.GetTempPath(), $"legion_task_{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(tempXml, xml, Encoding.Unicode);
                var res = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXml}\" /F");
                if (res.ExitCode != 0)
                {
                    throw new InvalidOperationException($"Failed to create startup scheduled task (exit {res.ExitCode}): {res.Output}".Trim());
                }
            }
            finally
            {
                try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
            }
        }

        public void Disable()
        {
            if (!IsEnabled()) return;
            var res = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            if (res.ExitCode != 0)
            {
                throw new InvalidOperationException($"Failed to remove startup scheduled task (exit {res.ExitCode}): {res.Output}".Trim());
            }
        }

        private static (int ExitCode, string Output) RunSchtasks(string arguments)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using (Process proc = Process.Start(psi))
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(10000);
                string combined = string.Join(Environment.NewLine, new[] { stdout?.Trim(), stderr?.Trim() }).Trim();
                return (proc.ExitCode, combined);
            }
        }
    }
}
