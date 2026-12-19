using System.Diagnostics;
using System.Net.Http.Headers;

namespace Warzone;

// The same loop runs standalone in a Swarm task or in process for a local developer.
internal sealed class TrainingWorker(ILogger<TrainingWorker> logger, IConfiguration config, GameServer? local = null, bool desktop = false)
    : BackgroundService
{
    // Bump when the simulation, balance data or worker protocol changes.
    internal const string DesktopVersion = "desktop-3";
    internal static readonly string Version = Environment.GetEnvironmentVariable("APP_VERSION") ??
        typeof(TrainingWorker).Assembly.ManifestModule.ModuleVersionId.ToString();
    internal static string? Token(IConfiguration config) => config["TRAINING_TOKEN_FILE"] is { } file
        ? File.ReadAllText(file).Trim() : config["TRAINING_TOKEN"];

    private readonly Guid instance = Guid.NewGuid();
    private readonly string name = config["TRAINING_NAME"] ?? Environment.MachineName;
    private readonly Dictionary<Guid, TrainingMatch> games = [];
    private readonly List<FinishedGame> results = [];
    private readonly int cores = Environment.ProcessorCount;
    private volatile bool connected;
    internal bool Connected => connected;

    internal static void Simulate(TrainingMatch[] matches, ParallelOptions options, TrainingGpu? gpu, int steps)
    {
        if (gpu == null)
        {
            Parallel.ForEach(matches, options, match =>
            {
                if (match.Room.SpeedMultiplier != steps) match.Room.AdminSetSpeed(steps);
                match.Room.Advance(GameLoop.StepSeconds);
            });
            return;
        }

        foreach (var match in matches)
        {
            if (match.Room.SpeedMultiplier != steps) match.Room.AdminSetSpeed(steps);
            match.StepsLeft = steps;
        }
        while (true)
        {
            Parallel.ForEach(matches, options, match => match.AdvanceUntilBatch());
            bool pending = false;
            foreach (var match in matches)
            {
                if (!match.Map.Pending) continue;
                pending = true;
                gpu.Queue(match.Map);
            }
            if (!pending) return;
            gpu.Flush();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var devices = new WorkerDevices(logger);
        var version = desktop ? DesktopVersion : Version;
        if (desktop)
        {
            logger.LogInformation("{Name} | {Cores} CPU threads | {Url}", name, cores, config["TRAINING_URL"]);
            foreach (var device in devices.Devices)
                logger.LogInformation("{Backend}: {Device} | batch benchmark vs CPU: {Speed:F2}x", device.Backend, device.Name, device.Speedup);
            if (devices.Devices.Length == 0) logger.LogWarning("CPU only. GPU detection: {Issue}", devices.Issue);
        }
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
        if (local == null)
        {
            client.BaseAddress = new Uri(config["TRAINING_URL"]!);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                Token(config) ?? throw new InvalidOperationException("Missing training token"));
        }
        using var process = Process.GetCurrentProcess();
        var lastCpu = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        int failures = 0;
        bool simulationFailed = false;
        WorkerMetrics metrics = new(cores, devices.Devices, OpenClIssue: devices.Issue);
        TrainingSettings? previous = null;
        var display = Stopwatch.StartNew();
        var monitor = new NvidiaMonitor();
        while (!stop.IsCancellationRequested)
        {
            WorkPlan plan;
            try
            {
                var report = new WorkerReport(name, instance, version, metrics, results.ToArray());
                if (local != null)
                    plan = local.Training.Poll(report, local.HasOnlinePlayers());
                else
                {
                    using var response = await client.PostAsJsonAsync("/internal/training/poll", report, stop);
                    if (desktop && response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        logger.LogWarning("Pairing expired or invalid. Generate a new code in Training Center.");
                        return;
                    }
                    if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                        throw new HttpRequestException($"Worker conflict (409): {await response.Content.ReadAsStringAsync(stop)}");
                    response.EnsureSuccessStatusCode();
                    plan = (await response.Content.ReadFromJsonAsync<WorkPlan>(stop))!;
                }
                if (!connected) logger.LogInformation("Worker {Name} connected on {Version}", name, version);
                failures = 0;
                connected = true;
                results.Clear();
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                if (failures++ % 10 == 0)
                    logger.LogWarning("Worker {Name} ({Version}) failed to connect: {Reason}", name, version, ex.Message);
                connected = false;
                await Task.Delay(3000, stop);
                continue;
            }

            try
            {
                var assigned = plan.Games.Select(job => job.Id).ToHashSet();
                foreach (var id in games.Keys.Where(id => !assigned.Contains(id)).ToArray()) games.Remove(id);
                var settings = plan.Settings;
                if (settings.Count > 0) simulationFailed = false;
                var gpu = devices.Get(settings.Device);
                var usage = gpu == null ? null : monitor.Read(devices.Devices[settings.Device].Name);
                int steps = settings.Speed == 0 ? 20 : settings.Speed;
                long batches = gpu?.Batches ?? 0, ticks = gpu?.Ticks ?? 0, rooms = gpu?.Rooms ?? 0, pairs = gpu?.Pairs ?? 0;
                if (desktop && (settings != previous || display.Elapsed.TotalSeconds >= 15))
                {
                    logger.LogInformation("{Active}/{Count} games | {Speed} | {Device} | GPU batches: {Batches} | GPU {Usage} | CPU {Load:F1}%",
                        metrics.Active, settings.Count, settings.Speed == 0 ? "Unlimited" : $"{steps}x", gpu == null ? "CPU" : devices.Devices[settings.Device].Name,
                        gpu?.Batches ?? 0, usage == null ? "N/A" : $"{usage.Percent}% {usage.UsedMiB}/{usage.TotalMiB} MiB", metrics.Cpu);
                    display.Restart();
                    previous = settings;
                }
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(settings.Threads, plan.Busy ? Math.Max(1, cores / 2) : cores),
                    CancellationToken = stop
                };
                var watch = Stopwatch.StartNew();
                double simulated = 0;
                TrainingMatch[] matches = games.Values.ToArray();
                do
                {
                    if (assigned.Count == 0) { await Task.Delay(1500, stop); break; }
                    long start = Stopwatch.GetTimestamp();
                    if (games.Count < assigned.Count)
                    {
                        foreach (var job in plan.Games.Where(job => !games.ContainsKey(job.Id)).Take(5))
                            games.Add(job.Id, TrainingMatch.Create(plan.Progress!, job.Trial));
                        matches = games.Values.ToArray();
                    }
                    Simulate(matches, options, gpu, steps);
                    simulated += steps * GameLoop.StepSeconds;
                    foreach (var (id, match) in games)
                        if (match.Room.Result is { } result)
                            results.Add(match.Finish(id, result));

                    double delay = settings.Speed == 0 ? 0 : 250 - Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (plan.Busy) delay = Math.Max(delay, 25);
                    if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), stop);
                } while (results.Count == 0 && watch.ElapsedMilliseconds < 1000);

                var timings = games.Values.Select(m => m.Room.Timings!).ToArray();
                long batchTicks = (gpu?.Ticks ?? 0) - ticks;
                double total = Math.Max(1, timings.Sum(t => t.Bots + t.Economy + t.World));
                long batchCount = (gpu?.Batches ?? 0) - batches;
                var batch = gpu == null ? null : new BatchMetrics(
                    (gpu.Pairs - pairs) / watch.Elapsed.TotalSeconds,
                    batchCount / watch.Elapsed.TotalSeconds,
                    (gpu.Rooms - rooms) / (double)Math.Max(1, batchCount),
                    1000d * batchTicks / Stopwatch.Frequency / Math.Max(1, batchCount));
                foreach (var result in results) games.Remove(result.Id);
                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var load = 100 * (cpu - lastCpu).TotalSeconds / (cores * clock.Elapsed.TotalSeconds);
                lastCpu = cpu;
                clock.Restart();
                bool gpuActive = gpu is { Failed: false };
                metrics = new(cores, devices.Devices, games.Count, simulated / watch.Elapsed.TotalSeconds,
                    games.Count == 0 ? 0 : games.Values.Average(g => g.Room.ElapsedSeconds) / 60,
                    load, process.WorkingSet64 / 1048576, 100 * timings.Sum(t => t.Economy) / total,
                    100 * timings.Sum(t => t.World) / total, 100 * timings.Sum(t => t.Bots) / total,
                    100 * timings.Sum(t => t.Spatial) / total, gpuActive ? settings.Device : -1,
                    gpu?.Batches ?? 0, simulationFailed ? "Stopped after simulation error" :
                    !gpuActive && settings.Device >= 0 ? "GPU → CPU" : null, OpenClIssue: devices.Issue, Batch: batch, Gpu: usage);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                games.Clear();
                results.Clear();
                simulationFailed = true;
                metrics = new(cores, devices.Devices, Warning: "Simulation error", Failed: true);
                logger.LogError(ex, "Training failed on {Name}", name);
                await Task.Delay(3000, stop);
            }
        }
    }
}
