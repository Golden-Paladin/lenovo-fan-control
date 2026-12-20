using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LegionFanControl.Models;

namespace LegionFanControl.Services
{
    public sealed class LenovoWmiService : IDisposable
    {
        public const int PointCount = 10;
        private const string WmiNamespace = @"\\.\root\WMI";
        private const string Cimv2Namespace = @"\\.\root\CIMV2";

        private readonly SemaphoreSlim _wmiLock = new SemaphoreSlim(1, 1);
        private ManagementScope _scope;
        private readonly Dictionary<string, ManagementObject> _instanceCache = new Dictionary<string, ManagementObject>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        public static bool IsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        public static int[] FixCurve(int[] rawLevels, int maxLevel)
        {
            int clampedMax = Math.Max(2, maxLevel);
            int[] result = new int[PointCount];

            if (rawLevels == null || rawLevels.Length == 0)
            {
                for (int i = 0; i < PointCount; i++)
                {
                    result[i] = Math.Max(1, Math.Min(clampedMax, (int)Math.Round(1.0 + i * (clampedMax - 1.0) / (PointCount - 1))));
                }
                result[PointCount - 1] = clampedMax;
                return result;
            }

            for (int i = 0; i < PointCount; i++)
            {
                int val = i < rawLevels.Length ? rawLevels[i] : rawLevels[rawLevels.Length - 1];
                result[i] = Math.Max(1, Math.Min(clampedMax, val));
            }

            for (int i = 1; i < PointCount; i++)
            {
                if (result[i] < result[i - 1])
                {
                    result[i] = result[i - 1];
                }
            }

            result[PointCount - 1] = clampedMax;
            return result;
        }

        public static byte[] ConvertToFanTableBytes(int[] levels)
        {
            byte[] bytes = new byte[64];
            bytes[0] = 1; // FSTM = 1, FSID = 0, FSTL = 0

            for (int i = 0; i < PointCount; i++)
            {
                int level = (levels != null && i < levels.Length) ? levels[i] : 1;
                ushort value = (ushort)Math.Max(0, Math.Min(ushort.MaxValue, level));
                bytes[6 + 2 * i] = (byte)(value & 0xFF);
                bytes[7 + 2 * i] = (byte)((value >> 8) & 0xFF);
            }

            return bytes;
        }

        public static SmartFanMode MapSmartFanMode(int? rawMode)
        {
            if (!rawMode.HasValue) return SmartFanMode.Unknown;
            switch (rawMode.Value)
            {
                case 1: return SmartFanMode.Quiet;
                case 2: return SmartFanMode.Balanced;
                case 3: return SmartFanMode.Performance;
                case 255: return SmartFanMode.Custom;
                default: return SmartFanMode.Unknown;
            }
        }

        public static string FormatModeName(SmartFanMode mode, int? rawMode)
        {
            switch (mode)
            {
                case SmartFanMode.Quiet: return "Quiet";
                case SmartFanMode.Balanced: return "Balanced";
                case SmartFanMode.Performance: return "Performance";
                case SmartFanMode.Custom: return "Custom";
                default: return rawMode.HasValue ? $"Unknown ({rawMode.Value})" : "Unavailable";
            }
        }

        public static List<FanProfile> GetBuiltInPresets(int maxLevel)
        {
            int max = Math.Max(2, maxLevel);
            return new List<FanProfile>
            {
                new FanProfile
                {
                    Name = "Silent",
                    Levels = FixCurve(new[] { 1, 1, 1, 2, 3, 4, 5, 7, 9, max }, max),
                    IsBuiltIn = true
                },
                new FanProfile
                {
                    Name = "Default",
                    Levels = FixCurve(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, max }, max),
                    IsBuiltIn = true
                },
                new FanProfile
                {
                    Name = "Aggressive",
                    Levels = FixCurve(new[] { 2, 3, 4, 6, 7, 8, 9, max, max, max }, max),
                    IsBuiltIn = true
                }
            };
        }

