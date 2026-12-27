using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Legio.Core.Augurium;

namespace Legio.Runner;

internal sealed unsafe class EnvironmentMonitor : IDisposable
{
    private const int PollIntervalMs = 250;
    private const int WinProcessorInformationLevel = 11;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    private struct Accumulator
    {
        public int SampleCount;
        public int BgSampleCount;
        public double BgSum;
        public double BgMax;
        public int FreqSampleCount;
        public double FreqMin;
        public double FreqSum;
        public double FreqMax;

        public void Reset()
        {
            SampleCount = 0;
            BgSampleCount = 0;
            BgSum = 0.0;
            BgMax = 0.0;
            FreqSampleCount = 0;
            FreqMin = double.MaxValue;
            FreqSum = 0.0;
            FreqMax = 0.0;
        }

        public void Add(bool hasBg, double bgPct, bool hasFreq, double freqMhz)
        {
            SampleCount++;
            if (hasBg)
            {
                BgSampleCount++;
                BgSum += bgPct;
                if (bgPct > BgMax) BgMax = bgPct;
            }
            if (hasFreq && freqMhz > 0.0)
            {
                FreqSampleCount++;
                FreqSum += freqMhz;
                if (FreqSampleCount == 1 || freqMhz < FreqMin) FreqMin = freqMhz;
                if (freqMhz > FreqMax) FreqMax = freqMhz;
            }
        }

        public readonly EnvironmentMonitoringReport ToReport(double maxNominalFreqMhz)
        {
            bool hasBg = BgSampleCount > 0;
            double bgAvg = hasBg ? BgSum / BgSampleCount : 0.0;
            double bgMax = hasBg ? BgMax : 0.0;

            bool hasFreq = FreqSampleCount > 0;
            double fMin = hasFreq ? FreqMin : 0.0;
            double fAvg = hasFreq ? FreqSum / FreqSampleCount : 0.0;
            double fMax = hasFreq ? FreqMax : 0.0;

            bool highBg = hasBg && (bgMax >= 20.0 || bgAvg >= 10.0);
            bool throttling = hasFreq && FreqSampleCount >= 4 && fMax > 0.0 &&
                              (fMin < fMax * 0.70 || (maxNominalFreqMhz > 0.0 && fAvg < maxNominalFreqMhz * 0.70));

            return new EnvironmentMonitoringReport
            {
                SampleCount = SampleCount,
                HasHostBgCpu = hasBg,
                HostBgCpuAvgPct = Math.Round(bgAvg, 2),
                HostBgCpuMaxPct = Math.Round(bgMax, 2),
                HasCpuFreq = hasFreq,
                CpuFreqMinMhz = Math.Round(fMin, 1),
                CpuFreqAvgMhz = Math.Round(fAvg, 1),
                CpuFreqMaxMhz = Math.Round(fMax, 1),
                MaxNominalFreqMhz = Math.Round(maxNominalFreqMhz, 1),
                HighBgLoadDetected = highBg,
                ThrottlingDetected = throttling
            };
        }
    }

    private readonly object _sync = new();
    private readonly int _logicalCores;
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private readonly Thread _thread;
    private readonly Speculator? _linuxSpeculator;
    private readonly IntPtr _winProcessHandle;
    private readonly string[] _linuxFreqPaths;

    private Accumulator _scope;
    private Accumulator _global;
    private double _maxNominalFreqMhz;
    private bool _hasLastBgValue;
    private double _lastBgValue;
    private long _lastBgSampleTicks;
    private readonly long _minBgTicks;

    private long _lastWinSysIdle;
    private long _lastWinSysKernel;
    private long _lastWinSysUser;
    private long _lastWinProcKernel;
    private long _lastWinProcUser;
    private bool _winBaselineValid;

    private volatile bool _isRunning;
    private bool _disposed;

    public EnvironmentMonitor(int logicalCores)
    {
        _logicalCores = Math.Max(1, logicalCores);
        _minBgTicks = Math.Max(1L, (long)(150.0 * Stopwatch.Frequency / 1000.0));
        _scope.Reset();
        _global.Reset();

        if (OperatingSystem.IsLinux())
        {
            _linuxSpeculator = new Speculator(updateIntervalMs: 150);
            _linuxFreqPaths = DiscoverLinuxFreqPaths(_logicalCores);
            _maxNominalFreqMhz = ReadLinuxNominalMaxMhz();
        }
        else
        {
            _linuxFreqPaths = [];
            if (OperatingSystem.IsWindows())
            {
                _winProcessHandle = GetCurrentProcess();
                InitWindowsCpuBaseline();
                TryReadWindowsCpuFreqMhz(out _, out double nomMhz);
                _maxNominalFreqMhz = nomMhz;
            }
        }

        _isRunning = true;
        _thread = new Thread(MonitorLoop)
        {
            Name = "Legio_EnvMonitor",
            IsBackground = true,
            Priority = ThreadPriority.Lowest
        };
        _thread.Start();
    }

    public void BeginScope()
    {
        lock (_sync)
        {
            _scope.Reset();
        }
        SampleOnce(forceBgFallback: false);
    }

