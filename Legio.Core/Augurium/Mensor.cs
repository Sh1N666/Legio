using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Legio.Protocol;

namespace Legio.Core.Augurium;

/// <summary>
/// Mensor (The Surveyor).
/// Static utility responsible for analyzing the hardware terrain once at startup across Linux and Windows.
/// </summary>
public static unsafe class Mensor
{
    private const int WinRelationProcessorCore = 0;
    private const int WinRelationCache = 2;
    private const int WinRelationAll = 0xFFFF;

    /// <summary>
    /// The cached result of the hardware survey.
    /// </summary>
    public static readonly Topologia Result;

    /// <summary>
    /// Human-readable CPU model string detected at startup.
    /// </summary>
    public static readonly string CpuModelName;

    private static readonly int[] _physicalFirstCpuMap;

    static Mensor()
    {
        int logicalCores = Math.Max(1, Environment.ProcessorCount);
        _physicalFirstCpuMap = BuildTopologyAndCpuMap(
            logicalCores,
            out int physicalCores,
            out int performanceCores,
            out long l3CacheBytes,
            out int cacheLineSize);

        CpuModelName = DetectCpuModelName();
        Result = SurveyHardware(logicalCores, physicalCores, performanceCores, l3CacheBytes, cacheLineSize);
    }

    /// <summary>
    /// Maps a worker index [0..N-1] to a logical CPU ID such that indices [0..PhysicalCoreCount-1]
    /// always occupy distinct physical cores (P-cores first on hybrid architectures) before assigning SMT siblings.
    /// Zero allocation.
    /// </summary>
    public static int GetPreferredCpuId(int workerIndex)
    {
        if (_physicalFirstCpuMap.Length == 0)
            return 0;

        int idx = workerIndex < 0 ? 0 : workerIndex % _physicalFirstCpuMap.Length;
        return _physicalFirstCpuMap[idx];
    }

    private static Topologia SurveyHardware(
        int logicalCores,
        int physicalCores,
        int performanceCores,
        long l3CacheBytes,
        int cacheLineSize)
    {
        CpuFeatures features = CpuFeatures.None;
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            if (AdvSimd.IsSupported) features |= CpuFeatures.Neon;
        }
        else
        {
            if (Avx512F.IsSupported) features |= CpuFeatures.Avx512F;
            if (Avx2.IsSupported) features |= CpuFeatures.Avx2;
        }

