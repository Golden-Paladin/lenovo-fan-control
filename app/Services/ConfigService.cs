using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml;
using LegionFanControl.Models;

namespace LegionFanControl.Services
{
    public sealed class ConfigService
    {
        private readonly string _configPath;
        private readonly string _legacyCurvePath;
        private readonly string _legacySettingsPath;

        public ConfigService(string baseDirOverride = null)
        {
            string baseDir = string.IsNullOrWhiteSpace(baseDirOverride)
                ? AppDomain.CurrentDomain.BaseDirectory
                : baseDirOverride;

            string dataDir = string.IsNullOrWhiteSpace(baseDirOverride) && IsInstalledUnderProgramFiles(baseDir)
                ? GetInstalledDataDirectory()
                : baseDir;

            _configPath = Path.Combine(dataDir, "config.json");

            string parentDir = Directory.GetParent(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
            _legacyCurvePath = parentDir != null ? Path.Combine(parentDir, "curve.json") : null;
            _legacySettingsPath = parentDir != null ? Path.Combine(parentDir, "settings.json") : null;
        }

        public static string GetInstalledDataDirectory()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LegionFanControl");
        }

        public static bool IsInstalledUnderProgramFiles(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            string fullBase = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return (!string.IsNullOrEmpty(pf64) && fullBase.StartsWith(pf64.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(pf86) && fullBase.StartsWith(pf86.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }

        public string ConfigPath => _configPath;

        public AppSettings Load(int maxLevel)
        {
            AppSettings settings = null;
            if (File.Exists(_configPath))
            {
                try
                {
                    using (FileStream fs = File.OpenRead(_configPath))
                    {
                        DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(AppSettings));
                        settings = serializer.ReadObject(fs) as AppSettings;
                    }
                }
                catch
                {
                    settings = null;
                }
            }

            bool migrated = false;
            if (settings == null)
            {
                settings = new AppSettings();
                migrated = TryImportLegacyFiles(settings, maxLevel);
            }

            NormalizeSettings(settings, maxLevel);
            if (migrated || !File.Exists(_configPath))
            {
                Save(settings);
            }

            return settings;
        }

        public void Save(AppSettings settings)
        {
            if (settings == null) return;
            string dir = Path.GetDirectoryName(_configPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using (MemoryStream ms = new MemoryStream())
            {
                using (XmlDictionaryWriter writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, true, true, "  "))
                {
                    DataContractJsonSerializer serializer = new DataContractJsonSerializer(typeof(AppSettings));
                    serializer.WriteObject(writer, settings);
                    writer.Flush();
                }

                File.WriteAllBytes(_configPath, ms.ToArray());
            }
        }

        public static List<FanProfile> GetAllProfiles(AppSettings settings, int maxLevel)
        {
            List<FanProfile> result = LenovoWmiService.GetBuiltInPresets(maxLevel);
            if (settings?.CustomProfiles != null)
            {
                foreach (FanProfile profile in settings.CustomProfiles)
                {
                    if (string.IsNullOrWhiteSpace(profile?.Name)) continue;
                    if (result.Any(p => p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase))) continue;

                    result.Add(new FanProfile
                    {
                        Name = profile.Name.Trim(),
                        Levels = LenovoWmiService.FixCurve(profile.Levels, maxLevel),
                        IsBuiltIn = false
                    });
                }
            }
            return result;
        }

        public static bool IsBuiltInProfileName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) &&
                   (name.Equals("Silent", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Aggressive", StringComparison.OrdinalIgnoreCase));
        }

        public void SaveCustomProfile(AppSettings settings, string name, int[] levels, int maxLevel)
        {
            string trimmed = (name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new ArgumentException("Profile name cannot be empty.");
            }
            if (IsBuiltInProfileName(trimmed))
            {
                throw new InvalidOperationException($"\"{trimmed}\" is a built-in preset name. Choose another name.");
            }

            int[] fixedLevels = LenovoWmiService.FixCurve(levels, maxLevel);
            if (settings.CustomProfiles == null)
            {
                settings.CustomProfiles = new List<FanProfile>();
            }

            FanProfile existing = settings.CustomProfiles.FirstOrDefault(p => p.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.Name = trimmed;
                existing.Levels = fixedLevels;
            }
            else
            {
                settings.CustomProfiles.Add(new FanProfile
                {
                    Name = trimmed,
                    Levels = fixedLevels,
                    IsBuiltIn = false
                });
            }

            settings.ActiveProfileName = trimmed;
            settings.ActiveCurve = (int[])fixedLevels.Clone();
            Save(settings);
        }

        public bool DeleteCustomProfile(AppSettings settings, string name)
        {
            if (settings?.CustomProfiles == null || string.IsNullOrWhiteSpace(name) || IsBuiltInProfileName(name))
            {
                return false;
            }

            int removed = settings.CustomProfiles.RemoveAll(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                if (string.Equals(settings.ActiveProfileName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    settings.ActiveProfileName = "Custom";
                }
                Save(settings);
                return true;
            }
            return false;
        }

        public static int[] ImportCurveJson(string path, int maxLevel)
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            int[] raw = serializer.Deserialize<int[]>(json);
            if (raw == null || raw.Length == 0)
            {
                throw new InvalidDataException("The selected file does not contain a valid fan curve array.");
            }
            return LenovoWmiService.FixCurve(raw, maxLevel);
        }

        public static void ExportCurveJson(string path, int[] levels, int maxLevel)
        {
            int[] fixedLevels = LenovoWmiService.FixCurve(levels, maxLevel);
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            File.WriteAllText(path, serializer.Serialize(fixedLevels), Encoding.UTF8);
        }

        private bool TryImportLegacyFiles(AppSettings settings, int maxLevel)
        {
            bool imported = false;

            if (!string.IsNullOrEmpty(_legacyCurvePath) && File.Exists(_legacyCurvePath))
            {
                try
                {
                    settings.ActiveCurve = ImportCurveJson(_legacyCurvePath, maxLevel);
                    settings.ActiveProfileName = "Imported Curve";
                    imported = true;
                }
                catch
                {
                    // Ignore malformed legacy curve
                }
            }

            if (!string.IsNullOrEmpty(_legacySettingsPath) && File.Exists(_legacySettingsPath))
            {
                try
                {
                    string raw = File.ReadAllText(_legacySettingsPath, Encoding.UTF8);
                    JavaScriptSerializer serializer = new JavaScriptSerializer();
                    Dictionary<string, object> dict = serializer.Deserialize<Dictionary<string, object>>(raw);
                    if (dict != null)
                    {
                        if (dict.TryGetValue("RefreshSec", out object r) && r != null)
                        {
                            settings.RefreshSec = Convert.ToDouble(r);
                        }
                        if (dict.TryGetValue("ReapplyOn", out object ro) && ro != null)
                        {
                            settings.ReapplyOn = Convert.ToBoolean(ro);
                        }
                        if (dict.TryGetValue("ReapplySec", out object rs) && rs != null)
                        {
                            settings.ReapplySec = Convert.ToInt32(rs);
                        }
                        imported = true;
                    }
                }
                catch
                {
                    // Ignore malformed legacy settings
                }
            }

            return imported;
        }

        private static void NormalizeSettings(AppSettings settings, int maxLevel)
        {
            settings.RefreshSec = Math.Max(0.5, Math.Min(60.0, settings.RefreshSec <= 0 ? 1.5 : settings.RefreshSec));
            settings.ReapplySec = Math.Max(5, Math.Min(3600, settings.ReapplySec <= 0 ? 60 : settings.ReapplySec));
            settings.ActiveCurve = LenovoWmiService.FixCurve(settings.ActiveCurve, maxLevel);
            if (string.IsNullOrWhiteSpace(settings.ActiveProfileName))
            {
                settings.ActiveProfileName = "Custom";
            }
            if (settings.CustomProfiles == null)
            {
                settings.CustomProfiles = new List<FanProfile>();
            }
            foreach (FanProfile p in settings.CustomProfiles)
            {
                p.Levels = LenovoWmiService.FixCurve(p.Levels, maxLevel);
                p.IsBuiltIn = false;
            }
        }
    }
}
