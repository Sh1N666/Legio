using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;
using Legio.Core;
using Legio.Core.Augurium;
using Legio.Protocol;

namespace Legio.Runner;

internal static unsafe class StationInspector
{
    private const int WinRelationNumaNode = 1;
    private const int WinRelationCache = 2;
    private const int WinRelationProcessorPackage = 3;
    private const int WinRelationAll = 0xFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    public static (
        RunMetadataReport Metadata,
        StationInfoReport Station,
        ProcessorInfoReport Processor,
        RuntimeTelemetryReport Runtime,
        List<string> Warnings)
        WriteStationReport(TeeLogger log, string jsonPath, string mode, string[] rawArgs)
    {
        DateTime nowLocal = DateTime.Now;
        DateTime nowUtc = DateTime.UtcNow;
        Topologia topo = Mensor.Result;

        _ = typeof(Legio.Haruspex.OraculumEngine);

        string tsLocal = nowLocal.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
        string tsUtc = nowUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
        string cliArgs = rawArgs.Length == 0 ? "(default)" : string.Join(' ', rawArgs);
        string buildConfig = GetBuildConfiguration();

        var metadata = new RunMetadataReport
        {
            TimestampLocal = tsLocal,
            TimestampUtc = tsUtc,
            LogFilePath = log.LogFilePath,
            JsonFilePath = jsonPath,
            Profile = mode.ToUpperInvariant(),
            CliArguments = cliArgs,
            BuildConfiguration = buildConfig
        };

        log.WriteSection("LEGIO SCHEDULER — MASTER'S THESIS BENCHMARK & STATION TELEMETRY LOG");
        log.WriteLine($"Timestamp (Local)      : {tsLocal}");
        log.WriteLine($"Timestamp (UTC)        : {tsUtc}");
        log.WriteLine($"Log File               : {log.LogFilePath}");
        log.WriteLine($"JSON Export File       : {jsonPath}");
        log.WriteLine($"Benchmark Profile      : {metadata.Profile}");
        log.WriteLine($"CLI Arguments          : {cliArgs}");
        log.WriteLine($"Build Configuration    : {buildConfig}");
        log.WriteLine();

        string hostname = SafeGet(() => Environment.MachineName, "Unknown");
        string hwModel = DetectSystemHardwareModel();
        string osPlatform = DetectPrettyOsName();
        string osDesc = RuntimeInformation.OSDescription;
        string osKernel = DetectKernelOrBuildInfo();
        string rid = RuntimeInformation.RuntimeIdentifier;
        string osArch = RuntimeInformation.OSArchitecture.ToString();
        string procArch = RuntimeInformation.ProcessArchitecture.ToString();

        string gov = OperatingSystem.IsLinux() ? ReadFirstSysfs("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor", "N/A") : "N/A";
        string epp = OperatingSystem.IsLinux() ? ReadFirstSysfs("/sys/devices/system/cpu/cpu0/cpufreq/energy_performance_preference", "N/A") : "N/A";
        string perfParanoid = OperatingSystem.IsLinux() ? ReadFirstSysfs("/proc/sys/kernel/perf_event_paranoid", "N/A") : "N/A";

        DetectPowerInfo(gov, epp, out string powerSource, out bool isOnBattery, out string powerPlan, out bool isPowerSaver);

        var station = new StationInfoReport
        {
            MachineHostname = hostname,
            SystemHardwareModel = hwModel,
            OsPlatform = osPlatform,
            OsDescription = osDesc,
            OsVersionOrKernel = osKernel,
            RuntimeIdentifier = rid,
            OsArchitecture = osArch,
            Is64BitOs = Environment.Is64BitOperatingSystem,
            ProcessArchitecture = procArch,
            Is64BitProcess = Environment.Is64BitProcess,
            PowerSource = powerSource,
            IsOnBattery = isOnBattery,
            PowerPlan = powerPlan,
            IsPowerSaverPolicy = isPowerSaver,
            CpuScalingGovernor = gov,
            EnergyPerformancePreference = epp,
            PerfEventParanoid = perfParanoid
        };

        var warnings = new List<string>(4);
        if (isOnBattery)
            warnings.Add($"[WARN] Running on battery ({powerSource}) — benchmark results may be affected by power limits");
        if (isPowerSaver)
            warnings.Add($"[WARN] Running on powersave policy ({powerPlan}) — consider switching to performance mode for thesis runs");

        log.WriteSection("1. STATION & OPERATING SYSTEM");
        log.WriteLine($"Machine Hostname       : {hostname}");
        log.WriteLine($"System / Board Model   : {hwModel}");
        log.WriteLine($"OS Platform            : {osPlatform}");
        log.WriteLine($"OS Description         : {osDesc}");
        log.WriteLine($"OS Version / Kernel    : {osKernel}");
        log.WriteLine($"Runtime Identifier     : {rid}");
        log.WriteLine($"OS Architecture        : {osArch} (64-bit OS: {Environment.Is64BitOperatingSystem})");
        log.WriteLine($"Process Architecture   : {procArch} (64-bit Process: {Environment.Is64BitProcess})");
        log.WriteLine($"Power Source           : {powerSource}");
        log.WriteLine($"Power Plan             : {powerPlan}");
        if (OperatingSystem.IsLinux())
        {
            log.WriteLine($"CPU Scaling Governor   : {gov}");
            log.WriteLine($"Energy Perf Preference : {epp}");
            log.WriteLine($"perf_event_paranoid    : {perfParanoid}");
        }
        foreach (string w in warnings)
            log.WriteLine(w);
        log.WriteLine();

        DetectExtendedCpuDetails(
            out string vendor,
            out string familyModelStepping,
            out string clockSummary,
            out double minFreqMhz,
            out double maxFreqMhz,
            out int packages,
            out int numaNodes,
            out long l1dBytes,
            out long l1iBytes,
            out long l2Bytes,
            out long l3Bytes);

        if (l3Bytes <= 0)
            l3Bytes = topo.L3CacheSize;

        int eCores = Math.Max(0, topo.PhysicalCoreCount - topo.PerformanceCoreCount);
        bool smtEnabled = topo.LogicalCoreCount > topo.PhysicalCoreCount;
        double threadsPerCore = topo.PhysicalCoreCount > 0 ? (double)topo.LogicalCoreCount / topo.PhysicalCoreCount : 1.0;
        string smtInfo = smtEnabled
            ? string.Create(CultureInfo.InvariantCulture, $"Enabled ({threadsPerCore:F2} threads/core)")
            : "Disabled / 1 thread per core";

        var cpuMap = new List<int>(topo.LogicalCoreCount);
        var cpuMapSb = new StringBuilder();
        int showLimit = Math.Min(topo.LogicalCoreCount, 64);
        for (int i = 0; i < topo.LogicalCoreCount; i++)
        {
            int cpuId = Mensor.GetPreferredCpuId(i);
            cpuMap.Add(cpuId);
            if (i < showLimit)
            {
                if (i > 0) cpuMapSb.Append(", ");
                cpuMapSb.Append(cpuId);
            }
        }
        if (topo.LogicalCoreCount > showLimit)
            cpuMapSb.Append(", ...");

        string simd = DetectSimdExtensions();
        int vecWidth = Vector<byte>.Count * 8;

        var processor = new ProcessorInfoReport
        {
            CpuModelName = Mensor.CpuModelName,
            CpuVendor = vendor,
            FamilyModelStepping = familyModelStepping,
            ClockSummary = clockSummary,
            MinFreqMhz = Math.Round(minFreqMhz, 1),
            MaxFreqMhz = Math.Round(maxFreqMhz, 1),
            Sockets = packages,
            NumaNodes = numaNodes,
            LogicalCores = topo.LogicalCoreCount,
            PhysicalCores = topo.PhysicalCoreCount,
            PerformanceCores = topo.PerformanceCoreCount,
            EfficiencyCores = eCores,
            SmtEnabled = smtEnabled,
            ThreadsPerCore = Math.Round(threadsPerCore, 2),
            PhysicalFirstCpuMap = cpuMap,
            CacheLineSizeBytes = topo.CacheLineSize,
            L1DataCacheBytes = l1dBytes,
            L1InstructionCacheBytes = l1iBytes,
            L2CacheBytes = l2Bytes,
            L3CacheBytes = l3Bytes,
            SimdExtensions = simd,
            VectorBitWidth = vecWidth,
            Vector128Accelerated = Vector128.IsHardwareAccelerated,
            Vector256Accelerated = Vector256.IsHardwareAccelerated,
            Vector512Accelerated = Vector512.IsHardwareAccelerated
        };

        log.WriteSection("2. PROCESSOR (CPU), TOPOLOGY, CACHE HIERARCHY & SIMD ISA");
        log.WriteLine($"CPU Model Name         : {processor.CpuModelName}");
        log.WriteLine($"CPU Vendor             : {vendor}");
        log.WriteLine($"Family / Model / Step  : {familyModelStepping}");
        log.WriteLine($"CPU Clock Frequencies  : {clockSummary}");
        log.WriteLine($"Sockets / NUMA Nodes   : {packages} socket(s) / {numaNodes} NUMA node(s)");
        log.WriteLine($"Logical Cores          : {topo.LogicalCoreCount}");
        log.WriteLine($"Physical Cores         : {topo.PhysicalCoreCount}");
        log.WriteLine($"Performance / E-Cores  : {topo.PerformanceCoreCount} P-Core(s), {eCores} E-Core(s)");
        log.WriteLine($"SMT / Hyper-Threading  : {smtInfo}");
        log.WriteLine($"Physical-First CPU Map : [{cpuMapSb}]");
        log.WriteLine($"Cache Line Size        : {topo.CacheLineSize} B");
        log.WriteLine($"L1 Data Cache (Total)  : {FormatBytes(l1dBytes)}");
        log.WriteLine($"L1 Instr Cache (Total) : {FormatBytes(l1iBytes)}");
        log.WriteLine($"L2 Cache (Total)       : {FormatBytes(l2Bytes)}");
        log.WriteLine($"L3 Cache (Total)       : {FormatBytes(l3Bytes)}");
        log.WriteLine($"SIMD Hardware Support  : {simd}");
        log.WriteLine($"Vector Register Widths : Vector<T>={vecWidth}b | V128={Vector128.IsHardwareAccelerated} | V256={Vector256.IsHardwareAccelerated} | V512={Vector512.IsHardwareAccelerated}");
        log.WriteLine();

        DetectMemoryBytes(out ulong totalRam, out ulong availRam);
        double timerResNs = 1_000_000_000.0 / Math.Max(1L, Stopwatch.Frequency);

        using var probeSpeculator = new Speculator(updateIntervalMs: 10);
        Thread.Sleep(25);
        probeSpeculator.Explorare();

        string? diagMsg = null;
        using var probeLegatus = new Legatus(new LegatusConfig
        {
            MaxCohorts = 4,
            ThreadCount = Math.Min(4, topo.LogicalCoreCount),
            OracleModel = OraculumModel.OnlineLinUcb,
            DiagnosticSink = m => diagMsg = m
        });

        double initialHostLoadPct = Math.Round(probeSpeculator.SystemCpuLoad * 100.0, 2);
        if (probeSpeculator.HasExternalCpu && initialHostLoadPct >= 15.0)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[WARN] High background load detected at startup (Host CPU load: {initialHostLoadPct:F1}%)"));
        }