        public async Task<(bool Ok, string Error)> ProbeConnectionAsync()
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ResetCache();
                EnsureScopeConnected();
                GetInstance("LENOVO_FAN_METHOD");
                GetInstance("LENOVO_GAMEZONE_DATA");
                return (true, null);
            }
            catch (Exception ex)
            {
                ResetCache();
                return (false, ex.Message);
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task<FanTableInfo> GetFanTableInfoAsync()
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                return GetFanTableInfoCore();
            }
            catch
            {
                return BuildFallbackFanTableInfo();
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task<FanStatus> GetStatusAsync()
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureScopeConnected();
                int? rawMode = TryGet(() => GetGameZoneInt("GetSmartFanMode"));
                return new FanStatus
                {
                    CpuTemp = FirstNonZero(() => GetSensorTemp(3), () => GetGameZoneInt("GetCPUTemp")),
                    GpuTemp = FirstNonZero(() => GetSensorTemp(4), () => GetGameZoneInt("GetGPUTemp")),
                    Fan1Rpm = TryGet(() => GetFanRpm(0)),
                    Fan2Rpm = TryGet(() => GetFanRpm(1)),
                    RawMode = rawMode,
                    Mode = MapSmartFanMode(rawMode),
                    FullSpeed = TryGetBool(() => GetFullSpeed()),
                    Timestamp = DateTime.Now
                };
            }
            catch (Exception ex)
            {
                ResetCache();
                return new FanStatus
                {
                    Timestamp = DateTime.Now,
                    Error = ex.Message
                };
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task<int[]> ReadCurrentCurveAsync(int maxLevel)
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureScopeConnected();
                int[][] pairs =
                {
                    new[] { 0, 3 },
                    new[] { 0, 0 },
                    new[] { 1, 4 }
                };

                foreach (int[] pair in pairs)
                {
                    try
                    {
                        using (ManagementBaseObject outParams = InvokeMethod("LENOVO_FAN_METHOD", "Fan_Get_Table", p =>
                        {
                            p["FanID"] = (byte)pair[0];
                            p["SensorID"] = (byte)pair[1];
                        }))
                        {
                            byte[] b = outParams?["FanTable"] as byte[];
                            if (b != null && b.Length >= 26)
                            {
                                int[] levels = new int[PointCount];
                                int maxFound = 0;
                                int sum = 0;
                                for (int i = 0; i < PointCount; i++)
                                {
                                    int v = b[6 + 2 * i] + 256 * b[7 + 2 * i];
                                    levels[i] = v;
                                    if (v > maxFound) maxFound = v;
                                    sum += v;
                                }

                                if (maxFound <= maxLevel && sum > 0)
                                {
                                    return levels;
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Try next (FanID, SensorID) pair
                    }
                }

                return null;
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task SetFanCurveAsync(int[] levels, int maxLevel)
        {
            int[] fixedLevels = FixCurve(levels, maxLevel);
            byte[] tableBytes = ConvertToFanTableBytes(fixedLevels);

            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureScopeConnected();
                int currentMode = GetGameZoneInt("GetSmartFanMode");
                if (currentMode != (int)SmartFanMode.Custom)
                {
                    using (InvokeMethod("LENOVO_GAMEZONE_DATA", "SetSmartFanMode", p =>
                    {
                        p["Data"] = (uint)SmartFanMode.Custom;
                    })) { }

                    await Task.Delay(500).ConfigureAwait(false);
                }

                using (InvokeMethod("LENOVO_FAN_METHOD", "Fan_Set_FullSpeed", p =>
                {
                    p["Status"] = false;
                })) { }

                using (InvokeMethod("LENOVO_FAN_METHOD", "Fan_Set_Table", p =>
                {
                    p["FanTable"] = tableBytes;
                })) { }
            }
            catch
            {
                ResetCache();
                throw;
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task SetSmartFanModeAsync(SmartFanMode mode)
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureScopeConnected();
                using (InvokeMethod("LENOVO_GAMEZONE_DATA", "SetSmartFanMode", p =>
                {
                    p["Data"] = (uint)mode;
                })) { }
            }
            catch
            {
                ResetCache();
                throw;
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task<bool> ToggleFullSpeedAsync()
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureScopeConnected();
                bool current = GetFullSpeed();
                bool next = !current;
                using (InvokeMethod("LENOVO_FAN_METHOD", "Fan_Set_FullSpeed", p =>
                {
                    p["Status"] = next;
                })) { }
                return next;
            }
            catch
            {
                ResetCache();
                throw;
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task SetFullSpeedAsync(bool enabled)
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                EnsureScopeConnected();
                using (InvokeMethod("LENOVO_FAN_METHOD", "Fan_Set_FullSpeed", p =>
                {
                    p["Status"] = enabled;
                })) { }
            }
            catch
            {
                ResetCache();
                throw;
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public async Task<DiagnosticReport> RunDiagnosticsAsync()
        {
            await _wmiLock.WaitAsync().ConfigureAwait(false);
            try
            {
                DiagnosticReport report = new DiagnosticReport
                {
                    GeneratedAt = DateTime.Now,
                    IsAdmin = IsAdministrator()
                };

                ReadMachineMetadata(report);

                try
                {
                    ResetCache();
                    EnsureScopeConnected();
                    GetInstance("LENOVO_GAMEZONE_DATA");
                    GetInstance("LENOVO_FAN_METHOD");
                    report.WmiAvailable = true;
                }
                catch (Exception ex)
                {
                    report.WmiAvailable = false;
                    report.WmiError = ex.Message;
                }

                AddDiag(report, "Administrator Privileges", () => report.IsAdmin ? "Yes (Elevated)" : "No (Standard user)");
                AddDiag(report, "LENOVO_GAMEZONE_DATA", () => { GetInstance("LENOVO_GAMEZONE_DATA"); return "Connected"; });
                AddDiag(report, "LENOVO_FAN_METHOD", () => { GetInstance("LENOVO_FAN_METHOD"); return "Connected"; });
                AddDiag(report, "GZ.GetCPUTemp", () => GetGameZoneInt("GetCPUTemp").ToString());
                AddDiag(report, "GZ.GetGPUTemp", () => GetGameZoneInt("GetGPUTemp").ToString());
                AddDiag(report, "GZ.GetFan1Speed", () => GetGameZoneInt("GetFan1Speed").ToString());
                AddDiag(report, "GZ.GetFan2Speed", () => GetGameZoneInt("GetFan2Speed").ToString());
                AddDiag(report, "GZ.GetSmartFanMode", () =>
                {
                    int m = GetGameZoneInt("GetSmartFanMode");
                    return $"{m} ({FormatModeName(MapSmartFanMode(m), m)})";
                });
                AddDiag(report, "Fan_Get_FullSpeed", () => GetFullSpeed().ToString());

                for (byte id = 0; id <= 4; id++)
                {
                    byte captured = id;
                    AddDiag(report, $"SensorTemp({captured})", () => $"{GetSensorTemp(captured)} °C");
                }

                for (byte id = 0; id <= 4; id++)
                {
                    byte captured = id;
                    AddDiag(report, $"FanRpm({captured})", () => $"{GetFanRpm(captured)} RPM");
                }

                try
                {
                    FanTableInfo info = GetFanTableInfoCore();
                    report.TableRows = info.RawRows;
                }
                catch (Exception ex)
                {
                    report.Entries.Add(new DiagnosticEntry
                    {
                        Name = "LENOVO_FAN_TABLE_DATA",
                        Value = "FAILED: " + ex.Message,
                        IsSuccess = false
                    });
                }

                for (byte f = 0; f <= 1; f++)
                {
                    for (byte s = 0; s <= 4; s++)
                    {
                        byte fanId = f;
                        byte sensorId = s;
                        AddDiag(report, $"Fan_Get_Table({fanId},{sensorId})", () =>
                        {
                            using (ManagementBaseObject r = InvokeMethod("LENOVO_FAN_METHOD", "Fan_Get_Table", p =>
                            {
                                p["FanID"] = fanId;
                                p["SensorID"] = sensorId;
                            }))
                            {
                                byte[] table = r?["FanTable"] as byte[];
                                if (table == null)
                                {
                                    object size = r?["FanTableSize"];
                                    return $"empty (size={size ?? "null"})";
                                }

                                string hexPreview = string.Join(",", table.Take(26).Select(b => b.ToString()));
                                int[] decoded = new int[PointCount];
                                for (int i = 0; i < PointCount && (6 + 2 * i + 1) < table.Length; i++)
                                {
                                    decoded[i] = table[6 + 2 * i] + 256 * table[7 + 2 * i];
                                }
                                return $"levels=[{string.Join(",", decoded)}]  raw=[{hexPreview}]";
                            }
                        });
                    }
                }

                return report;
            }
            finally
            {
                _wmiLock.Release();
            }
        }

        public static string FormatDiagnosticReportText(DiagnosticReport report)
        {
            if (report == null) return string.Empty;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"Legion Fan Control Diagnostic Report ({report.GeneratedAt:yyyy-MM-dd HH:mm:ss})");
            sb.AppendLine($"Machine: {report.MachineModel}");
            sb.AppendLine($"BIOS:    {report.BiosVersion}");
            sb.AppendLine($"Admin:   {report.IsAdmin}");
            sb.AppendLine($"WMI:     {(report.WmiAvailable ? "Connected" : "Unavailable - " + report.WmiError)}");
            sb.AppendLine();

            foreach (DiagnosticEntry entry in report.Entries)
            {
                sb.AppendLine($"{entry.Name,-24} {entry.Value}");
            }

            if (report.TableRows != null && report.TableRows.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("LENOVO_FAN_TABLE_DATA:");
                foreach (FanTableRow row in report.TableRows)
                {
                    sb.AppendLine($"  fan={row.FanId} sensor={row.SensorId} min={row.MinSpeed} max={row.MaxSpeed} rpm=[{string.Join(",", row.RpmSteps)}] temps=[{string.Join(",", row.TempThresholds)}]");
                }
            }

            return sb.ToString();
        }

        private FanTableInfo GetFanTableInfoCore()
        {
            EnsureScopeConnected();
            List<FanTableRow> rows = new List<FanTableRow>();

            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(_scope, new ObjectQuery("SELECT * FROM LENOVO_FAN_TABLE_DATA")))
            using (ManagementObjectCollection collection = searcher.Get())
            {
                foreach (ManagementObject obj in collection)
                {
                    using (obj)
                    {
                        FanTableRow row = new FanTableRow
                        {
                            FanId = SafeConvertInt(obj["Fan_Id"]),
                            SensorId = SafeConvertInt(obj["Sensor_ID"]),
                            RpmSteps = ConvertToIntArray(obj["FanTable_Data"]),
                            TempThresholds = ConvertToIntArray(obj["SensorTable_Data"]),
                            MinSpeed = TryNullableInt(obj["CurrentFanMinSpeed"]),
                            MaxSpeed = TryNullableInt(obj["CurrentFanMaxSpeed"])
                        };
                        rows.Add(row);
                    }
                }
            }

            FanTableRow cpu = rows.FirstOrDefault(r => r.FanId == 0 && r.SensorId == 3)
                           ?? rows.FirstOrDefault(r => r.FanId == 0);
            FanTableRow gpu = rows.FirstOrDefault(r => r.FanId == 1 && r.SensorId == 4)
                           ?? rows.FirstOrDefault(r => r.FanId == 1);

            if (cpu == null || cpu.RpmSteps == null || cpu.RpmSteps.Length < 2)
            {
                FanTableInfo fallback = BuildFallbackFanTableInfo();
                fallback.RawRows = rows;
                return fallback;
            }

            return new FanTableInfo
            {
                CpuRpm = cpu.RpmSteps,
                GpuRpm = gpu?.RpmSteps != null && gpu.RpmSteps.Length >= 2 ? gpu.RpmSteps : cpu.RpmSteps,
                CpuTemps = cpu.TempThresholds ?? Array.Empty<int>(),
                GpuTemps = gpu?.TempThresholds ?? Array.Empty<int>(),
                IsFallback = false,
                RawRows = rows
            };
        }

        private static FanTableInfo BuildFallbackFanTableInfo()
        {
            int[] fallbackRpm = Enumerable.Range(0, PointCount).Select(i => i * 500).ToArray();
            return new FanTableInfo
            {
                CpuRpm = fallbackRpm,
                GpuRpm = (int[])fallbackRpm.Clone(),
                CpuTemps = Array.Empty<int>(),
                GpuTemps = Array.Empty<int>(),
                IsFallback = true
            };
        }

        private static void ReadMachineMetadata(DiagnosticReport report)
        {
            try
            {
                ManagementScope cimv2 = new ManagementScope(Cimv2Namespace);
                cimv2.Connect();

                using (ManagementObjectSearcher s = new ManagementObjectSearcher(cimv2, new ObjectQuery("SELECT Manufacturer, Model FROM Win32_ComputerSystem")))
                using (ManagementObjectCollection c = s.Get())
                {
                    foreach (ManagementObject o in c)
                    {
                        using (o)
                        {
                            report.MachineModel = $"{o["Manufacturer"]} {o["Model"]}".Trim();
                            break;
                        }
                    }
                }

                using (ManagementObjectSearcher s = new ManagementObjectSearcher(cimv2, new ObjectQuery("SELECT SMBIOSBIOSVersion FROM Win32_BIOS")))
                using (ManagementObjectCollection c = s.Get())
                {
                    foreach (ManagementObject o in c)
                    {
                        using (o)
                        {
                            report.BiosVersion = Convert.ToString(o["SMBIOSBIOSVersion"]) ?? "Unknown";
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Non-critical diagnostic metadata
            }
        }

        private static void AddDiag(DiagnosticReport report, string name, Func<string> probe)
        {
            try
            {
                string val = probe();
                report.Entries.Add(new DiagnosticEntry { Name = name, Value = val, IsSuccess = true });
            }
            catch (Exception ex)
            {
                report.Entries.Add(new DiagnosticEntry { Name = name, Value = "FAILED: " + ex.Message, IsSuccess = false });
            }
        }

        private void EnsureScopeConnected()
        {
            if (_scope == null)
            {
                _scope = new ManagementScope(WmiNamespace);
            }
            if (!_scope.IsConnected)
            {
                _scope.Connect();
            }
        }

        private ManagementObject GetInstance(string className)
        {
            if (_instanceCache.TryGetValue(className, out ManagementObject cached))
            {
                return cached;
            }

            EnsureScopeConnected();
            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(_scope, new ObjectQuery("SELECT * FROM " + className)))
            using (ManagementObjectCollection results = searcher.Get())
            {
                foreach (ManagementObject obj in results)
                {
                    _instanceCache[className] = obj;
                    return obj;
                }
            }

            throw new InvalidOperationException($"No WMI instance found for {className} in {WmiNamespace}.");
        }

        private ManagementBaseObject InvokeMethod(string className, string methodName, Action<ManagementBaseObject> configureParams = null)
        {
            ManagementObject instance = GetInstance(className);
            ManagementBaseObject inParams = null;
            if (configureParams != null)
            {
                inParams = instance.GetMethodParameters(methodName);
                configureParams(inParams);
            }

            try
            {
                return instance.InvokeMethod(methodName, inParams, null);
            }
            finally
            {
                inParams?.Dispose();
            }
        }

        private int GetGameZoneInt(string methodName)
        {
            using (ManagementBaseObject outParams = InvokeMethod("LENOVO_GAMEZONE_DATA", methodName))
            {
                return SafeConvertInt(outParams?["Data"]);
            }
        }

        private int GetSensorTemp(byte sensorId)
        {
            using (ManagementBaseObject outParams = InvokeMethod("LENOVO_FAN_METHOD", "Fan_GetCurrentSensorTemperature", p =>
            {
                p["SensorID"] = sensorId;
            }))
            {
                return SafeConvertInt(outParams?["CurrentSensorTemperature"]);
            }
        }

        private int GetFanRpm(byte fanId)
        {
            using (ManagementBaseObject outParams = InvokeMethod("LENOVO_FAN_METHOD", "Fan_GetCurrentFanSpeed", p =>
            {
                p["FanID"] = fanId;
            }))
            {
                return SafeConvertInt(outParams?["CurrentFanSpeed"]);
            }
        }

        private bool GetFullSpeed()
        {
            using (ManagementBaseObject outParams = InvokeMethod("LENOVO_FAN_METHOD", "Fan_Get_FullSpeed"))
            {
                return outParams?["Status"] != null && Convert.ToBoolean(outParams["Status"]);
            }
        }

        private static int? FirstNonZero(params Func<int>[] getters)
        {
            foreach (Func<int> getter in getters)
            {
                int? val = TryGet(getter);
                if (val.HasValue && val.Value != 0)
                {
                    return val.Value;
                }
            }
            return null;
        }

        private static int? TryGet(Func<int> getter)
        {
            try { return getter(); } catch { return null; }
        }

        private static bool? TryGetBool(Func<bool> getter)
        {
            try { return getter(); } catch { return null; }
        }

        private static int SafeConvertInt(object value)
        {
            return value == null ? 0 : Convert.ToInt32(value);
        }

        private static int? TryNullableInt(object value)
        {
            return value == null ? (int?)null : Convert.ToInt32(value);
        }

        private static int[] ConvertToIntArray(object value)
        {
            if (value == null) return Array.Empty<int>();
            if (value is IEnumerable enumerable && !(value is string))
            {
                List<int> list = new List<int>();
                foreach (object item in enumerable)
                {
                    list.Add(Convert.ToInt32(item));
                }
                return list.ToArray();
            }
            return Array.Empty<int>();
        }

        private void ResetCache()
        {
            foreach (ManagementObject obj in _instanceCache.Values)
            {
                try { obj.Dispose(); } catch { }
            }
            _instanceCache.Clear();
            _scope = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResetCache();
            _wmiLock.Dispose();
        }
    }
}