    public (EnvironmentMonitoringReport Report, List<string> Warnings) EndScope()
    {
        SampleOnce(forceBgFallback: true);
        EnvironmentMonitoringReport report;
        lock (_sync)
        {
            if (_scope.BgSampleCount == 0 && _hasLastBgValue)
            {
                _scope.BgSampleCount = 1;
                _scope.BgSum = _lastBgValue;
                _scope.BgMax = _lastBgValue;
            }
            report = _scope.ToReport(_maxNominalFreqMhz);
        }

        return (report, BuildWarnings(report));
    }

    public (EnvironmentMonitoringReport Report, List<string> Warnings) GetGlobalStats()
    {
        EnvironmentMonitoringReport report;
        lock (_sync)
        {
            report = _global.ToReport(_maxNominalFreqMhz);
        }
        return (report, BuildWarnings(report));
    }

    public static List<string> BuildWarnings(EnvironmentMonitoringReport env)
    {
        var warnings = new List<string>(2);
        if (env.HighBgLoadDetected)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[WARN] High background load detected (HostBgCPU: avg {env.HostBgCpuAvgPct:F1}% / max {env.HostBgCpuMaxPct:F1}%)"));
        }
        if (env.ThrottlingDetected)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[WARN] Possible CPU frequency drop / thermal throttling detected (Clock: min {env.CpuFreqMinMhz:F0} / avg {env.CpuFreqAvgMhz:F0} / max {env.CpuFreqMaxMhz:F0} MHz)"));
        }
        return warnings;
    }

    public static string FormatEnvLine(EnvironmentMonitoringReport env, string label = "Environment Telemetry")
    {
        string bgPart = env.HasHostBgCpu
            ? string.Create(CultureInfo.InvariantCulture, $"avg {env.HostBgCpuAvgPct:F1}% / max {env.HostBgCpuMaxPct:F1}%")
            : "N/A";
        string freqPart = env.HasCpuFreq
            ? string.Create(CultureInfo.InvariantCulture, $"min {env.CpuFreqMinMhz:F0} / avg {env.CpuFreqAvgMhz:F0} / max {env.CpuFreqMaxMhz:F0} MHz")
            : "N/A";
        return $"  {label} : HostBgCPU: {bgPart} | CPU Clock: {freqPart} (samples={env.SampleCount})";
    }

    private void MonitorLoop()
    {
        while (_isRunning)
        {
            if (_stopSignal.Wait(PollIntervalMs))
                break;

            if (!_isRunning)
                break;

            SampleOnce(forceBgFallback: false);
        }
    }

    private void SampleOnce(bool forceBgFallback)
    {
        bool hasBg = false;
        double bgPct = 0.0;

        long now = Stopwatch.GetTimestamp();
        if (OperatingSystem.IsLinux() && _linuxSpeculator != null && _linuxSpeculator.HasExternalCpu)
        {
            if (now - _lastBgSampleTicks >= _minBgTicks)
            {
                _linuxSpeculator.Explorare();
                bgPct = Math.Clamp(_linuxSpeculator.ExternalCpuLoad * 100.0, 0.0, 100.0);
                _lastBgValue = bgPct;
                _hasLastBgValue = true;
                _lastBgSampleTicks = now;
                hasBg = true;
            }
            else if (forceBgFallback && _hasLastBgValue)
            {
                bgPct = _lastBgValue;
                hasBg = true;
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            if (TrySampleWindowsBgCpu(out double winBg))
            {
                bgPct = winBg;
                _lastBgValue = bgPct;
                _hasLastBgValue = true;
                _lastBgSampleTicks = now;
                hasBg = true;
            }
            else if (forceBgFallback && _hasLastBgValue)
            {
                bgPct = _lastBgValue;
                hasBg = true;
            }
        }

        bool hasFreq = false;
        double freqMhz = 0.0;
        if (OperatingSystem.IsLinux())
        {
            hasFreq = TryReadLinuxCpuFreqMhz(out freqMhz);
        }
        else if (OperatingSystem.IsWindows())
        {
            hasFreq = TryReadWindowsCpuFreqMhz(out freqMhz, out double winMaxNom);
            if (winMaxNom > _maxNominalFreqMhz)
                _maxNominalFreqMhz = winMaxNom;
        }

        lock (_sync)
        {
            _scope.Add(hasBg, bgPct, hasFreq, freqMhz);
            _global.Add(hasBg, bgPct, hasFreq, freqMhz);
        }
    }

    private static string[] DiscoverLinuxFreqPaths(int logicalCores)
    {
        var paths = new List<string>(logicalCores);
        int limit = Math.Max(logicalCores * 2, 64);
        try
        {
            for (int cpu = 0; cpu < limit && paths.Count < logicalCores; cpu++)
            {
                string path = $"/sys/devices/system/cpu/cpu{cpu}/cpufreq/scaling_cur_freq";
                if (File.Exists(path))
                    paths.Add(path);
            }
        }
        catch
        {
        }
        return paths.ToArray();
    }

    private static double ReadLinuxNominalMaxMhz()
    {
        try
        {
            string path = "/sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_max_freq";
            if (File.Exists(path) && long.TryParse(File.ReadAllText(path).AsSpan().Trim(), out long khz) && khz > 0)
                return khz / 1000.0;
        }
        catch
        {
        }
        return 0.0;
    }

    private bool TryReadLinuxCpuFreqMhz(out double maxActiveMhz)
    {
        maxActiveMhz = 0.0;
        try
        {
            if (_linuxFreqPaths.Length > 0)
            {
                long maxKhz = 0;
                for (int i = 0; i < _linuxFreqPaths.Length; i++)
                {
                    if (long.TryParse(File.ReadAllText(_linuxFreqPaths[i]).AsSpan().Trim(), out long khz) && khz > maxKhz)
                        maxKhz = khz;
                }
                if (maxKhz > 0)
                {
                    maxActiveMhz = maxKhz / 1000.0;
                    return true;
                }
            }

            if (File.Exists("/proc/cpuinfo"))
            {
                double maxMhz = 0.0;
                foreach (string line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (!line.StartsWith("cpu MHz", StringComparison.OrdinalIgnoreCase))
                        continue;

                    int colon = line.IndexOf(':');
                    if (colon >= 0 && double.TryParse(line.AsSpan(colon + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mhz) && mhz > maxMhz)
                        maxMhz = mhz;
                }
                if (maxMhz > 0.0)
                {
                    maxActiveMhz = maxMhz;
                    return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private void InitWindowsCpuBaseline()
    {
        try
        {
            if (GetSystemTimes(out long idle, out long kernel, out long user) &&
                GetProcessTimes(_winProcessHandle, out _, out _, out long pKernel, out long pUser))
            {
                _lastWinSysIdle = idle;
                _lastWinSysKernel = kernel;
                _lastWinSysUser = user;
                _lastWinProcKernel = pKernel;
                _lastWinProcUser = pUser;
                _winBaselineValid = true;
            }
        }
        catch
        {
        }
    }

    private bool TrySampleWindowsBgCpu(out double bgCpuPct)
    {
        bgCpuPct = 0.0;
        try
        {
            if (!GetSystemTimes(out long idle, out long kernel, out long user) ||
                !GetProcessTimes(_winProcessHandle, out _, out _, out long pKernel, out long pUser))
                return false;

            if (!_winBaselineValid)
            {
                _lastWinSysIdle = idle;
                _lastWinSysKernel = kernel;
                _lastWinSysUser = user;
                _lastWinProcKernel = pKernel;
                _lastWinProcUser = pUser;
                _winBaselineValid = true;
                return false;
            }

            long dIdle = idle - _lastWinSysIdle;
            long dKernel = kernel - _lastWinSysKernel;
            long dUser = user - _lastWinSysUser;
            long dProc = (pKernel - _lastWinProcKernel) + (pUser - _lastWinProcUser);

            _lastWinSysIdle = idle;
            _lastWinSysKernel = kernel;
            _lastWinSysUser = user;
            _lastWinProcKernel = pKernel;
            _lastWinProcUser = pUser;

            long dTotal = dKernel + dUser;
            if (dTotal <= 0 || dIdle < 0)
                return false;

            long dSysBusy = dTotal > dIdle ? dTotal - dIdle : 0;
            long clampedProc = dProc > 0 ? Math.Min(dSysBusy, dProc) : 0;
            double ratio = (double)(dSysBusy - clampedProc) / dTotal;
            bgCpuPct = Math.Clamp(ratio, 0.0, 1.0) * 100.0;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryReadWindowsCpuFreqMhz(out double maxCurrentMhz, out double maxNominalMhz)
    {
        maxCurrentMhz = 0.0;
        maxNominalMhz = 0.0;
        try
        {
            int entrySize = sizeof(ProcessorPowerInformation);
            uint bufSize = (uint)(_logicalCores * entrySize);
            byte[] buffer = new byte[bufSize];
            fixed (byte* ptr = buffer)
            {
                int status = CallNtPowerInformation(WinProcessorInformationLevel, null, 0, ptr, bufSize);
                if (status != 0)
                    return false;

                var info = (ProcessorPowerInformation*)ptr;
                uint curMax = 0;
                uint nomMax = 0;
                for (int i = 0; i < _logicalCores; i++)
                {
                    if (info[i].CurrentMhz > curMax) curMax = info[i].CurrentMhz;
                    if (info[i].MaxMhz > nomMax) nomMax = info[i].MaxMhz;
                }

                maxNominalMhz = nomMax;
                if (curMax > 0)
                {
                    maxCurrentMhz = curMax;
                    return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isRunning = false;
        _stopSignal.Set();
        if (_thread.IsAlive)
            _thread.Join(2000);
        _stopSignal.Dispose();
        _linuxSpeculator?.Dispose();
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern int CallNtPowerInformation(
        int informationLevel,
        void* inputBuffer,
        uint inputBufferLength,
        void* outputBuffer,
        uint outputBufferLength);
}
