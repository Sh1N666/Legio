using System.Collections.Concurrent;

namespace Legio.Benchmark.Simulations;

/// <summary>
/// Standardized .NET scheduler baselines for scientific comparison against Legio:
///   1. Parallel.For      — TPL index-range loop scheduler
///   2. Parallel.ForEach  — TPL dynamic range-stealing OrderablePartitioner (Partitioner.Create)
///   3. TPL.TaskDag       — Explicit Task.Run / Task.WaitAll DAG graph on TaskScheduler.Default
///   4. ThreadPool.Queue  — Low-level ThreadPool.UnsafeQueueUserWorkItem (IThreadPoolWorkItem) work queue
/// </summary>
public static class BaselineSchedulers
{
    public static readonly int LogicalCores = Math.Max(1, Environment.ProcessorCount);

    public static readonly ParallelOptions ParallelOpts = new()
    {
        MaxDegreeOfParallelism = LogicalCores
    };

    [ThreadStatic]
    private static AutoResetEvent? t_threadPoolGate;

    public static void ForChunked(int count, int chunkSize, Action<int, int> kernel)
    {
        if (count <= 0) return;
        int chunk = Math.Max(1, chunkSize);
        int blocks = (count + chunk - 1) / chunk;
        Parallel.For(0, blocks, ParallelOpts, b =>
        {
            int start = b * chunk;
            int len = Math.Min(chunk, count - start);
            kernel(start, len);
        });
    }

    public static void ForEachPartitioned(int count, Action<int, int> kernel)
    {
        if (count <= 0) return;
        OrderablePartitioner<Tuple<int, int>> partitioner = Partitioner.Create(0, count);
        Parallel.ForEach(partitioner, ParallelOpts, range =>
        {
            kernel(range.Item1, range.Item2 - range.Item1);
        });
    }

    public static void RunTaskPhase(int count, Action<int, int> kernel)
    {
        if (count <= 0) return;
        int taskCount = ComputeTaskCount(count);
        if (taskCount <= 1)
        {
            kernel(0, count);
            return;
        }

        var tasks = new Task[taskCount];
        FillTasks(tasks, 0, taskCount, count, kernel);
        Task.WaitAll(tasks);
    }

    public static void RunTaskPhase(
        int countA, Action<int, int> kernelA,
        int countB, Action<int, int> kernelB)
    {
        int tasksA = ComputeTaskCount(countA);
        int tasksB = ComputeTaskCount(countB);
        int total = tasksA + tasksB;
        if (total == 0) return;

        var tasks = new Task[total];
        int offset = FillTasks(tasks, 0, tasksA, countA, kernelA);
        FillTasks(tasks, offset, tasksB, countB, kernelB);
        Task.WaitAll(tasks);
    }

    public static void RunTaskPhase(
        int countA, Action<int, int> kernelA,
        int countB, Action<int, int> kernelB,
        int countC, Action<int, int> kernelC)
    {
        int tasksA = ComputeTaskCount(countA);
        int tasksB = ComputeTaskCount(countB);
        int tasksC = ComputeTaskCount(countC);
        int total = tasksA + tasksB + tasksC;
        if (total == 0) return;

        var tasks = new Task[total];
        int offset = FillTasks(tasks, 0, tasksA, countA, kernelA);
        offset = FillTasks(tasks, offset, tasksB, countB, kernelB);
        FillTasks(tasks, offset, tasksC, countC, kernelC);
        Task.WaitAll(tasks);
    }

    public static void RunThreadPoolPhase(int count, Action<int, int> kernel)
    {
        if (count <= 0) return;
        int chunks = ComputeTaskCount(count);
        if (chunks <= 1)
        {
            kernel(0, count);
            return;
        }

        AutoResetEvent gate = t_threadPoolGate ??= new AutoResetEvent(false);
        var latch = new ThreadPoolPhaseLatch(chunks, gate);
        EnqueueThreadPoolChunks(chunks, count, kernel, latch);
        gate.WaitOne();
        latch.RethrowIfFaulted();
    }

