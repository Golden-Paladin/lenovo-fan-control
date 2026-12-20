using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LegionFanControl.Models
{
    public enum SmartFanMode
    {
        Unknown = 0,
        Quiet = 1,
        Balanced = 2,
        Performance = 3,
        Custom = 255
    }

    public sealed class FanStatus
    {
        public int? CpuTemp { get; set; }
        public int? GpuTemp { get; set; }
        public int? Fan1Rpm { get; set; }
        public int? Fan2Rpm { get; set; }
        public SmartFanMode Mode { get; set; }
        public int? RawMode { get; set; }
        public bool? FullSpeed { get; set; }
        public DateTime Timestamp { get; set; }
        public string Error { get; set; }
    }

    public sealed class FanTableRow
    {
        public int FanId { get; set; }
        public int SensorId { get; set; }
        public int[] RpmSteps { get; set; } = Array.Empty<int>();
        public int[] TempThresholds { get; set; } = Array.Empty<int>();
        public int? MinSpeed { get; set; }
        public int? MaxSpeed { get; set; }
    }

    public sealed class FanTableInfo
    {
        public int[] CpuRpm { get; set; } = Array.Empty<int>();
        public int[] GpuRpm { get; set; } = Array.Empty<int>();
        public int[] CpuTemps { get; set; } = Array.Empty<int>();
        public int[] GpuTemps { get; set; } = Array.Empty<int>();
        public bool IsFallback { get; set; }
        public List<FanTableRow> RawRows { get; set; } = new List<FanTableRow>();

        public int MaxLevel => Math.Max(2, CpuRpm != null ? CpuRpm.Length : 10);
    }

    [DataContract]
    public sealed class FanProfile
    {
        [DataMember]
        public string Name { get; set; } = string.Empty;

        [DataMember]
        public int[] Levels { get; set; } = Array.Empty<int>();

        [IgnoreDataMember]
        public bool IsBuiltIn { get; set; }
    }

    [DataContract]
    public sealed class AppSettings
    {
        [DataMember]
        public double RefreshSec { get; set; } = 1.5;

        [DataMember]
        public bool ReapplyOn { get; set; }

        [DataMember]
        public int ReapplySec { get; set; } = 60;

        [DataMember]
        public bool MinimizeToTray { get; set; } = true;

        [DataMember]
        public bool CloseToTray { get; set; } = true;

        [DataMember]
        public bool StartMinimized { get; set; }

        [DataMember]
        public bool AutoApplyOnLaunch { get; set; }

        [DataMember]
        public string ActiveProfileName { get; set; } = "Default";

        [DataMember]
        public int[] ActiveCurve { get; set; } = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

        [DataMember]
        public List<FanProfile> CustomProfiles { get; set; } = new List<FanProfile>();
    }

    public sealed class TelemetrySample
    {
        public DateTime Timestamp { get; set; }
        public int? CpuTemp { get; set; }
        public int? GpuTemp { get; set; }
        public int? Fan1Rpm { get; set; }
        public int? Fan2Rpm { get; set; }
    }

    public sealed class DiagnosticEntry
    {
        public string Name { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public bool IsSuccess { get; set; }
    }

    public sealed class DiagnosticReport
    {
        public DateTime GeneratedAt { get; set; }
        public bool IsAdmin { get; set; }
        public string MachineModel { get; set; } = "Unknown";
        public string BiosVersion { get; set; } = "Unknown";
        public bool WmiAvailable { get; set; }
        public string WmiError { get; set; }
        public List<DiagnosticEntry> Entries { get; set; } = new List<DiagnosticEntry>();
        public List<FanTableRow> TableRows { get; set; } = new List<FanTableRow>();
    }
}