        return new Topologia
        {
            StopwatchFrequency = Stopwatch.Frequency,
            L3CacheSize = l3CacheBytes,
            LogicalCoreCount = logicalCores,
            PhysicalCoreCount = Math.Clamp(physicalCores, 1, logicalCores),
            PerformanceCoreCount = Math.Clamp(performanceCores, 1, Math.Max(1, physicalCores)),
            CacheLineSize = cacheLineSize > 0 ? cacheLineSize : 64,
            Features = features
        };
    }

    private static int[] BuildTopologyAndCpuMap(
        int logicalCores,
        out int physicalCores,
        out int performanceCores,
        out long l3CacheBytes,
        out int cacheLineSize)
    {
        l3CacheBytes = 0;
        cacheLineSize = 64;

        if (OperatingSystem.IsLinux())
        {
            l3CacheBytes = DetectLinuxL3CacheSize(out int detectedLine);
            if (detectedLine > 0)
                cacheLineSize = detectedLine;

            if (TryBuildLinuxCpuMap(logicalCores, out int[] linuxMap, out physicalCores, out performanceCores))
                return linuxMap;
        }
        else if (OperatingSystem.IsWindows())
        {
            if (TryBuildWindowsCpuMap(
                    logicalCores,
                    out int[] winMap,
                    out physicalCores,
                    out performanceCores,
                    out long winL3,
                    out int winLine))
            {
                l3CacheBytes = winL3;
                if (winLine > 0)
                    cacheLineSize = winLine;
                return winMap;
            }
        }

        physicalCores = logicalCores;
        performanceCores = logicalCores;
        var identity = new int[logicalCores];
        for (int i = 0; i < logicalCores; i++)
            identity[i] = i;
        return identity;
    }

    private static bool TryBuildLinuxCpuMap(
        int logicalCores,
        out int[] map,
        out int physicalCores,
        out int performanceCores)
    {
        map = Array.Empty<int>();
        physicalCores = logicalCores;
        performanceCores = logicalCores;

        try
        {
            var seenCores = new HashSet<(int pkg, int core)>();
            var primaryCpus = new List<(int cpu, long maxFreqKhz)>(logicalCores);
            var siblingCpus = new List<int>(logicalCores);

            // Scan sysfs cpu directories (supports sparse CPU IDs under cgroups/hotplug).
            int scanLimit = Math.Max(logicalCores * 2, 64);
            for (int cpu = 0; cpu < scanLimit && (primaryCpus.Count + siblingCpus.Count) < logicalCores; cpu++)
            {
                string corePath = $"/sys/devices/system/cpu/cpu{cpu}/topology/core_id";
                if (!File.Exists(corePath))
                    continue;

                string onlinePath = $"/sys/devices/system/cpu/cpu{cpu}/online";
                if (cpu > 0 && File.Exists(onlinePath) && File.ReadAllText(onlinePath).AsSpan().Trim() is "0")
                    continue;

                string pkgPath = $"/sys/devices/system/cpu/cpu{cpu}/topology/physical_package_id";
                int coreId = int.Parse(File.ReadAllText(corePath).AsSpan().Trim());
                int pkgId = File.Exists(pkgPath)
                    ? int.Parse(File.ReadAllText(pkgPath).AsSpan().Trim())
                    : 0;

                long maxFreq = 0;
                string freqPath = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/cpuinfo_max_freq";
                if (File.Exists(freqPath))
                    long.TryParse(File.ReadAllText(freqPath).AsSpan().Trim(), out maxFreq);

                if (seenCores.Add((pkgId, coreId)))
                    primaryCpus.Add((cpu, maxFreq));
                else
                    siblingCpus.Add(cpu);
            }

            if (primaryCpus.Count > 0)
            {
                // Order P-cores (higher max frequency) ahead of E-cores while keeping core ID tie-break deterministic.
                primaryCpus.Sort(static (a, b) =>
                {
                    int cmp = b.maxFreqKhz.CompareTo(a.maxFreqKhz);
                    return cmp != 0 ? cmp : a.cpu.CompareTo(b.cpu);
                });

                long topFreq = primaryCpus[0].maxFreqKhz;
                if (topFreq > 0)
                {
                    int pCount = 0;
                    long threshold = (topFreq * 90) / 100;
                    for (int i = 0; i < primaryCpus.Count; i++)
                    {
                        if (primaryCpus[i].maxFreqKhz >= threshold)
                            pCount++;
                    }
                    performanceCores = pCount > 0 ? pCount : primaryCpus.Count;
                }
                else
                {
                    performanceCores = primaryCpus.Count;
                }

                physicalCores = primaryCpus.Count;
                map = new int[primaryCpus.Count + siblingCpus.Count];
                int pos = 0;
                for (int i = 0; i < primaryCpus.Count; i++) map[pos++] = primaryCpus[i].cpu;
                for (int i = 0; i < siblingCpus.Count; i++) map[pos++] = siblingCpus[i];
                return true;
            }
        }
        catch
        {
            // Fall back safely in restricted containers.
        }

        return false;
    }

    private static bool TryBuildWindowsCpuMap(
        int logicalCores,
        out int[] map,
        out int physicalCores,
        out int performanceCores,
        out long l3CacheBytes,
        out int cacheLineSize)
    {
        map = Array.Empty<int>();
        physicalCores = logicalCores;
        performanceCores = logicalCores;
        l3CacheBytes = 0;
        cacheLineSize = 64;

        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(WinRelationAll, null, ref len);
            if (len == 0 || len > 4 * 1024 * 1024)
                return false;

            byte[] buffer = new byte[len];
            fixed (byte* basePtr = buffer)
            {
                if (!GetLogicalProcessorInformationEx(WinRelationAll, basePtr, ref len))
                    return false;

                var cores = new List<(byte effClass, ushort group, ulong mask)>(logicalCores);
                uint offset = 0;
                int minCoreHeader = 32 + sizeof(nuint) + 2;

                while (offset + 8 <= len)
                {
                    byte* rec = basePtr + offset;
                    int rel = *(int*)(rec + 0);
                    uint size = *(uint*)(rec + 4);
                    if (size < 8 || offset + size > len)
                        break;

                    if (rel == WinRelationProcessorCore && size >= (uint)minCoreHeader)
                    {
                        byte effClass = *(rec + 9);
                        ushort groupCount = *(ushort*)(rec + 30);
                        if (groupCount >= 1)
                        {
                            ulong mask = *(nuint*)(rec + 32);
                            ushort group = *(ushort*)(rec + 32 + sizeof(nuint));
                            if (mask != 0)
                                cores.Add((effClass, group, mask));
                        }
                    }
                    else if (rel == WinRelationCache && size >= 20)
                    {
                        byte level = *(rec + 8);
                        ushort line = *(ushort*)(rec + 10);
                        uint cacheSize = *(uint*)(rec + 12);
                        if (line > 0 && level == 1)
                            cacheLineSize = line;
                        if (level == 3)
                            l3CacheBytes += cacheSize;
                    }

                    offset += size;
                }

                if (cores.Count == 0)
                    return false;

                // Sort higher EfficiencyClass (Intel P-cores) first, then processor group, then lowest logical bit.
                cores.Sort(static (a, b) =>
                {
                    int cmp = b.effClass.CompareTo(a.effClass);
                    if (cmp != 0) return cmp;
                    cmp = a.group.CompareTo(b.group);
                    if (cmp != 0) return cmp;
                    return BitOperations.TrailingZeroCount(a.mask).CompareTo(BitOperations.TrailingZeroCount(b.mask));
                });

                byte maxEff = cores[0].effClass;
                int pCores = 0;
                var leaders = new List<int>(cores.Count);
                var siblings = new List<int>(logicalCores);

                for (int i = 0; i < cores.Count; i++)
                {
                    var (eff, grp, m) = cores[i];
                    if (eff == maxEff)
                        pCores++;

                    if (grp == 0)
                    {
                        int firstCpu = BitOperations.TrailingZeroCount(m);
                        leaders.Add(firstCpu);
                        m &= m - 1UL;
                        while (m != 0)
                        {
                            siblings.Add(BitOperations.TrailingZeroCount(m));
                            m &= m - 1UL;
                        }
                    }
                }

                physicalCores = Math.Clamp(cores.Count, 1, logicalCores);
                performanceCores = Math.Clamp(pCores > 0 ? pCores : physicalCores, 1, physicalCores);

                if (leaders.Count > 0)
                {
                    map = new int[leaders.Count + siblings.Count];
                    int pos = 0;
                    for (int i = 0; i < leaders.Count; i++) map[pos++] = leaders[i];
                    for (int i = 0; i < siblings.Count; i++) map[pos++] = siblings[i];
                    return true;
                }
            }
        }
        catch
        {
            // Safe fallback if Win32 call fails in restricted sandbox.
        }

        return false;
    }

    private static long DetectLinuxL3CacheSize(out int cacheLineSize)
    {
        cacheLineSize = 64;
        try
        {
            string linePath = "/sys/devices/system/cpu/cpu0/cache/index0/coherency_line_size";
            if (File.Exists(linePath) && int.TryParse(File.ReadAllText(linePath).AsSpan().Trim(), out int line) && line > 0)
                cacheLineSize = line;

            var seenSharedLists = new HashSet<string>(StringComparer.Ordinal);
            long totalL3 = 0;
            int scanCpus = Math.Max(Environment.ProcessorCount, 1);

            for (int cpu = 0; cpu < scanCpus; cpu++)
            {
                string cacheBase = $"/sys/devices/system/cpu/cpu{cpu}/cache";
                if (!Directory.Exists(cacheBase))
                    continue;

                for (int idx = 0; idx < 6; idx++)
                {
                    string idxDir = $"{cacheBase}/index{idx}";
                    string levelPath = $"{idxDir}/level";
                    string sizePath = $"{idxDir}/size";
                    if (!File.Exists(levelPath) || !File.Exists(sizePath))
                        continue;

                    if (File.ReadAllText(levelPath).AsSpan().Trim() is not "3")
                        continue;

                    string sharedKey = File.Exists($"{idxDir}/shared_cpu_list")
                        ? File.ReadAllText($"{idxDir}/shared_cpu_list").Trim()
                        : $"cpu{cpu}";

                    if (seenSharedLists.Add(sharedKey))
                        totalL3 += ParseCacheSizeBytes(File.ReadAllText(sizePath).AsSpan().Trim());
                }
            }

            return totalL3;
        }
        catch
        {
            return 0;
        }
    }

    private static long ParseCacheSizeBytes(ReadOnlySpan<char> raw)
    {
        if (raw.IsEmpty) return 0;
        char last = char.ToUpperInvariant(raw[^1]);
        if (last == 'K' && long.TryParse(raw[..^1], out long kb))
            return kb * 1024L;
        if (last == 'M' && long.TryParse(raw[..^1], out long mb))
            return mb * 1024L * 1024L;
        if (last == 'G' && long.TryParse(raw[..^1], out long gb))
            return gb * 1024L * 1024L * 1024L;
        return long.TryParse(raw, out long b) ? b : 0;
    }

    private static string DetectCpuModelName()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                string? fallbackHardware = null;
                foreach (string line in File.ReadLines("/proc/cpuinfo"))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0 || colon + 1 >= line.Length)
                        continue;

                    string key = line[..colon].Trim();
                    string val = line[(colon + 1)..].Trim();
                    if (val.Length == 0)
                        continue;

                    if (key.Equals("model name", StringComparison.OrdinalIgnoreCase))
                        return val;

                    if (fallbackHardware == null &&
                        (key.Equals("Hardware", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("Model", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("cpu model", StringComparison.OrdinalIgnoreCase)) &&
                        !int.TryParse(val, out _))
                    {
                        fallbackHardware = val;
                    }
                }

                if (!string.IsNullOrWhiteSpace(fallbackHardware))
                    return fallbackHardware;
            }
            else if (OperatingSystem.IsWindows())
            {
                object? regVal = Microsoft.Win32.Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                    "ProcessorNameString",
                    null);
                if (regVal is string s && !string.IsNullOrWhiteSpace(s))
                    return s.Trim();

                string? envId = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
                if (!string.IsNullOrWhiteSpace(envId))
                    return envId.Trim();
            }
        }
        catch
        {
            // Ignore metadata read errors in restricted environments.
        }

        return $"Unknown ({RuntimeInformation.ProcessArchitecture})";
    }

    /// <summary>
    /// Checks if the given thread index maps to a performance core heuristic.
    /// </summary>
    public static bool IsPerformanceCore(int threadIndex)
    {
        return threadIndex >= 0 && threadIndex < Result.PerformanceCoreCount;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        void* buffer,
        ref uint returnedLength);
}