        var runtime = new RuntimeTelemetryReport
        {
            TotalPhysicalRamBytes = totalRam,
            AvailablePhysicalRamBytes = availRam,
            DotNetRuntime = RuntimeInformation.FrameworkDescription,
            ClrVersion = Environment.Version.ToString(),
            IsDynamicCodeCompiled = RuntimeFeature.IsDynamicCodeCompiled,
            IsDynamicCodeSupported = RuntimeFeature.IsDynamicCodeSupported,
            IsServerGc = GCSettings.IsServerGC,
            GcLatencyMode = GCSettings.LatencyMode.ToString(),
            StopwatchIsHighResolution = Stopwatch.IsHighResolution,
            StopwatchFrequencyHz = Stopwatch.Frequency,
            StopwatchResolutionNs = Math.Round(timerResNs, 2),
            HaruspexLoaded = probeLegatus.IsHaruspexLoaded,
            HaruspexDiagnostic = diagMsg,
            HasHardwarePmuCounters = probeSpeculator.HasPmuCounters,
            HasHostExternalCpuMonitor = probeSpeculator.HasExternalCpu,
            InitialHostCpuLoadPct = initialHostLoadPct
        };

        log.WriteSection("3. MEMORY (RAM), .NET RUNTIME & LEGIO TELEMETRY SUBSYSTEMS");
        log.WriteLine($"Total Physical RAM     : {FormatBytes((long)totalRam)}");
        log.WriteLine($"Available Physical RAM : {FormatBytes((long)availRam)}");
        log.WriteLine($".NET Runtime           : {runtime.DotNetRuntime} (CLR {runtime.ClrVersion})");
        log.WriteLine($"JIT / Dynamic Code     : Compiled={runtime.IsDynamicCodeCompiled}, Supported={runtime.IsDynamicCodeSupported}");
        log.WriteLine($"Garbage Collector      : {(runtime.IsServerGc ? "Server GC" : "Workstation GC")} (LatencyMode={runtime.GcLatencyMode})");
        log.WriteLine($"High-Res Stopwatch     : IsHighResolution={runtime.StopwatchIsHighResolution}, Frequency={Stopwatch.Frequency:N0} Hz ({timerResNs:F2} ns/tick)");
        log.WriteLine($"Haruspex F# ML Engine  : {(runtime.HaruspexLoaded ? "LOADED (0-Alloc F# OraculumEngine Active)" : $"FALLBACK ({diagMsg ?? "not found"})")}");
        log.WriteLine($"Hardware PMU Counters  : {(runtime.HasHardwarePmuCounters ? "ACTIVE (Linux perf_event_open: IPC + LLC Miss Rate)" : "UNAVAILABLE (OS/kernel policy fallback)")}");
        log.WriteLine($"Host External CPU Mon  : {(runtime.HasHostExternalCpuMonitor ? string.Create(CultureInfo.InvariantCulture, $"ACTIVE (/proc/stat, current host load: {initialHostLoadPct:F1}%)") : "UNAVAILABLE (process-level CPU time active)")}");
        if (probeSpeculator.HasExternalCpu && initialHostLoadPct >= 15.0)
        {
            log.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[WARN] High background load detected at startup (Host CPU load: {initialHostLoadPct:F1}%)"));
        }
        log.WriteLine();

        return (metadata, station, processor, runtime, warnings);
    }

    private static void DetectPowerInfo(
        string gov,
        string epp,
        out string powerSource,
        out bool isOnBattery,
        out string powerPlan,
        out bool isPowerSaver)
    {
        powerSource = "Unknown";
        isOnBattery = false;
        powerPlan = "Unknown";
        isPowerSaver = false;

        try
        {
            if (OperatingSystem.IsLinux())
            {
                bool hasBattery = false;
                bool batteryDischarging = false;
                bool hasMains = false;
                bool mainsOnline = false;
                string batteryStatus = "";
                string batteryCap = "";

                if (Directory.Exists("/sys/class/power_supply"))
                {
                    foreach (string dir in Directory.GetDirectories("/sys/class/power_supply"))
                    {
                        string type = ReadFirstSysfs(Path.Combine(dir, "type"), "");
                        if (type.Equals("Mains", StringComparison.OrdinalIgnoreCase))
                        {
                            hasMains = true;
                            if (ReadFirstSysfs(Path.Combine(dir, "online"), "0") == "1")
                                mainsOnline = true;
                        }
                        else if (type.Equals("Battery", StringComparison.OrdinalIgnoreCase))
                        {
                            hasBattery = true;
                            string status = ReadFirstSysfs(Path.Combine(dir, "status"), "Unknown");
                            string cap = ReadFirstSysfs(Path.Combine(dir, "capacity"), "");
                            batteryStatus = status;
                            batteryCap = cap;
                            if (status.Equals("Discharging", StringComparison.OrdinalIgnoreCase))
                                batteryDischarging = true;
                        }
                    }
                }

                if (!hasBattery && (!hasMains || mainsOnline))
                {
                    powerSource = "AC (Desktop / Mains)";
                    isOnBattery = false;
                }
                else if (batteryDischarging || (hasMains && !mainsOnline))
                {
                    string capSuffix = batteryCap.Length > 0 ? $", {batteryCap}%" : "";
                    powerSource = $"Battery ({batteryStatus}{capSuffix})";
                    isOnBattery = true;
                }
                else if (hasBattery)
                {
                    string capSuffix = batteryCap.Length > 0 ? $", {batteryCap}%" : "";
                    powerSource = $"AC (Battery {batteryStatus}{capSuffix})";
                    isOnBattery = false;
                }
                else
                {
                    powerSource = "AC (Desktop / Mains)";
                    isOnBattery = false;
                }

                powerPlan = $"Governor: {gov} | EPP: {epp}";
                isPowerSaver = gov.Equals("powersave", StringComparison.OrdinalIgnoreCase) ||
                               epp.Equals("power", StringComparison.OrdinalIgnoreCase);
            }
            else if (OperatingSystem.IsWindows())
            {
                bool batterySaverOn = false;
                if (GetSystemPowerStatus(out SystemPowerStatus sps))
                {
                    batterySaverOn = sps.SystemStatusFlag == 1;
                    string pct = sps.BatteryLifePercent <= 100 ? $"{sps.BatteryLifePercent}%" : "N/A";
                    string saverSuffix = batterySaverOn ? ", Battery Saver ON" : "";
                    bool noBattery = (sps.BatteryFlag & 128) != 0;

                    if (sps.ACLineStatus == 0)
                    {
                        powerSource = $"Battery ({pct}{saverSuffix})";
                        isOnBattery = true;
                    }
                    else if (sps.ACLineStatus == 1)
                    {
                        powerSource = noBattery
                            ? "AC (Desktop / No Battery)"
                            : $"AC (Battery {pct}{saverSuffix})";
                        isOnBattery = false;
                    }
                    else
                    {
                        powerSource = $"Unknown ({pct}{saverSuffix})";
                    }
                }

                string planName = DetectWindowsPowerPlanName();
                powerPlan = batterySaverOn ? $"{planName} (Battery Saver ON)" : planName;
                isPowerSaver = planName.Contains("power saver", StringComparison.OrdinalIgnoreCase) || batterySaverOn;
            }
        }
        catch
        {
        }
    }

    private static string DetectWindowsPowerPlanName()
    {
        IntPtr activeGuidPtr = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out activeGuidPtr) != 0 || activeGuidPtr == IntPtr.Zero)
                return "Unknown";

