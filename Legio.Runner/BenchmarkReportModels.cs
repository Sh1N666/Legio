namespace Legio.Runner;

internal sealed class BenchmarkReportRoot
{
    public RunMetadataReport RunMetadata { get; set; } = new();
    public StationInfoReport Station { get; set; } = new();
    public ProcessorInfoReport Processor { get; set; } = new();
    public RuntimeTelemetryReport RuntimeTelemetry { get; set; } = new();
    public PreFlightReport PreFlight { get; set; } = new();
    public List<string> StationWarnings { get; set; } = [];
    public List<ScenarioReport> Scenarios { get; set; } = [];
    public List<TimelineScenarioReport> Timelines { get; set; } = [];
    public List<ExecutiveSummaryRowReport> ExecutiveSummary { get; set; } = [];
    public EnvironmentMonitoringReport GlobalEnvironment { get; set; } = new();
    public List<string> AllWarnings { get; set; } = [];
}

internal sealed class RunMetadataReport
{
    public string TimestampLocal { get; set; } = "";
    public string TimestampUtc { get; set; } = "";
    public string LogFilePath { get; set; } = "";
    public string JsonFilePath { get; set; } = "";
    public string Profile { get; set; } = "";
    public string CliArguments { get; set; } = "";
    public string BuildConfiguration { get; set; } = "";
    public double TotalDurationSeconds { get; set; }
}

internal sealed class StationInfoReport
{
    public string MachineHostname { get; set; } = "";
    public string SystemHardwareModel { get; set; } = "";
    public string OsPlatform { get; set; } = "";
    public string OsDescription { get; set; } = "";
    public string OsVersionOrKernel { get; set; } = "";
    public string RuntimeIdentifier { get; set; } = "";
    public string OsArchitecture { get; set; } = "";
    public bool Is64BitOs { get; set; }
    public string ProcessArchitecture { get; set; } = "";
    public bool Is64BitProcess { get; set; }
    public string PowerSource { get; set; } = "";
    public bool IsOnBattery { get; set; }
    public string PowerPlan { get; set; } = "";
    public bool IsPowerSaverPolicy { get; set; }
    public string CpuScalingGovernor { get; set; } = "";
    public string EnergyPerformancePreference { get; set; } = "";
    public string PerfEventParanoid { get; set; } = "";
}

internal sealed class ProcessorInfoReport
{
    public string CpuModelName { get; set; } = "";
    public string CpuVendor { get; set; } = "";
    public string FamilyModelStepping { get; set; } = "";
    public string ClockSummary { get; set; } = "";
    public double MinFreqMhz { get; set; }
    public double MaxFreqMhz { get; set; }
    public int Sockets { get; set; }
    public int NumaNodes { get; set; }
    public int LogicalCores { get; set; }
    public int PhysicalCores { get; set; }
    public int PerformanceCores { get; set; }
    public int EfficiencyCores { get; set; }
    public bool SmtEnabled { get; set; }
    public double ThreadsPerCore { get; set; }
    public List<int> PhysicalFirstCpuMap { get; set; } = [];
    public int CacheLineSizeBytes { get; set; }
    public long L1DataCacheBytes { get; set; }
    public long L1InstructionCacheBytes { get; set; }
    public long L2CacheBytes { get; set; }
    public long L3CacheBytes { get; set; }
    public string SimdExtensions { get; set; } = "";
    public int VectorBitWidth { get; set; }
    public bool Vector128Accelerated { get; set; }
    public bool Vector256Accelerated { get; set; }
    public bool Vector512Accelerated { get; set; }
}