    public static void RunThreadPoolPhase(
        int countA, Action<int, int> kernelA,
        int countB, Action<int, int> kernelB)
    {
        int chunksA = ComputeTaskCount(countA);
        int chunksB = ComputeTaskCount(countB);
        int total = chunksA + chunksB;
        if (total == 0) return;

        AutoResetEvent gate = t_threadPoolGate ??= new AutoResetEvent(false);
        var latch = new ThreadPoolPhaseLatch(total, gate);
        EnqueueThreadPoolChunks(chunksA, countA, kernelA, latch);
        EnqueueThreadPoolChunks(chunksB, countB, kernelB, latch);
        gate.WaitOne();
        latch.RethrowIfFaulted();
    }

    public static void RunThreadPoolPhase(
        int countA, Action<int, int> kernelA,
        int countB, Action<int, int> kernelB,
        int countC, Action<int, int> kernelC)
    {
        int chunksA = ComputeTaskCount(countA);
        int chunksB = ComputeTaskCount(countB);
        int chunksC = ComputeTaskCount(countC);
        int total = chunksA + chunksB + chunksC;
        if (total == 0) return;

        AutoResetEvent gate = t_threadPoolGate ??= new AutoResetEvent(false);
        var latch = new ThreadPoolPhaseLatch(total, gate);
        EnqueueThreadPoolChunks(chunksA, countA, kernelA, latch);
        EnqueueThreadPoolChunks(chunksB, countB, kernelB, latch);
        EnqueueThreadPoolChunks(chunksC, countC, kernelC, latch);
        gate.WaitOne();
        latch.RethrowIfFaulted();
    }

    private static int ComputeTaskCount(int itemCount)
    {
        if (itemCount <= 0) return 0;
        if (itemCount < 192) return 1;
        return Math.Min(itemCount, LogicalCores * 4);
    }

    private static int FillTasks(Task[] dst, int dstOffset, int taskCount, int itemCount, Action<int, int> kernel)
    {
        if (taskCount <= 0) return dstOffset;
        int baseLen = itemCount / taskCount;
        int rem = itemCount % taskCount;

        for (int t = 0; t < taskCount; t++)
        {
            int start = t * baseLen + Math.Min(t, rem);
            int len = baseLen + (t < rem ? 1 : 0);
            dst[dstOffset + t] = Task.Run(() => kernel(start, len));
        }

        return dstOffset + taskCount;
    }

    private static void EnqueueThreadPoolChunks(
        int chunkCount,
        int itemCount,
        Action<int, int> kernel,
        ThreadPoolPhaseLatch latch)
    {
        if (chunkCount <= 0) return;
        int baseLen = itemCount / chunkCount;
        int rem = itemCount % chunkCount;

        for (int c = 0; c < chunkCount; c++)
        {
            int start = c * baseLen + Math.Min(c, rem);
            int len = baseLen + (c < rem ? 1 : 0);
            var workItem = new ThreadPoolRangeWorkItem(kernel, start, len, latch);
            ThreadPool.UnsafeQueueUserWorkItem(workItem, preferLocal: true);
        }
    }

    private sealed class ThreadPoolPhaseLatch(int remaining, AutoResetEvent gate)
    {
        private int _remaining = remaining;
        private Exception? _error;

        public void CompleteOne(Exception? ex)
        {
            if (ex != null)
                Interlocked.CompareExchange(ref _error, ex, null);

            if (Interlocked.Decrement(ref _remaining) == 0)
                gate.Set();
        }

        public void RethrowIfFaulted()
        {
            Exception? ex = Volatile.Read(ref _error);
            if (ex != null)
                throw new AggregateException("ThreadPool work item faulted.", ex);
        }
    }

    private sealed class ThreadPoolRangeWorkItem(
        Action<int, int> kernel,
        int start,
        int length,
        ThreadPoolPhaseLatch latch) : IThreadPoolWorkItem
    {
        public void Execute()
        {
            Exception? err = null;
            try
            {
                kernel(start, length);
            }
            catch (Exception ex)
            {
                err = ex;
            }
            finally
            {
                latch.CompleteOne(err);
            }
        }
    }
}