            Guid schemeGuid = Marshal.PtrToStructure<Guid>(activeGuidPtr);
            uint bufSize = 0;
            PowerReadFriendlyName(IntPtr.Zero, activeGuidPtr, IntPtr.Zero, IntPtr.Zero, null, ref bufSize);
            if (bufSize > 0 && bufSize <= 4096)
            {
                byte[] buf = new byte[bufSize];
                fixed (byte* pBuf = buf)
                {
                    if (PowerReadFriendlyName(IntPtr.Zero, activeGuidPtr, IntPtr.Zero, IntPtr.Zero, pBuf, ref bufSize) == 0)
                    {
                        string name = Encoding.Unicode.GetString(buf, 0, (int)bufSize).TrimEnd('\0').Trim();
                        if (name.Length > 0)
                            return name;
                    }
                }
            }

            return schemeGuid.ToString("D").ToLowerInvariant() switch
            {
                "381b4222-f694-41f0-9685-ff5bb260df2e" => "Balanced",
                "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c" => "High performance",
                "a1841308-3541-4fab-bc81-f71556f20b4a" => "Power saver",
                "e9a42b02-d5df-448d-aa00-03f14749eb61" => "Ultimate Performance",
                var g => g
            };
        }
        catch
        {
            return "Unknown";
        }
        finally
        {
            if (activeGuidPtr != IntPtr.Zero)
                LocalFree(activeGuidPtr);
        }
    }

    private static string GetBuildConfiguration()
    {
#if DEBUG
        return "DEBUG (WARNING: Run Release build for valid benchmark timings!)";
#else
        return "RELEASE (Optimized)";
#endif
    }

    private static string DetectPrettyOsName()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/etc/os-release"))
            {
                foreach (string line in File.ReadLines("/etc/os-release"))
                {
                    if (line.StartsWith("PRETTY_NAME=", StringComparison.OrdinalIgnoreCase))
                        return line["PRETTY_NAME=".Length..].Trim().Trim('"');
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
                string? product = Microsoft.Win32.Registry.GetValue(key, "ProductName", null) as string;
                string? displayVer = Microsoft.Win32.Registry.GetValue(key, "DisplayVersion", null) as string;
                string? buildStr = Microsoft.Win32.Registry.GetValue(key, "CurrentBuild", null) as string;
                object? ubrObj = Microsoft.Win32.Registry.GetValue(key, "UBR", null);

                if (!string.IsNullOrWhiteSpace(product))
                {
                    if (int.TryParse(buildStr, out int buildNum) && buildNum >= 22000 && product.Contains("Windows 10"))
                        product = product.Replace("Windows 10", "Windows 11");

                    string verPart = !string.IsNullOrWhiteSpace(displayVer) ? $" {displayVer}" : "";
                    string buildPart = !string.IsNullOrWhiteSpace(buildStr)
                        ? $" (Build {buildStr}{(ubrObj != null ? $".{ubrObj}" : "")})"
                        : "";
                    return $"{product}{verPart}{buildPart}";
                }
            }
        }
        catch
        {
        }

        return RuntimeInformation.OSDescription;
    }

    private static string DetectKernelOrBuildInfo()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/sys/kernel/osrelease"))
                return $"Linux {File.ReadAllText("/proc/sys/kernel/osrelease").Trim()}";
        }
        catch
        {
        }

        return Environment.OSVersion.VersionString;
    }

    private static string DetectSystemHardwareModel()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                string vendor = ReadFirstSysfs("/sys/devices/virtual/dmi/id/sys_vendor", "");
                string product = ReadFirstSysfs("/sys/devices/virtual/dmi/id/product_name", "");
                string board = ReadFirstSysfs("/sys/devices/virtual/dmi/id/board_name", "");
                string combined = $"{vendor} {product}".Trim();
                if (!string.IsNullOrWhiteSpace(board) && !combined.Contains(board, StringComparison.OrdinalIgnoreCase))
                    combined = $"{combined} ({board})".Trim();
                if (!string.IsNullOrWhiteSpace(combined))
                    return combined;
            }
            else if (OperatingSystem.IsWindows())
            {
                const string biosKey = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS";
                string? mfg = Microsoft.Win32.Registry.GetValue(biosKey, "SystemManufacturer", null) as string;
                string? prod = Microsoft.Win32.Registry.GetValue(biosKey, "SystemProductName", null) as string;
                string? board = Microsoft.Win32.Registry.GetValue(biosKey, "BaseBoardProduct", null) as string;
                string combined = $"{mfg} {prod}".Trim();
                if (!string.IsNullOrWhiteSpace(board) && !combined.Contains(board, StringComparison.OrdinalIgnoreCase))
                    combined = $"{combined} ({board})".Trim();
                if (!string.IsNullOrWhiteSpace(combined))
                    return combined;
            }
        }
        catch
        {
        }

        return "N/A";
    }

    private static void DetectExtendedCpuDetails(
        out string vendor,
        out string familyModelStepping,
        out string clockSummary,
        out double minFreqMhz,
        out double maxFreqMhz,
        out int packages,
        out int numaNodes,
        out long l1dBytes,
        out long l1iBytes,
        out long l2Bytes,
        out long l3Bytes)
    {
        vendor = "N/A";
        familyModelStepping = "N/A";
        clockSummary = "N/A";
        minFreqMhz = 0.0;
        maxFreqMhz = 0.0;
        packages = 1;
        numaNodes = 1;
        l1dBytes = 0;
        l1iBytes = 0;
        l2Bytes = 0;
        l3Bytes = 0;

        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (File.Exists("/proc/cpuinfo"))
                {
                    string? fam = null, mod = null, step = null, curMhz = null;
                    foreach (string line in File.ReadLines("/proc/cpuinfo"))
                    {
                        int colon = line.IndexOf(':');
                        if (colon < 0) continue;
                        string k = line[..colon].Trim();
                        string v = line[(colon + 1)..].Trim();

                        if (vendor == "N/A" && k.Equals("vendor_id", StringComparison.OrdinalIgnoreCase)) vendor = v;
                        else if (fam == null && k.Equals("cpu family", StringComparison.OrdinalIgnoreCase)) fam = v;
                        else if (mod == null && k.Equals("model", StringComparison.OrdinalIgnoreCase)) mod = v;
                        else if (step == null && k.Equals("stepping", StringComparison.OrdinalIgnoreCase)) step = v;
                        else if (curMhz == null && k.Equals("cpu MHz", StringComparison.OrdinalIgnoreCase)) curMhz = v;

                        if (vendor != "N/A" && fam != null && mod != null && step != null && curMhz != null)
                            break;
                    }

                    if (fam != null || mod != null || step != null)
                        familyModelStepping = $"Family {fam ?? "?"}, Model {mod ?? "?"}, Stepping {step ?? "?"}";

                    string minKhzStr = ReadFirstSysfs("/sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_min_freq", "");
                    string maxKhzStr = ReadFirstSysfs("/sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_max_freq", "");
                    if (long.TryParse(minKhzStr, out long minKhz) && long.TryParse(maxKhzStr, out long maxKhz) && maxKhz > 0)
                    {
                        minFreqMhz = minKhz / 1000.0;
                        maxFreqMhz = maxKhz / 1000.0;
                        clockSummary = string.Create(CultureInfo.InvariantCulture, $"Min {minFreqMhz:F0} MHz / Max Boost {maxFreqMhz:F0} MHz") +
                                       (curMhz != null ? $" (Current ~{curMhz} MHz)" : "");
                    }
                    else if (curMhz != null)
                    {
                        if (double.TryParse(curMhz, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedCur))
                            maxFreqMhz = parsedCur;
                        clockSummary = $"~{curMhz} MHz";
                    }
                }

                var pkgSet = new HashSet<string>(StringComparer.Ordinal);
                var seenCaches = new HashSet<string>(StringComparer.Ordinal);
                int cpuScan = Math.Max(Environment.ProcessorCount * 2, 64);

                for (int cpu = 0; cpu < cpuScan; cpu++)
                {
                    string pkgPath = $"/sys/devices/system/cpu/cpu{cpu}/topology/physical_package_id";
                    if (File.Exists(pkgPath))
                        pkgSet.Add(File.ReadAllText(pkgPath).Trim());

                    string cacheBase = $"/sys/devices/system/cpu/cpu{cpu}/cache";
                    if (!Directory.Exists(cacheBase))
                        continue;

                    for (int idx = 0; idx < 6; idx++)
                    {
                        string dir = $"{cacheBase}/index{idx}";
                        if (!File.Exists($"{dir}/level") || !File.Exists($"{dir}/size"))
                            continue;

                        string level = File.ReadAllText($"{dir}/level").Trim();
                        string type = File.Exists($"{dir}/type") ? File.ReadAllText($"{dir}/type").Trim() : "Unified";
                        string shared = File.Exists($"{dir}/shared_cpu_list")
                            ? File.ReadAllText($"{dir}/shared_cpu_list").Trim()
                            : $"cpu{cpu}";

                        string dedupKey = $"L{level}:{type}:{shared}";
                        if (!seenCaches.Add(dedupKey))
                            continue;

                        long bytes = ParseCacheBytes(File.ReadAllText($"{dir}/size").AsSpan().Trim());
                        if (level == "1" && type.Equals("Data", StringComparison.OrdinalIgnoreCase)) l1dBytes += bytes;
                        else if (level == "1" && type.Equals("Instruction", StringComparison.OrdinalIgnoreCase)) l1iBytes += bytes;
                        else if (level == "1") l1dBytes += bytes;
                        else if (level == "2") l2Bytes += bytes;
                        else if (level == "3") l3Bytes += bytes;
                    }
                }

                if (pkgSet.Count > 0)
                    packages = pkgSet.Count;

                if (Directory.Exists("/sys/devices/system/node"))
                {
                    int nodes = Directory.GetDirectories("/sys/devices/system/node", "node*").Length;
                    if (nodes > 0) numaNodes = nodes;
                }
            }
            catch
            {
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            try
            {
                const string cpu0Key = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0";
                if (Microsoft.Win32.Registry.GetValue(cpu0Key, "VendorIdentifier", null) is string v && !string.IsNullOrWhiteSpace(v))
                    vendor = v.Trim();
                if (Microsoft.Win32.Registry.GetValue(cpu0Key, "Identifier", null) is string id && !string.IsNullOrWhiteSpace(id))
                    familyModelStepping = id.Trim();
                if (Microsoft.Win32.Registry.GetValue(cpu0Key, "~MHz", null) is int mhz && mhz > 0)
                {
                    maxFreqMhz = mhz;
                    clockSummary = $"Base ~{mhz} MHz";
                }

                uint len = 0;
                GetLogicalProcessorInformationEx(WinRelationAll, null, ref len);
                if (len > 0 && len <= 4 * 1024 * 1024)
                {
                    byte[] buf = new byte[len];
                    fixed (byte* basePtr = buf)
                    {
                        if (GetLogicalProcessorInformationEx(WinRelationAll, basePtr, ref len))
                        {
                            int pkgCount = 0;
                            int numaCount = 0;
                            uint offset = 0;
                            while (offset + 8 <= len)
                            {
                                byte* rec = basePtr + offset;
                                int rel = *(int*)(rec + 0);
                                uint size = *(uint*)(rec + 4);
                                if (size < 8 || offset + size > len) break;

                                if (rel == WinRelationProcessorPackage)
                                    pkgCount++;
                                else if (rel == WinRelationNumaNode)
                                    numaCount++;
                                else if (rel == WinRelationCache && size >= 20)
                                {
                                    byte level = *(rec + 8);
                                    uint cacheSize = *(uint*)(rec + 12);
                                    int cacheType = *(int*)(rec + 16);
                                    if (level == 1 && cacheType == 1) l1iBytes += cacheSize;
                                    else if (level == 1) l1dBytes += cacheSize;
                                    else if (level == 2) l2Bytes += cacheSize;
                                    else if (level == 3) l3Bytes += cacheSize;
                                }

                                offset += size;
                            }

                            if (pkgCount > 0) packages = pkgCount;
                            if (numaCount > 0) numaNodes = numaCount;
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static void DetectMemoryBytes(out ulong totalBytes, out ulong availBytes)
    {
        totalBytes = 0;
        availBytes = 0;

        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
            {
                foreach (string line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.OrdinalIgnoreCase))
                        totalBytes = ParseProcMemKb(line) * 1024UL;
                    else if (line.StartsWith("MemAvailable:", StringComparison.OrdinalIgnoreCase))
                        availBytes = ParseProcMemKb(line) * 1024UL;

                    if (totalBytes > 0 && availBytes > 0)
                        return;
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                var mem = new MemoryStatusEx { Length = (uint)sizeof(MemoryStatusEx) };
                if (GlobalMemoryStatusEx(ref mem))
                {
                    totalBytes = mem.TotalPhys;
                    availBytes = mem.AvailPhys;
                    return;
                }
            }
        }
        catch
        {
        }

        long gcTotal = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (gcTotal > 0)
            totalBytes = (ulong)gcTotal;
    }

    private static string DetectSimdExtensions()
    {
        var flags = new List<string>(16);
        if (Sse2.IsSupported) flags.Add("SSE2");
        if (Sse41.IsSupported) flags.Add("SSE4.1");
        if (Sse42.IsSupported) flags.Add("SSE4.2");
        if (Avx.IsSupported) flags.Add("AVX");
        if (Avx2.IsSupported) flags.Add("AVX2");
        if (Fma.IsSupported) flags.Add("FMA");
        if (Bmi1.IsSupported) flags.Add("BMI1");
        if (Bmi2.IsSupported) flags.Add("BMI2");
        if (Popcnt.IsSupported) flags.Add("POPCNT");
        if (Lzcnt.IsSupported) flags.Add("LZCNT");
        if (Avx512F.IsSupported) flags.Add("AVX-512F");
        if (Avx512BW.IsSupported) flags.Add("AVX-512BW");
        if (Avx512DQ.IsSupported) flags.Add("AVX-512DQ");
        if (Avx512F.VL.IsSupported) flags.Add("AVX-512VL");
        if (AdvSimd.IsSupported) flags.Add("ARM-NEON");
        if (System.Runtime.Intrinsics.Arm.Aes.IsSupported) flags.Add("ARM-AES");
        if (Dp.IsSupported) flags.Add("ARM-DotProd");
        return flags.Count > 0 ? string.Join(", ", flags) : "Scalar only";
    }

    private static ulong ParseProcMemKb(string line)
    {
        int colon = line.IndexOf(':');
        if (colon < 0) return 0;
        ReadOnlySpan<char> span = line.AsSpan(colon + 1).Trim();
        int end = 0;
        while (end < span.Length && char.IsDigit(span[end]))
            end++;
        return ulong.TryParse(span[..end], out ulong kb) ? kb : 0;
    }

    private static long ParseCacheBytes(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty) return 0;
        char unit = char.ToUpperInvariant(raw[^1]);
        if (unit == 'K' && long.TryParse(raw[..^1], out long kb)) return kb * 1024L;
        if (unit == 'M' && long.TryParse(raw[..^1], out long mb)) return mb * 1024L * 1024L;
        if (unit == 'G' && long.TryParse(raw[..^1], out long gb)) return gb * 1024L * 1024L * 1024L;
        return long.TryParse(raw, out long b) ? b : 0;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "N/A";
        if (bytes >= 1024L * 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB ({bytes:N0} B)");
        if (bytes >= 1024L * 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MiB ({bytes:N0} B)");
        if (bytes >= 1024L)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F0} KiB ({bytes:N0} B)");
        return $"{bytes} B";
    }

    private static string ReadFirstSysfs(string path, string fallback)
    {
        try
        {
            if (File.Exists(path))
            {
                string val = File.ReadAllText(path).Trim();
                if (val.Length > 0) return val;
            }
        }
        catch
        {
        }
        return fallback;
    }

    private static string SafeGet(Func<string> getter, string fallback)
    {
        try { return getter(); }
        catch { return fallback; }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        void* buffer,
        ref uint returnedLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        byte* buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