internal sealed class RuntimeTelemetryReport
{
    public ulong TotalPhysicalRamBytes { get; set; }
    public ulong AvailablePhysicalRamBytes { get; set; }
    public string DotNetRuntime { get; set; } = "";
    public string ClrVersion { get; set; } = "";
    public bool IsDynamicCodeCompiled { get; set; }
    public bool IsDynamicCodeSupported { get; set; }
    public bool IsServerGc { get; set; }
    public string GcLatencyMode { get; set; } = "";
    public bool StopwatchIsHighResolution { get; set; }
    public long StopwatchFrequencyHz { get; set; }
    public double StopwatchResolutionNs { get; set; }
    public bool HaruspexLoaded { get; set; }
    public string? HaruspexDiagnostic { get; set; }
    public bool HasHardwarePmuCounters { get; set; }
    public bool HasHostExternalCpuMonitor { get; set; }
    public double InitialHostCpuLoadPct { get; set; }
}

internal sealed class PreFlightReport
{
    public bool Passed { get; set; }
    public string Message { get; set; } = "";
}

internal sealed class EnvironmentMonitoringReport
{
    public int SampleCount { get; set; }
    public bool HasHostBgCpu { get; set; }
    public double HostBgCpuAvgPct { get; set; }
    public double HostBgCpuMaxPct { get; set; }
    public bool HasCpuFreq { get; set; }
    public double CpuFreqMinMhz { get; set; }
    public double CpuFreqAvgMhz { get; set; }
    public double CpuFreqMaxMhz { get; set; }
    public double MaxNominalFreqMhz { get; set; }
    public bool HighBgLoadDetected { get; set; }
    public bool ThrottlingDetected { get; set; }
}

internal sealed class ConvergedStrategyReport
{
    public int BatchSize { get; set; }
    public int ThreadCount { get; set; }
    public string PartitionMode { get; set; } = "";
    public string StealMode { get; set; } = "";
    public int AffinityHint { get; set; }
    public int SpinIterationsBeforePark { get; set; }
    public double Confidence { get; set; }
    public bool HasPmuCounters { get; set; }
    public double? InstructionsPerCycle { get; set; }
    public double? CacheMissRatePct { get; set; }
}

internal sealed class SchedulerResultReport
{
    public string Scheduler { get; set; } = "";
    public double MeanMs { get; set; }
    public double MedianMs { get; set; }
    public double P95Ms { get; set; }
    public double P99Ms { get; set; }
    public double MaxMs { get; set; }
    public double StdDevMs { get; set; }
    public double CvPercent { get; set; }
    public double Speedup { get; set; }
    public double OnePercentLowFps { get; set; }
    public long AllocBytesPerFrame { get; set; }
    public int Gen0Collections { get; set; }
    public long? Steals { get; set; }
    public long? OracleRituals { get; set; }
    public string Details { get; set; } = "";
    public ConvergedStrategyReport? ConvergedStrategy { get; set; }
}

internal sealed class ScenarioReport
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int ParallelFrames { get; set; }
    public int SerialFrames { get; set; }
    public EnvironmentMonitoringReport Environment { get; set; } = new();
    public List<string> Warnings { get; set; } = [];
    public List<SchedulerResultReport> Results { get; set; } = [];
}

internal sealed class TimelineSeriesReport
{
    public string Scheduler { get; set; } = "";
    public double MedianMs { get; set; }
    public double MeanMs { get; set; }
    public double StdDevMs { get; set; }
    public double CvPercent { get; set; }
    public int SpikesOver15x { get; set; }
    public int SpikesOver20x { get; set; }
    public List<double> WindowMeansMs { get; set; } = [];
}

internal sealed class TimelineScenarioReport
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int Frames { get; set; }
    public int Buckets { get; set; }
    public EnvironmentMonitoringReport Environment { get; set; } = new();
    public List<string> Warnings { get; set; } = [];
    public List<TimelineSeriesReport> Series { get; set; } = [];
}

internal sealed class ExecutiveSummaryRowReport
{
    public string Scheduler { get; set; } = "";
    public double GeoMeanSpeedup { get; set; }
    public double AvgMeanMs { get; set; }
    public double AvgP99Ms { get; set; }
    public double GeoMeanOnePercentLowFps { get; set; }
    public double AvgCvPercent { get; set; }
    public double AvgAllocBytesPerFrame { get; set; }
    public int BestMeanWins { get; set; }
    public int BestP99Wins { get; set; }
}
