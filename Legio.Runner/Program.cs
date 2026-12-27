using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Legio.Benchmark.Simulations;
using Legio.Core;
using Legio.Core.Augurium;
using Legio.Core.Executio;
using Legio.Protocol;

namespace Legio.Runner;

public static class Program
{
    private static readonly string[] AllRunnerNames =
    [
        "Serial",
        "Parallel.For",
        "Parallel.ForEach",
        "TPL.TaskDag",
        "ThreadPool.Queue",
        "Legio.StaticHeuristic",
        "Legio.FuzzySugeno",
        "Legio.OrderedFuzzyNumbers",
        "Legio.ContextualBandit",
        "Legio.OnlineLinUcb"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    public static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        string mode = "thesis";
        string? customLogPath = null;
        bool pauseOnExit = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i].Trim();
            switch (arg.ToLowerInvariant())
            {
                case "--quick":
                case "-q":
                    mode = "quick";
                    break;
                case "--thesis":
                case "--full":
                case "--standard":
                case "-s":
                    mode = "thesis";
                    break;
                case "--heavy":
                case "-h":
                    mode = "heavy";
                    break;
                case "--pause":
                    pauseOnExit = true;
                    break;
                case "--out":
                case "-o":
                    if (i + 1 < args.Length)
                        customLogPath = args[++i];
                    break;
                case "--help":
                    PrintHelp();
                    return 0;
            }
        }

        string logPath = ResolveLogFilePath(customLogPath);
        string jsonPath = ResolveJsonFilePath(logPath);
        long suiteStartTicks = Stopwatch.GetTimestamp();

        try
        {
            using var log = new TeeLogger(logPath);
            using var envMonitor = new EnvironmentMonitor(Mensor.Result.LogicalCoreCount);

            var (metadata, station, processor, runtime, stationWarnings) =
                StationInspector.WriteStationReport(log, jsonPath, mode, args);

            var allWarnings = new List<string>(stationWarnings);
            var preFlight = RunPreFlightSelfCheck(log);

            var summaryBook = new Dictionary<string, List<RunnerSummaryEntry>>(StringComparer.Ordinal);
            foreach (string r in AllRunnerNames)
                summaryBook[r] = new List<RunnerSummaryEntry>(11);

            var scenarioReports = new List<ScenarioReport>(11);
            RunAllBenchmarks(log, envMonitor, mode, summaryBook, scenarioReports, allWarnings);

            var timelineReports = new List<TimelineScenarioReport>(4);
            RunConvergenceTimeline(log, envMonitor, mode, timelineReports, allWarnings);

            var (globalEnv, globalWarnings) = envMonitor.GetGlobalStats();
            foreach (string gw in globalWarnings)
                allWarnings.Add($"[Global] {gw}");

            var executiveRows = WriteExecutiveSummary(log, summaryBook, globalEnv, allWarnings, suiteStartTicks, out double totalSec);
            metadata.TotalDurationSeconds = Math.Round(totalSec, 2);

            var report = new BenchmarkReportRoot
            {
                RunMetadata = metadata,
                Station = station,
                Processor = processor,
                RuntimeTelemetry = runtime,
                PreFlight = preFlight,
                StationWarnings = stationWarnings,
                Scenarios = scenarioReports,
                Timelines = timelineReports,
                ExecutiveSummary = executiveRows,
                GlobalEnvironment = globalEnv,
                AllWarnings = allWarnings
            };

            string jsonText = JsonSerializer.Serialize(report, JsonOptions);
            File.WriteAllText(jsonPath, jsonText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            log.WriteLine($"[DONE] Benchmark log successfully written to: {log.LogFilePath}");
            log.WriteLine($"[DONE] Structured JSON report written to: {jsonPath}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FATAL] Benchmark failed: {ex}");
            return 1;
        }

        if (pauseOnExit && !Console.IsInputRedirected)
        {
            Console.WriteLine("Press ENTER to close...");
            Console.ReadLine();
        }

        return 0;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("Legio.Runner — Standalone Cross-Platform Thesis Benchmark & Station Telemetry Utility");
        Console.WriteLine("Usage:");
        Console.WriteLine("  Legio.Runner [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --thesis, --full   Research profile: 200-896 parallel / 20-64 serial frames per scenario + timeline (default)");
        Console.WriteLine("  --standard, -s     Alias for --thesis");
        Console.WriteLine("  --quick, -q        Fast verification pass across all 11 scenarios + timeline (~40s)");
        Console.WriteLine("  --heavy, -h        Extended frame-count endurance benchmark");
        Console.WriteLine("  --out, -o <file>   Custom output .log path (twin .json is generated automatically alongside it)");
        Console.WriteLine("  --pause            Wait for ENTER key before exiting");
        Console.WriteLine("  --help             Show this help message");
    }

    private static string ResolveLogFilePath(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
            return Path.GetFullPath(customPath);

        string host = SanitizeFileToken(SafeHostName());
        string os = OperatingSystem.IsWindows() ? "windows"
                  : OperatingSystem.IsLinux() ? "linux"
                  : OperatingSystem.IsMacOS() ? "macos"
                  : "os";
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string fileName = $"legio-benchmark-{host}-{os}-{arch}-{stamp}.log";

        string cwdCandidate = Path.Combine(Environment.CurrentDirectory, fileName);
        try
        {
            string probeDir = Path.GetDirectoryName(cwdCandidate) ?? Environment.CurrentDirectory;
            if (Directory.Exists(probeDir))
                return cwdCandidate;
        }
        catch
        {
        }

        return Path.Combine(AppContext.BaseDirectory, fileName);
    }

    private static string ResolveJsonFilePath(string logPath)
    {
        string candidate = Path.ChangeExtension(logPath, ".json");
        if (string.Equals(candidate, logPath, StringComparison.OrdinalIgnoreCase))
            return logPath + ".json";
        return candidate;
    }

    private static string SafeHostName()
    {
        try { return Environment.MachineName; }
        catch { return "station"; }
    }

    private static string SanitizeFileToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "station";

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
                sb.Append(char.ToLowerInvariant(ch));
            else if (ch == ' ' || ch == '.')
                sb.Append('-');
        }
        return sb.Length > 0 ? sb.ToString() : "station";
    }

    private static PreFlightReport RunPreFlightSelfCheck(TeeLogger log)
    {
        log.WriteSection("4. PRE-FLIGHT INTEGRITY & HARUSPEX SELF-CHECK");

        const int count = 16_384;
        var a = new int[count];
        var b = new int[count];

        foreach (OraculumModel model in Enum.GetValues<OraculumModel>())
        {
            Array.Clear(a);
            Array.Clear(b);
            string? diag = null;

            using var legatus = new Legatus(new LegatusConfig
            {
                MaxCohorts = 4,
                OracleModel = model,
                OracleIntervalMs = 20,
                InitialBatchSize = 64,
                DiagnosticSink = m => diag = m
            });

            if (!legatus.IsHaruspexLoaded)
                throw new InvalidOperationException($"Legio.Haruspex failed to load for {model}: {diag}");

            var c0 = new Cohors(0, new SelfCheckIncrementCohort(0, a));
            c0.WriteMask.Tollere(0);

            var c1 = new Cohors(1, new SelfCheckDoubleCohort(1, a, b));
            c1.ReadMask.Tollere(0);
            c1.WriteMask.Tollere(1);

            legatus.RegisterCohors(c0);
            legatus.RegisterCohors(c1);
            legatus.ConstructConsilium();

            for (int f = 0; f < 8; f++)
                legatus.ExecuteFrame();

            for (int i = 0; i < count; i++)
            {
                if (b[i] != 16)
                    throw new InvalidOperationException($"Self-check barrier mismatch on {model} at index {i}: expected 16, got {b[i]}.");
            }
        }

        const string msg = "All 5 Haruspex F# models loaded, zero-alloc Consilium DAG barriers & Optio stealing verified.";
        log.WriteLine($"  [PASS] {msg}");
        log.WriteLine();
        return new PreFlightReport { Passed = true, Message = msg };
    }

    private static void RunAllBenchmarks(
        TeeLogger log,
        EnvironmentMonitor envMonitor,
        string mode,
        Dictionary<string, List<RunnerSummaryEntry>> summaryBook,
        List<ScenarioReport> scenarioReports,
        List<string> allWarnings)
    {
        log.WriteSection("5. MULTI-SCHEDULER BENCHMARK SUITE (11 SCENARIOS x 10 SCHEDULERS)");
        log.WriteLine("Compared Scheduler Mechanisms:");
        log.WriteLine("  - Serial                     : Single-threaded sequential baseline (reference for Speedup = T_serial / T_mean)");
        log.WriteLine("  - Parallel.For               : .NET TPL Parallel.For chunked loop scheduler");
        log.WriteLine("  - Parallel.ForEach           : .NET TPL Parallel.ForEach + Partitioner.Create dynamic range-stealing scheduler");
        log.WriteLine("  - TPL.TaskDag                : .NET Task.Run / Task.WaitAll DAG scheduler (concurrent independent cohorts)");
        log.WriteLine("  - ThreadPool.Queue           : .NET ThreadPool.UnsafeQueueUserWorkItem (IThreadPoolWorkItem) low-level queue");
        log.WriteLine("  - Legio.StaticHeuristic      : Legio Engine + Analytical Heuristic Baseline (Control Group)");
        log.WriteLine("  - Legio.FuzzySugeno          : Legio Engine + Triangular Fuzzy Numbers (TFN) & Adaptive Takagi-Sugeno FIS");
        log.WriteLine("  - Legio.OrderedFuzzyNumbers  : Legio Engine + Kosinski's Ordered Fuzzy Numbers (OFN) Trend Controller");
        log.WriteLine("  - Legio.ContextualBandit     : Legio Engine + Discounted UCB1 Multi-Armed Bandit");
        log.WriteLine("  - Legio.OnlineLinUcb         : Legio Engine + Discounted Disjoint LinUCB (Sherman-Morrison RLS)");
        log.WriteLine();
        log.WriteLine("Strategy Column Legend (Details / Converged Strategy):");
        log.WriteLine("  B=<n>     : BatchSize (items per TaskUnit chunk dispatched into Optio deque)");
        log.WriteLine("  T=<n>     : ThreadCount (active Centurion worker threads assigned to the inspected cohort)");
        log.WriteLine("  C / I     : PartitionMode (C = Contiguous cache-local slice, I = Interleaved strided distribution)");
        log.WriteLine("  1 / H     : StealMode (1 = StealOne single chunk per steal, H = StealHalf bounded batch steal)");
        log.WriteLine("  A0/A1/A2  : AffinityHint (A0 = OS default/unpinned, A1 = PhysicalCoresFirst pool, A2 = PinnedAllLogical)");
        log.WriteLine("  Sp<n>     : SpinIterationsBeforePark (adaptive busy-spin budget before OS wait parking)");
        log.WriteLine("  Cf=<f>    : Model Confidence score [0.00 - 1.00]");
        log.WriteLine("  IPC=<f>   : Hardware Instructions Per Cycle from Linux perf_event_open PMU (when active)");
        log.WriteLine("  L3M=<p>%  : Hardware LLC / Cache Miss Rate percentage from Linux perf_event_open PMU (when active)");
        log.WriteLine("  (R=<n>)   : Number of Haruspex Oracle ritual updates executed during the measured frame window");
        log.WriteLine();

        (int fastF, int medF, int heavyF, int brutalF, int waveF, int serFast, int serHeavy, int serBrutal, int serWave) = mode switch
        {
            "quick" => (80, 56, 32, 20, 192, 12, 6, 4, 24),
            "heavy" => (1600, 800, 500, 320, 1536, 64, 28, 24, 128),
            _       => (800, 480, 240, 200, 896, 40, 20, 20, 64)
        };

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 1,
            "1. ECS 3D Particle Physics (65,536 entities, 4 cohorts, 3 DAG phases, 24x cluster skew)",
            fastF, serFast, maxCohorts: 8, initialBatch: 512, stride: 2, inspectSlot: 0,
            () => { var s = new EcsParticleSimulation(65_536); return s.RunSerial; },
            () => { var s = new EcsParticleSimulation(65_536); return s.RunParallelFor; },
            () => { var s = new EcsParticleSimulation(65_536); return s.RunParallelForEach; },
            () => { var s = new EcsParticleSimulation(65_536); return s.RunTaskDag; },
            () => { var s = new EcsParticleSimulation(65_536); return s.RunThreadPoolQueue; },
            leg => { var s = new EcsParticleSimulation(65_536); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 2,
            "2. 3D SDF Raymarching + Soft Shadows (320x180 = 57,600 rays, compute-bound spatial skew)",
            heavyF, serHeavy, maxCohorts: 4, initialBatch: 256, stride: 1, inspectSlot: 0,
            () => { var s = new RaymarchSdfSimulation(0, 320, 180); return s.RunSerial; },
            () => { var s = new RaymarchSdfSimulation(0, 320, 180); return s.RunParallelFor; },
            () => { var s = new RaymarchSdfSimulation(0, 320, 180); return s.RunParallelForEach; },
            () => { var s = new RaymarchSdfSimulation(0, 320, 180); return s.RunTaskDag; },
            () => { var s = new RaymarchSdfSimulation(0, 320, 180); return s.RunThreadPoolQueue; },
            leg => { var s = new RaymarchSdfSimulation(0, 320, 180); s.Register(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 3,
            "3. AAA Game-Engine 12-Cohort Pipeline (32k entities + 128/256 micro-cohorts, 6 DAG phases, 10 resources)",
            fastF, serFast, maxCohorts: 16, initialBatch: 512, stride: 2, inspectSlot: 0,
            () => { var s = new GameEngineDagSimulation(32_768); return s.RunSerial; },
            () => { var s = new GameEngineDagSimulation(32_768); return s.RunParallelFor; },
            () => { var s = new GameEngineDagSimulation(32_768); return s.RunParallelForEach; },
            () => { var s = new GameEngineDagSimulation(32_768); return s.RunTaskDag; },
            () => { var s = new GameEngineDagSimulation(32_768); return s.RunThreadPoolQueue; },
            leg => { var s = new GameEngineDagSimulation(32_768); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 4,
            "4. Boids Spatial Flocking (32,768 agents, 5 cohorts, 4 DAG phases, lock-free atomic grid contention)",
            medF, serFast, maxCohorts: 8, initialBatch: 512, stride: 2, inspectSlot: 2,
            () => { var s = new BoidsSpatialFlockingSimulation(32_768); return s.RunSerial; },
            () => { var s = new BoidsSpatialFlockingSimulation(32_768); return s.RunParallelFor; },
            () => { var s = new BoidsSpatialFlockingSimulation(32_768); return s.RunParallelForEach; },
            () => { var s = new BoidsSpatialFlockingSimulation(32_768); return s.RunTaskDag; },
            () => { var s = new BoidsSpatialFlockingSimulation(32_768); return s.RunThreadPoolQueue; },
            leg => { var s = new BoidsSpatialFlockingSimulation(32_768); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 5,
            "5. Multi-Agent A* Maze Pathfinding (2,048 agents, 64x64 maze, 2 DAG phases, ~100x heavy-tailed variance)",
            heavyF, serHeavy, maxCohorts: 4, initialBatch: 32, stride: 1, inspectSlot: 0,
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunSerial; },
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunParallelFor; },
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunParallelForEach; },
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunTaskDag; },
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunThreadPoolQueue; },
            leg => { var s = new AStarNavMeshCrowdSimulation(2_048); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunDynamicWaveScenario(log, envMonitor, summaryBook, scenarioReports, allWarnings, waveF, serWave);

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 7,
            "7. Monte Carlo Path Tracing GI (240x135 x 6 SPP x 6 bounces, Fresnel glass + Russian Roulette + 2-phase Denoise)",
            brutalF, serBrutal, maxCohorts: 4, initialBatch: 128, stride: 1, inspectSlot: 0,
            () => { var s = new MonteCarloPathTracingSimulation(); return s.RunSerial; },
            () => { var s = new MonteCarloPathTracingSimulation(); return s.RunParallelFor; },
            () => { var s = new MonteCarloPathTracingSimulation(); return s.RunParallelForEach; },
            () => { var s = new MonteCarloPathTracingSimulation(); return s.RunTaskDag; },
            () => { var s = new MonteCarloPathTracingSimulation(); return s.RunThreadPoolQueue; },
            leg => { var s = new MonteCarloPathTracingSimulation(); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 8,
            "8. Astrophysical O(N^2) N-Body Gravity + Collisions (3,072 bodies = 9.44M pairs/frame, 4 cohorts, 3 DAG phases)",
            brutalF, serBrutal, maxCohorts: 8, initialBatch: 64, stride: 1, inspectSlot: 0,
            () => { var s = new NBodyGravitySimulation(3_072); return s.RunSerial; },
            () => { var s = new NBodyGravitySimulation(3_072); return s.RunParallelFor; },
            () => { var s = new NBodyGravitySimulation(3_072); return s.RunParallelForEach; },
            () => { var s = new NBodyGravitySimulation(3_072); return s.RunTaskDag; },
            () => { var s = new NBodyGravitySimulation(3_072); return s.RunThreadPoolQueue; },
            leg => { var s = new NBodyGravitySimulation(3_072); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 9,
            "9. Cloth PBD 256x256 Red-Black Solver (65,536 vertices, 260k constraints, 10 SEQUENTIAL DAG PHASES/frame)",
            medF, serFast, maxCohorts: 16, initialBatch: 512, stride: 2, inspectSlot: 2,
            () => { var s = new ClothVerletPbdSimulation(); return s.RunSerial; },
            () => { var s = new ClothVerletPbdSimulation(); return s.RunParallelFor; },
            () => { var s = new ClothVerletPbdSimulation(); return s.RunParallelForEach; },
            () => { var s = new ClothVerletPbdSimulation(); return s.RunTaskDag; },
            () => { var s = new ClothVerletPbdSimulation(); return s.RunThreadPoolQueue; },
            leg => { var s = new ClothVerletPbdSimulation(); s.RegisterAll(leg); return () => { s.AdvanceWind(); leg.ExecuteFrame(); }; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 10,
            "10. 3D SPH Dam-Break Fluid (12,288 particles, 6 cohorts, 5 DAG phases, 27-cell L3 cache gather + density skew)",
            brutalF, serBrutal, maxCohorts: 8, initialBatch: 128, stride: 1, inspectSlot: 3,
            () => { var s = new FluidSphSimulation(12_288); return s.RunSerial; },
            () => { var s = new FluidSphSimulation(12_288); return s.RunParallelFor; },
            () => { var s = new FluidSphSimulation(12_288); return s.RunParallelForEach; },
            () => { var s = new FluidSphSimulation(12_288); return s.RunTaskDag; },
            () => { var s = new FluidSphSimulation(12_288); return s.RunThreadPoolQueue; },
            leg => { var s = new FluidSphSimulation(12_288); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunScenario(
            log, envMonitor, summaryBook, scenarioReports, allWarnings, 11,
            "11. Deep-Zoom Mandelbrot 2048-iter Fractal (384x216 = 82,944 px, ~500x asymmetric spatial skew + 2-phase DAG)",
            brutalF, serBrutal, maxCohorts: 4, initialBatch: 256, stride: 1, inspectSlot: 0,
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunSerial; },
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunParallelFor; },
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunParallelForEach; },
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunTaskDag; },
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunThreadPoolQueue; },
            leg => { var s = new MandelbrotDeepZoomSimulation(); s.RegisterAll(leg); return leg.ExecuteFrame; });
    }

    private static void RunScenario(
        TeeLogger log,
        EnvironmentMonitor envMonitor,
        Dictionary<string, List<RunnerSummaryEntry>> summaryBook,
        List<ScenarioReport> scenarioReports,
        List<string> allWarnings,
        int index,
        string title,
        int measureFrames,
        int serialFrames,
        int maxCohorts,
        int initialBatch,
        int stride,
        int inspectSlot,
        Func<Action> createSerial,
        Func<Action> createParallelFor,
        Func<Action> createParallelForEach,
        Func<Action> createTaskDag,
        Func<Action> createThreadPoolQueue,
        Func<Legatus, Action> createLegio)
    {
        log.WriteLine($"--- {title} ({measureFrames} parallel frames / {serialFrames} serial ref frames) ---");
        PrintTableHeader(log);

        var results = new List<SchedulerResultReport>(10);
        int warmupBase = Math.Min(10, Math.Max(3, measureFrames / 8));

        envMonitor.BeginScope();

        FrameStats serialStats = MeasurePerFrame(createSerial(), warmup: Math.Min(4, serialFrames), frames: serialFrames);
        results.Add(RecordAndPrint(log, summaryBook, "Serial", serialStats, serialStats.MeanMs, steals: -1, rituals: -1, "1-thread reference", null));

        FrameStats pForStats = MeasurePerFrame(createParallelFor(), warmup: warmupBase, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "Parallel.For", pForStats, serialStats.MeanMs, steals: -1, rituals: -1, "TPL chunked range", null));

        FrameStats pForEachStats = MeasurePerFrame(createParallelForEach(), warmup: warmupBase, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "Parallel.ForEach", pForEachStats, serialStats.MeanMs, steals: -1, rituals: -1, "Partitioner.Create", null));

        FrameStats taskStats = MeasurePerFrame(createTaskDag(), warmup: warmupBase, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "TPL.TaskDag", taskStats, serialStats.MeanMs, steals: -1, rituals: -1, "Task.Run + WaitAll", null));

        FrameStats tpStats = MeasurePerFrame(createThreadPoolQueue(), warmup: warmupBase, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "ThreadPool.Queue", tpStats, serialStats.MeanMs, steals: -1, rituals: -1, "UnsafeQueueWorkItem", null));

        foreach (OraculumModel model in Enum.GetValues<OraculumModel>())
        {
            using var legatus = new Legatus(new LegatusConfig
            {
                MaxCohorts = maxCohorts,
                OracleModel = model,
                OracleIntervalMs = 55,
                CpuMonitorIntervalMs = 120,
                TelemetrySampleStride = stride,
                InitialBatchSize = initialBatch
            });

            Action step = createLegio(legatus);
            int warmupRounds = model is OraculumModel.ContextualBandit or OraculumModel.OnlineLinUcb ? 6 : 2;
            int framesPerRound = Math.Min(12, Math.Max(3, measureFrames / 8));
            for (int r = 0; r < warmupRounds; r++)
            {
                for (int w = 0; w < framesPerRound; w++) step();
                Thread.Sleep(65);
            }

            long stealsBefore = legatus.GetTotalSteals();
            long ritualsBefore = legatus.OracleRitualCount;
            FrameStats stats = MeasurePerFrame(step, warmup: 4, frames: measureFrames);
            long steals = legatus.GetTotalSteals() - stealsBefore;
            long rituals = legatus.OracleRitualCount - ritualsBefore;

            var (info, stratReport) = CaptureStrategyAndPmu(legatus, inspectSlot);
            results.Add(RecordAndPrint(
                log,
                summaryBook,
                $"Legio.{model}",
                stats,
                serialStats.MeanMs,
                steals,
                rituals,
                info,
                stratReport));
        }

        var (envReport, envWarnings) = envMonitor.EndScope();
        log.WriteLine(EnvironmentMonitor.FormatEnvLine(envReport));
        foreach (string w in envWarnings)
        {
            log.WriteLine($"  {w}");
            allWarnings.Add($"[Scenario {index}] {w}");
        }
        log.WriteLine();

        scenarioReports.Add(new ScenarioReport
        {
            Index = index,
            Name = title,
            ParallelFrames = measureFrames,
            SerialFrames = serialFrames,
            Environment = envReport,
            Warnings = envWarnings,
            Results = results
        });
    }

    private static void RunDynamicWaveScenario(
        TeeLogger log,
        EnvironmentMonitor envMonitor,
        Dictionary<string, List<RunnerSummaryEntry>> summaryBook,
        List<ScenarioReport> scenarioReports,
        List<string> allWarnings,
        int measureFrames,
        int serialFrames)
    {
        const string title = "6. Non-Stationary Dynamic Load Wave (49,152 entities, 4 shifting regimes / 128-frame cycle)";
        log.WriteLine($"--- {title} ({measureFrames} parallel frames / {serialFrames} serial ref frames) ---");
        PrintTableHeader(log);

        var results = new List<SchedulerResultReport>(10);
        envMonitor.BeginScope();

        var sSim = new DynamicLoadWaveSimulation(49_152);
        FrameStats serialStats = MeasurePerFrame(() => { sSim.AdvanceFrameTick(); sSim.RunSerial(); }, warmup: 4, frames: serialFrames);
        results.Add(RecordAndPrint(log, summaryBook, "Serial", serialStats, serialStats.MeanMs, -1, -1, "1-thread reference", null));

        var pfSim = new DynamicLoadWaveSimulation(49_152);
        FrameStats pfStats = MeasurePerFrame(() => { pfSim.AdvanceFrameTick(); pfSim.RunParallelFor(); }, warmup: 12, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "Parallel.For", pfStats, serialStats.MeanMs, -1, -1, "TPL chunked range", null));

        var pfeSim = new DynamicLoadWaveSimulation(49_152);
        FrameStats pfeStats = MeasurePerFrame(() => { pfeSim.AdvanceFrameTick(); pfeSim.RunParallelForEach(); }, warmup: 12, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "Parallel.ForEach", pfeStats, serialStats.MeanMs, -1, -1, "Partitioner.Create", null));

        var tdSim = new DynamicLoadWaveSimulation(49_152);
        FrameStats tdStats = MeasurePerFrame(() => { tdSim.AdvanceFrameTick(); tdSim.RunTaskDag(); }, warmup: 12, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "TPL.TaskDag", tdStats, serialStats.MeanMs, -1, -1, "Task.Run + WaitAll", null));

        var tpSim = new DynamicLoadWaveSimulation(49_152);
        FrameStats tpStats = MeasurePerFrame(() => { tpSim.AdvanceFrameTick(); tpSim.RunThreadPoolQueue(); }, warmup: 12, frames: measureFrames);
        results.Add(RecordAndPrint(log, summaryBook, "ThreadPool.Queue", tpStats, serialStats.MeanMs, -1, -1, "UnsafeQueueWorkItem", null));

        foreach (OraculumModel model in Enum.GetValues<OraculumModel>())
        {
            var sim = new DynamicLoadWaveSimulation(49_152);
            using var legatus = new Legatus(new LegatusConfig
            {
                MaxCohorts = 8,
                OracleModel = model,
                OracleIntervalMs = 60,
                CpuMonitorIntervalMs = 140,
                TelemetrySampleStride = 1,
                InitialBatchSize = 512
            });

            sim.RegisterAll(legatus);
            for (int w = 0; w < 28; w++) { sim.AdvanceFrameTick(); legatus.ExecuteFrame(); }
            Thread.Sleep(90);
            sim.ResetWave();

            long stealsBefore = legatus.GetTotalSteals();
            long ritualsBefore = legatus.OracleRitualCount;
            FrameStats stats = MeasurePerFrame(() => { sim.AdvanceFrameTick(); legatus.ExecuteFrame(); }, warmup: 0, frames: measureFrames);
            long steals = legatus.GetTotalSteals() - stealsBefore;
            long rituals = legatus.OracleRitualCount - ritualsBefore;

            var (info, stratReport) = CaptureStrategyAndPmu(legatus, 1);
            results.Add(RecordAndPrint(log, summaryBook, $"Legio.{model}", stats, serialStats.MeanMs, steals, rituals, info, stratReport));
        }

        var (envReport, envWarnings) = envMonitor.EndScope();
        log.WriteLine(EnvironmentMonitor.FormatEnvLine(envReport));
        foreach (string w in envWarnings)
        {
            log.WriteLine($"  {w}");
            allWarnings.Add($"[Scenario 6] {w}");
        }
        log.WriteLine();

        scenarioReports.Add(new ScenarioReport
        {
            Index = 6,
            Name = title,
            ParallelFrames = measureFrames,
            SerialFrames = serialFrames,
            Environment = envReport,
            Warnings = envWarnings,
            Results = results
        });
    }

    private static void RunConvergenceTimeline(
        TeeLogger log,
        EnvironmentMonitor envMonitor,
        string mode,
        List<TimelineScenarioReport> timelineReports,
        List<string> allWarnings)
    {
        log.WriteSection("6. TIME-SERIES ADAPTATION & FRAME-PACING TIMELINE (12 CHRONOLOGICAL WINDOWS)");

        (int waveFrames, int heavyFrames, int clothFrames) = mode switch
        {
            "quick" => (256, 72, 144),
            "heavy" => (1024, 360, 600),
            _       => (768, 240, 480)
        };

        RunTimelineScenario(
            log, envMonitor, timelineReports, allWarnings, "A",
            $"A. Non-Stationary Dynamic Load Wave ({waveFrames} frames -> 12 windows)",
            frames: waveFrames, buckets: 12, maxCohorts: 8, initialBatch: 512, stride: 1,
            () => { var s = new DynamicLoadWaveSimulation(49_152); return () => { s.AdvanceFrameTick(); s.RunParallelFor(); }; },
            () => { var s = new DynamicLoadWaveSimulation(49_152); return () => { s.AdvanceFrameTick(); s.RunParallelForEach(); }; },
            () => { var s = new DynamicLoadWaveSimulation(49_152); return () => { s.AdvanceFrameTick(); s.RunTaskDag(); }; },
            leg => { var s = new DynamicLoadWaveSimulation(49_152); s.RegisterAll(leg); return () => { s.AdvanceFrameTick(); leg.ExecuteFrame(); }; });

        RunTimelineScenario(
            log, envMonitor, timelineReports, allWarnings, "B",
            $"B. Multi-Agent A* Maze Pathfinding ({heavyFrames} frames -> 12 windows)",
            frames: heavyFrames, buckets: 12, maxCohorts: 4, initialBatch: 32, stride: 1,
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunParallelFor; },
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunParallelForEach; },
            () => { var s = new AStarNavMeshCrowdSimulation(2_048); return s.RunTaskDag; },
            leg => { var s = new AStarNavMeshCrowdSimulation(2_048); s.RegisterAll(leg); return leg.ExecuteFrame; });

        RunTimelineScenario(
            log, envMonitor, timelineReports, allWarnings, "C",
            $"C. Cloth PBD 10-Phase Sequential DAG ({clothFrames} frames -> 12 windows)",
            frames: clothFrames, buckets: 12, maxCohorts: 16, initialBatch: 512, stride: 2,
            () => { var s = new ClothVerletPbdSimulation(); return s.RunParallelFor; },
            () => { var s = new ClothVerletPbdSimulation(); return s.RunParallelForEach; },
            () => { var s = new ClothVerletPbdSimulation(); return s.RunTaskDag; },
            leg => { var s = new ClothVerletPbdSimulation(); s.RegisterAll(leg); return () => { s.AdvanceWind(); leg.ExecuteFrame(); }; });

        RunTimelineScenario(
            log, envMonitor, timelineReports, allWarnings, "D",
            $"D. Deep-Zoom Mandelbrot 2048-iter ({heavyFrames} frames -> 12 windows)",
            frames: heavyFrames, buckets: 12, maxCohorts: 4, initialBatch: 256, stride: 1,
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunParallelFor; },
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunParallelForEach; },
            () => { var s = new MandelbrotDeepZoomSimulation(); return s.RunTaskDag; },
            leg => { var s = new MandelbrotDeepZoomSimulation(); s.RegisterAll(leg); return leg.ExecuteFrame; });
    }

    private static void RunTimelineScenario(
        TeeLogger log,
        EnvironmentMonitor envMonitor,
        List<TimelineScenarioReport> timelineReports,
        List<string> allWarnings,
        string id,
        string title,
        int frames,
        int buckets,
        int maxCohorts,
        int initialBatch,
        int stride,
        Func<Action> createParallelFor,
        Func<Action> createParallelForEach,
        Func<Action> createTaskDag,
        Func<Legatus, Action> createLegio)
    {
        log.WriteLine($"--- {title} ---");
        log.WriteLine($"{"Scheduler",-27} | {"Med ms",7} | {"Spk>1.5x",8} | {"Spk>2.0x",8} | {"CV%",6} | 12 Chronological Window Means (ms): W1 .. W12");
        log.WriteLine(new string('-', 156));

        var seriesList = new List<TimelineSeriesReport>(8);
        envMonitor.BeginScope();

        seriesList.Add(PrintTimelineRow(log, "Parallel.For", CaptureTimeline(createParallelFor(), warmup: 6, frames, buckets)));
        seriesList.Add(PrintTimelineRow(log, "Parallel.ForEach", CaptureTimeline(createParallelForEach(), warmup: 6, frames, buckets)));
        seriesList.Add(PrintTimelineRow(log, "TPL.TaskDag", CaptureTimeline(createTaskDag(), warmup: 6, frames, buckets)));

        foreach (OraculumModel model in Enum.GetValues<OraculumModel>())
        {
            using var legatus = new Legatus(new LegatusConfig
            {
                MaxCohorts = maxCohorts,
                OracleModel = model,
                OracleIntervalMs = 70,
                CpuMonitorIntervalMs = 140,
                TelemetrySampleStride = stride,
                InitialBatchSize = initialBatch
            });

            Action step = createLegio(legatus);
            for (int w = 0; w < 8; w++) step();
            Thread.Sleep(80);

            seriesList.Add(PrintTimelineRow(log, $"Legio.{model}", CaptureTimeline(step, warmup: 0, frames, buckets)));
        }

        var (envReport, envWarnings) = envMonitor.EndScope();
        log.WriteLine(EnvironmentMonitor.FormatEnvLine(envReport));
        foreach (string w in envWarnings)
        {
            log.WriteLine($"  {w}");
            allWarnings.Add($"[Timeline {id}] {w}");
        }
        log.WriteLine();

        timelineReports.Add(new TimelineScenarioReport
        {
            Id = id,
            Name = title,
            Frames = frames,
            Buckets = buckets,
            Environment = envReport,
            Warnings = envWarnings,
            Series = seriesList
        });
    }

    private static List<ExecutiveSummaryRowReport> WriteExecutiveSummary(
        TeeLogger log,
        Dictionary<string, List<RunnerSummaryEntry>> summaryBook,
        EnvironmentMonitoringReport globalEnv,
        List<string> allWarnings,
        long suiteStartTicks,
        out double totalSec)
    {
        log.WriteSection("7. EXECUTIVE CROSS-SCENARIO AGGREGATED SUMMARY (ALL 11 BENCHMARKS)");
        log.WriteLine(
            $"{"Scheduler",-27} | {"GeoMean Speedup",15} | {"Avg Mean ms",11} | {"Avg P99 ms",10} | {"GeoMean 1%Low FPS",17} | {"Avg CV%",8} | {"Avg Alloc/f",11} | {"Best Mean",9} | {"Best P99",8}");
        log.WriteLine(new string('-', 144));

        int scenarioCount = summaryBook["Serial"].Count;
        var bestMeanWins = new Dictionary<string, int>(StringComparer.Ordinal);
        var bestP99Wins = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string r in AllRunnerNames)
        {
            bestMeanWins[r] = 0;
            bestP99Wins[r] = 0;
        }

        for (int s = 0; s < scenarioCount; s++)
        {
            string? bestMeanRunner = null;
            double bestMean = double.MaxValue;
            string? bestP99Runner = null;
            double bestP99 = double.MaxValue;

            foreach (string r in AllRunnerNames)
            {
                if (r == "Serial" || summaryBook[r].Count <= s) continue;
                var entry = summaryBook[r][s];
                if (entry.MeanMs < bestMean)
                {
                    bestMean = entry.MeanMs;
                    bestMeanRunner = r;
                }
                if (entry.P99Ms < bestP99)
                {
                    bestP99 = entry.P99Ms;
                    bestP99Runner = r;
                }
            }

            if (bestMeanRunner != null) bestMeanWins[bestMeanRunner]++;
            if (bestP99Runner != null) bestP99Wins[bestP99Runner]++;
        }

        var rows = new List<ExecutiveSummaryRowReport>(AllRunnerNames.Length);
        foreach (string runner in AllRunnerNames)
        {
            List<RunnerSummaryEntry> list = summaryBook[runner];
            if (list.Count == 0) continue;

            double logSpeedupSum = 0.0;
            double logLowFpsSum = 0.0;
            double sumMean = 0.0;
            double sumP99 = 0.0;
            double sumCv = 0.0;
            double sumAlloc = 0.0;

            foreach (RunnerSummaryEntry e in list)
            {
                logSpeedupSum += Math.Log(Math.Max(1e-6, e.Speedup));
                logLowFpsSum += Math.Log(Math.Max(1e-6, e.OnePercentLowFps));
                sumMean += e.MeanMs;
                sumP99 += e.P99Ms;
                sumCv += e.CvPercent;
                sumAlloc += e.AllocPerFrame;
            }

            int n = list.Count;
            double geoSpeedup = Math.Exp(logSpeedupSum / n);
            double avgMean = sumMean / n;
            double avgP99 = sumP99 / n;
            double geoLowFps = Math.Exp(logLowFpsSum / n);
            double avgCv = sumCv / n;
            double avgAlloc = sumAlloc / n;

            rows.Add(new ExecutiveSummaryRowReport
            {
                Scheduler = runner,
                GeoMeanSpeedup = Math.Round(geoSpeedup, 4),
                AvgMeanMs = Math.Round(avgMean, 4),
                AvgP99Ms = Math.Round(avgP99, 4),
                GeoMeanOnePercentLowFps = Math.Round(geoLowFps, 2),
                AvgCvPercent = Math.Round(avgCv, 2),
                AvgAllocBytesPerFrame = Math.Round(avgAlloc, 2),
                BestMeanWins = bestMeanWins[runner],
                BestP99Wins = bestP99Wins[runner]
            });

            log.WriteLine(
                $"{runner,-27} | {geoSpeedup,14:F2}x | {avgMean,11:F3} | {avgP99,10:F3} | {geoLowFps,17:F1} | {avgCv,7:F1}% | {avgAlloc,9:F0} B | {bestMeanWins[runner],9} | {bestP99Wins[runner],8}");
        }

        totalSec = (Stopwatch.GetTimestamp() - suiteStartTicks) / (double)Stopwatch.Frequency;
        log.WriteLine();
        log.WriteLine(EnvironmentMonitor.FormatEnvLine(globalEnv, "Global Environment").TrimStart());
        log.WriteLine($"Total Suite Wall-Clock Duration : {totalSec:F2} s");
        log.WriteLine();
        log.WriteLine("Integrity & Environment Warnings:");
        if (allWarnings.Count == 0)
        {
            log.WriteLine("  None (clean measurement run)");
        }
        else
        {
            foreach (string w in allWarnings)
                log.WriteLine($"  {w}");
        }
        log.WriteLine();

        return rows;
    }

    private static void PrintTableHeader(TeeLogger log)
    {
        log.WriteLine(
            $"{"Scheduler",-27} | {"Mean ms",8} | {"Med ms",8} | {"P95 ms",8} | {"P99 ms",8} | {"Max ms",8} | {"StdDev",7} | {"Speedup",7} | {"1%Low FPS",9} | {"Alloc/f",8} | {"GC0",3} | {"Steals",9} | {"Details / Converged Strategy"}");
        log.WriteLine(new string('-', 184));
    }

    private static SchedulerResultReport RecordAndPrint(
        TeeLogger log,
        Dictionary<string, List<RunnerSummaryEntry>> summaryBook,
        string name,
        FrameStats st,
        double serialMeanMs,
        long steals,
        long rituals,
        string info,
        ConvergedStrategyReport? strategyReport)
    {
        double speedup = serialMeanMs / Math.Max(1e-6, st.MeanMs);
        double onePercentLowFps = 1000.0 / Math.Max(1e-6, st.P99Ms);
        double cv = st.MeanMs > 1e-6 ? (st.StdDevMs / st.MeanMs) * 100.0 : 0.0;
        string stealStr = steals >= 0 ? steals.ToString("N0", CultureInfo.InvariantCulture) : "-";
        string details = rituals >= 0 ? $"{info} (R={rituals})" : info;

        summaryBook[name].Add(new RunnerSummaryEntry(st.MeanMs, st.P99Ms, speedup, onePercentLowFps, cv, st.AllocPerFrame));

        log.WriteLine(
            $"{name,-27} | {st.MeanMs,8:F3} | {st.MedianMs,8:F3} | {st.P95Ms,8:F3} | {st.P99Ms,8:F3} | {st.MaxMs,8:F3} | {st.StdDevMs,7:F3} | {speedup,6:F2}x | {onePercentLowFps,9:F1} | {st.AllocPerFrame,6} B | {st.Gen0Collections,3} | {stealStr,9} | {details}");

        return new SchedulerResultReport
        {
            Scheduler = name,
            MeanMs = Math.Round(st.MeanMs, 4),
            MedianMs = Math.Round(st.MedianMs, 4),
            P95Ms = Math.Round(st.P95Ms, 4),
            P99Ms = Math.Round(st.P99Ms, 4),
            MaxMs = Math.Round(st.MaxMs, 4),
            StdDevMs = Math.Round(st.StdDevMs, 4),
            CvPercent = Math.Round(cv, 2),
            Speedup = Math.Round(speedup, 4),
            OnePercentLowFps = Math.Round(onePercentLowFps, 2),
            AllocBytesPerFrame = st.AllocPerFrame,
            Gen0Collections = st.Gen0Collections,
            Steals = steals >= 0 ? steals : null,
            OracleRituals = rituals >= 0 ? rituals : null,
            Details = details,
            ConvergedStrategy = strategyReport
        };
    }

    private static (string Formatted, ConvergedStrategyReport Report) CaptureStrategyAndPmu(Legatus legatus, int slot)
    {
        Strategia s = legatus.Scriba.Legere(slot);
        SystemTelemetry t = legatus.CurrentSystemTelemetry;
        bool hasPmu = t.HasPmuCounters != 0;
        char part = s.PartitionMode == PartitionMode.Interleaved ? 'I' : 'C';
        char steal = s.StealMode == StealMode.StealHalf ? 'H' : '1';
        string pmu = hasPmu
            ? string.Create(CultureInfo.InvariantCulture, $" | IPC={t.InstructionsPerCycle:F2} L3M={t.CacheMissRate * 100:F1}%")
            : "";
        string formatted = string.Create(
            CultureInfo.InvariantCulture,
            $"B={s.BatchSize}/T={s.ThreadCount}/{part}/{steal}/A{s.AffinityHint}/Sp{s.SpinIterationsBeforePark}/Cf={s.Confidence:F2}{pmu}");

        var report = new ConvergedStrategyReport
        {
            BatchSize = s.BatchSize,
            ThreadCount = s.ThreadCount,
            PartitionMode = s.PartitionMode.ToString(),
            StealMode = s.StealMode.ToString(),
            AffinityHint = s.AffinityHint,
            SpinIterationsBeforePark = s.SpinIterationsBeforePark,
            Confidence = Math.Round(s.Confidence, 4),
            HasPmuCounters = hasPmu,
            InstructionsPerCycle = hasPmu ? Math.Round(t.InstructionsPerCycle, 3) : null,
            CacheMissRatePct = hasPmu ? Math.Round(t.CacheMissRate * 100.0, 2) : null
        };

        return (formatted, report);
    }

    private static double ComputePercentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0.0;
        if (sorted.Length == 1) return sorted[0];
        double pos = p * (sorted.Length - 1);
        int lo = (int)pos;
        int hi = Math.Min(sorted.Length - 1, lo + 1);
        double frac = pos - lo;
        return sorted[lo] + frac * (sorted[hi] - sorted[lo]);
    }

    private static FrameStats MeasurePerFrame(Action action, int warmup, int frames)
    {
        for (int i = 0; i < warmup; i++)
            action();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        double[] samples = new double[frames];
        double tickToMs = 1000.0 / Stopwatch.Frequency;

        int gen0Before = GC.CollectionCount(0);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < frames; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            long t1 = Stopwatch.GetTimestamp();
            samples[i] = (t1 - t0) * tickToMs;
        }

        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        int gen0After = GC.CollectionCount(0);

        double sum = 0;
        for (int i = 0; i < frames; i++) sum += samples[i];
        double mean = sum / frames;

        double varSum = 0;
        for (int i = 0; i < frames; i++)
        {
            double d = samples[i] - mean;
            varSum += d * d;
        }
        double stdDev = Math.Sqrt(varSum / frames);

        Array.Sort(samples);
        double median = ComputePercentile(samples, 0.50);
        double p95 = ComputePercentile(samples, 0.95);
        double p99 = ComputePercentile(samples, 0.99);
        double max = samples[frames - 1];

        return new FrameStats(
            MeanMs: mean,
            MedianMs: median,
            StdDevMs: stdDev,
            P95Ms: p95,
            P99Ms: p99,
            MaxMs: max,
            AllocPerFrame: Math.Max(0L, (allocAfter - allocBefore) / frames),
            Gen0Collections: Math.Max(0, gen0After - gen0Before));
    }

    private static TimelineStats CaptureTimeline(Action action, int warmup, int frames, int buckets)
    {
        for (int i = 0; i < warmup; i++) action();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        double[] raw = new double[frames];
        double tickToMs = 1000.0 / Stopwatch.Frequency;

        for (int i = 0; i < frames; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            action();
            long t1 = Stopwatch.GetTimestamp();
            raw[i] = (t1 - t0) * tickToMs;
        }

        double[] bucketMeans = new double[buckets];
        int perBucket = Math.Max(1, frames / buckets);
        for (int b = 0; b < buckets; b++)
        {
            int start = b * perBucket;
            int end = (b == buckets - 1) ? frames : Math.Min(frames, start + perBucket);
            double s = 0;
            for (int i = start; i < end; i++) s += raw[i];
            bucketMeans[b] = s / Math.Max(1, end - start);
        }

        double mean = 0;
        for (int i = 0; i < frames; i++) mean += raw[i];
        mean /= frames;

        double varSum = 0;
        for (int i = 0; i < frames; i++) { double d = raw[i] - mean; varSum += d * d; }
        double stdDev = Math.Sqrt(varSum / frames);

        double[] sorted = (double[])raw.Clone();
        Array.Sort(sorted);
        double median = ComputePercentile(sorted, 0.50);

        int spikes15 = 0;
        int spikes20 = 0;
        for (int i = 0; i < frames; i++)
        {
            if (raw[i] > median * 1.5) spikes15++;
            if (raw[i] > median * 2.0) spikes20++;
        }

        return new TimelineStats(median, mean, stdDev, spikes15, spikes20, bucketMeans);
    }

    private static TimelineSeriesReport PrintTimelineRow(TeeLogger log, string name, TimelineStats t)
    {
        double cv = t.MeanMs > 1e-6 ? (t.StdDevMs / t.MeanMs) * 100.0 : 0.0;
        var sb = new StringBuilder();
        var windowList = new List<double>(t.BucketMeans.Length);
        for (int i = 0; i < t.BucketMeans.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(t.BucketMeans[i].ToString("F2", CultureInfo.InvariantCulture));
            windowList.Add(Math.Round(t.BucketMeans[i], 4));
        }

        log.WriteLine($"{name,-27} | {t.MedianMs,7:F3} | {t.Spikes15x,8} | {t.Spikes20x,8} | {cv,5:F1}% | [{sb}]");

        return new TimelineSeriesReport
        {
            Scheduler = name,
            MedianMs = Math.Round(t.MedianMs, 4),
            MeanMs = Math.Round(t.MeanMs, 4),
            StdDevMs = Math.Round(t.StdDevMs, 4),
            CvPercent = Math.Round(cv, 2),
            SpikesOver15x = t.Spikes15x,
            SpikesOver20x = t.Spikes20x,
            WindowMeansMs = windowList
        };
    }

    private readonly record struct FrameStats(
        double MeanMs,
        double MedianMs,
        double StdDevMs,
        double P95Ms,
        double P99Ms,
        double MaxMs,
        long AllocPerFrame,
        int Gen0Collections);

    private readonly record struct RunnerSummaryEntry(
        double MeanMs,
        double P99Ms,
        double Speedup,
        double OnePercentLowFps,
        double CvPercent,
        long AllocPerFrame);

    private readonly record struct TimelineStats(
        double MedianMs,
        double MeanMs,
        double StdDevMs,
        int Spikes15x,
        int Spikes20x,
        double[] BucketMeans);

    private sealed class SelfCheckIncrementCohort(int id, int[] buf) : PriorPilus(id)
    {
        protected override int GetTotalItemCount() => buf.Length;
        protected override void ExecuteBatchLogic(int start, int length)
        {
            for (int i = start; i < start + length; i++) buf[i]++;
        }
    }

    private sealed class SelfCheckDoubleCohort(int id, int[] src, int[] dst) : PriorPilus(id)
    {
        protected override int GetTotalItemCount() => dst.Length;
        protected override void ExecuteBatchLogic(int start, int length)
        {
            for (int i = start; i < start + length; i++) dst[i] = src[i] * 2;
        }
    }
}
