using System.Runtime.InteropServices;
using Legio.Core.Augurium;
using Legio.Protocol;

namespace Legio.Core.Executio;

/// <summary>
/// Cross-platform OS thread affinity pinning helper (Option B.3).
/// Uses sched_setaffinity(2) on Linux and SetThreadAffinityMask on Windows.
/// - PhysicalCoresFirst restricts background workers to the pool of primary physical-core leaders
///   (eliminating SMT sibling contention while allowing instant OS migration away from cores occupied
///   by the unpinned Primus caller thread or external processes).
/// - PinnedAllLogical pins each worker 1:1 to its dedicated preferred logical CPU.
/// Strictly 0 B GC allocation.
/// </summary>
internal static unsafe class ThreadAffinity
{
    public static void Apply(int workerId, int affinityHint)
    {
        try
        {
            Topologia topo = Mensor.Result;
            int logicalCores = Math.Max(1, topo.LogicalCoreCount);
            int physicalCores = Math.Clamp(topo.PhysicalCoreCount, 1, logicalCores);

            if (OperatingSystem.IsLinux())
            {
                byte* mask = stackalloc byte[128];
                new Span<byte>(mask, 128).Clear();

                if (affinityHint == (int)AffinityMode.PhysicalCoresFirst)
                {
                    for (int p = 0; p < physicalCores; p++)
                    {
                        int cpu = Mensor.GetPreferredCpuId(p);
                        if ((uint)cpu < 1024u)
                            mask[cpu >> 3] |= (byte)(1 << (cpu & 7));
                    }
                }
                else if (affinityHint == (int)AffinityMode.PinnedAllLogical)
                {
                    int cpu = Mensor.GetPreferredCpuId(workerId);
                    if ((uint)cpu < 1024u)
                        mask[cpu >> 3] |= (byte)(1 << (cpu & 7));
                }
                else
                {
                    int count = Math.Min(logicalCores, 1024);
                    for (int cpu = 0; cpu < count; cpu++)
                        mask[cpu >> 3] |= (byte)(1 << (cpu & 7));
                }

                LinuxSchedSetAffinity(0, 128, mask);
            }
            else if (OperatingSystem.IsWindows())
            {
                int limit = Math.Min(logicalCores, 64);
                ulong maskBits = 0UL;
                if (affinityHint == (int)AffinityMode.PhysicalCoresFirst)
                {
                    int pLimit = Math.Min(physicalCores, limit);
                    for (int p = 0; p < pLimit; p++)
                    {
                        int cpu = Mensor.GetPreferredCpuId(p);
                        if ((uint)cpu < 64u)
                            maskBits |= 1UL << cpu;
                    }

                    if (maskBits == 0UL)
                        maskBits = limit == 64 ? ulong.MaxValue : ((1UL << limit) - 1UL);
                }
                else if (affinityHint == (int)AffinityMode.PinnedAllLogical)
                {
                    int cpu = Mensor.GetPreferredCpuId(workerId) % limit;
                    maskBits = 1UL << cpu;
                }
                else
                {
                    maskBits = limit == 64 ? ulong.MaxValue : ((1UL << limit) - 1UL);
                }

                SetThreadAffinityMask(GetCurrentThread(), (nuint)maskBits);
            }
        }
        catch
        {
            // Ignore affinity failures in restricted containers / cgroups
        }
    }

    [DllImport("libc", EntryPoint = "sched_setaffinity", ExactSpelling = true)]
    private static extern int LinuxSchedSetAffinity(int pid, nuint cpusetsize, void* mask);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nuint SetThreadAffinityMask(IntPtr hThread, nuint dwThreadAffinityMask);
}
