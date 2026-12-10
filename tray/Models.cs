namespace Hotspot.Tray;

/// <summary>One process row from a top-N list.</summary>
internal sealed class ProcessRow
{
    public int Pid { get; init; }
    public string Name { get; init; } = "";
    /// <summary>Share of total CPU capacity across all logical processors.</summary>
    public double Cpu { get; init; }
    public double HardFaults { get; init; }
    public double IoBytes { get; init; }
    public long PrivateBytes { get; init; }
    /// <summary>Private pages currently in physical RAM, or -1 when not measured.</summary>
    public long PrivateWorkingSetBytes { get; init; } = -1;
    /// <summary>Process creation time, used with the PID to identify the exact process instance.</summary>
    public long Created { get; init; }
    /// <summary>Share of the system's busiest GPU engine, the one in the sample's GPU load (GPU list only).</summary>
    public double Gpu { get; init; }
}

/// <summary>Per-driver DPC/ISR time over the last second.</summary>
internal sealed class DriverRow
{
    public string Name { get; init; } = "";
    public double DpcMs { get; init; }
    public double IsrMs { get; init; }
    public double MaxMs { get; init; }
    public long Count { get; init; }
}

/// <summary>A ranked suspected cause.</summary>
internal sealed class FindingRow
{
    public string Category { get; init; } = "";
    public string Culprit { get; init; } = "";
    public string Detail { get; init; } = "";
    public string Severity { get; init; } = "";
    /// <summary>The blamed process instance's ID, or 0 when the culprit is not one specific process.</summary>
    public int Pid { get; init; }
    /// <summary>The blamed instance's creation time as a FILETIME; with <see cref="Pid"/> it rules out a reused PID.</summary>
    public long Created { get; init; }
    /// <summary>Share of measured process I/O counters for a storage finding; -1 when unavailable.</summary>
    public double ProcessIoSharePercent { get; init; } = -1;

    /// <summary>True when <see cref="Culprit"/> names a process (rather than a driver or "system").</summary>
    public bool BlamesProcess => Category is "cpu" or "memory" or "disk" or "gpu" or "hung-window";
}

/// <summary>Deep-capture (WPR) status.</summary>
internal sealed class CaptureInfo
{
    public string Mode { get; init; } = "";
    public string State { get; init; } = "";
    public string LastFile { get; init; } = "";
}

/// <summary>
/// One line from the service. <see cref="Type"/> is "sample", "incident", or "cleared" (all incidents were deleted); fields not used by
/// that type keep their defaults. A single shape keeps parsing to one call.
/// </summary>
internal sealed class ServiceMessage
{
    public string Type { get; init; } = "";
    public string Health { get; init; } = "";
    public bool Stall { get; init; }
    public string Summary { get; init; } = "";
    public List<FindingRow> Findings { get; init; } = [];

    // sample
    public long Time { get; init; }
    public double Cpu { get; init; }
    public double Dpc { get; init; }
    public double Isr { get; init; }
    public double MaxCoreInterrupt { get; init; }
    /// <summary>CPU speed as a percentage of base clock (above 100 is turbo); -1 when not measured, including older timelines.</summary>
    public double CpuPerformance { get; init; } = -1;
    /// <summary>Busiest logical CPU, unavailable until a usable interval exists.</summary>
    public double MaxCoreCpu { get; init; } = -1;
    /// <summary>Windows' guaranteed performance as % of nominal, not actual speed or proof of heat.</summary>
    public double CpuPerformanceLimit { get; init; } = -1;
    /// <summary>Raw Windows limit flags; meanings are not inferred. -1 means unavailable.</summary>
    public double CpuLimitFlags { get; init; } = -1;
    /// <summary>Instantaneous count of ready threads waiting, excluding running threads.</summary>
    public double ProcessorQueue { get; init; } = -1;
    public int LogicalProcessors { get; init; }
    /// <summary>System-wide switches from one running thread to another per second.</summary>
    public double ContextSwitchesPerSec { get; init; } = -1;
    /// <summary>Hybrid CPUs only: average use of performance cores; -1 when not hybrid or not measured.</summary>
    public double PerformanceCoreBusy { get; init; } = -1;
    /// <summary>Hybrid CPUs only: average use of efficiency cores; -1 when not hybrid or not measured.</summary>
    public double EfficiencyCoreBusy { get; init; } = -1;
    /// <summary>Windows effective power mode id, e.g. "balanced"; empty when unknown, including older timelines.</summary>
    public string PowerMode { get; init; } = "";
    /// <summary>Busiest GPU engine's load; -1 when not measured, including older timelines.</summary>
    public double Gpu { get; init; } = -1;
    public string GpuEngine { get; init; } = "";
    /// <summary>Dedicated memory use, physical capacity and engine use of the GPU closest to capacity.</summary>
    public double GpuMemoryUsedMb { get; init; } = -1;
    public double GpuMemoryCapacityMb { get; init; } = -1;
    public double GpuMemoryEngineBusy { get; init; } = -1;
    public double MemoryLoad { get; init; }
    public double AvailableMb { get; init; }
    /// <summary>Total physical RAM, or zero when not measured.</summary>
    public double TotalMemoryMb { get; init; }
    /// <summary>RAM held by Windows and drivers that cannot be moved to disk.</summary>
    public double NonpagedPoolMb { get; init; } = -1;
    /// <summary>Changed memory Windows must write to disk before reusing it.</summary>
    public double ModifiedPagesMb { get; init; } = -1;
    public double Commit { get; init; }
    public double HardFaults { get; init; } = -1;
    /// <summary>Pages read to resolve hard faults, including mapped-file reads, not only pagefile.</summary>
    public double PagesInput { get; init; } = -1;
    /// <summary>Pages written to free physical memory, or -1 when unavailable.</summary>
    public double PagesOutput { get; init; } = -1;
    public double DiskLatencyMs { get; init; }
    /// <summary>System-wide average completion time of disk writes, or -1 when unavailable.</summary>
    public double DiskWriteLatencyMs { get; init; } = -1;
    /// <summary>Windows volume and its space and latency readings. Older or unavailable readings are -1.</summary>
    public string WindowsDrive { get; init; } = "";
    public double WindowsDriveFreeMb { get; init; } = -1;
    public double WindowsDriveFreePercent { get; init; } = -1;
    public double WindowsDriveLatencyMs { get; init; } = -1;
    public double DiskQueue { get; init; }
    public double RtLateMs { get; init; }
    public double NormalLateMs { get; init; }
    public bool DriverTrace { get; init; }
    public List<ProcessRow> TopCpu { get; init; } = [];
    public List<ProcessRow> TopHardFaults { get; init; } = [];
    public List<ProcessRow> TopIo { get; init; } = [];
    public List<ProcessRow> TopMemory { get; init; } = [];
    public List<ProcessRow> TopGpu { get; init; } = [];
    public List<DriverRow> Drivers { get; init; } = [];
    public CaptureInfo Capture { get; init; } = new();

    // incident
    public long Start { get; init; }
    public long End { get; init; }
    public bool Marked { get; init; }
    public string Freeze { get; init; } = "";
    public string Timeline { get; init; } = "";
    public double PeakRtLateMs { get; init; }
    public double PeakNormalLateMs { get; init; }

    internal (long Start, long End, bool Marked, string Freeze) IncidentKey => (Start, End, Marked, Freeze);
}
