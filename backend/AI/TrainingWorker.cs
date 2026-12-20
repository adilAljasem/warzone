using System.Diagnostics;
using System.Net.Http.Headers;

namespace Warzone;

// The same loop runs standalone in a Swarm task or in process for a local developer.
internal sealed class TrainingWorker(ILogger<TrainingWorker> logger, IConfiguration config, GameServer? local = null, bool desktop = false)
    : BackgroundService
{
    // Bump when the simulation, balance data or worker protocol changes.
    internal const string DesktopVersion = "desktop-6";
    internal static readonly string Version = Environment.GetEnvironmentVariable("APP_VERSION") ??
        typeof(TrainingWorker).Assembly.ManifestModule.ModuleVersionId.ToString();
    internal static string? Token(IConfiguration config) => config["TRAINING_TOKEN_FILE"] is { } file
        ? File.ReadAllText(file).Trim() : config["TRAINING_TOKEN"];

    private readonly Guid instance = Guid.NewGuid();
    private readonly string name = config["TRAINING_NAME"] ?? Environment.MachineName;
    private readonly int cores = Environment.ProcessorCount;
    private volatile bool connected;
    internal bool Connected => connected;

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
        using var pipeline = new TrainingPipeline(logger);
        var monitor = new NvidiaMonitor();
        TrainingSettings? previous = null;
        var display = Stopwatch.StartNew();
        double pollMs = 0;
        while (!stop.IsCancellationRequested)
        {
            var selected = previous?.Device ?? -1;
            var usage = devices.Get(selected) == null ? null : monitor.Read(devices.Devices[selected].Name);
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            double load = 100 * (cpu - lastCpu).TotalSeconds / (cores * Math.Max(.001, clock.Elapsed.TotalSeconds));
            lastCpu = cpu;
            clock.Restart();
            var (metrics, results) = pipeline.Report(new(cores, devices.Devices, Cpu: load,
                MemoryMb: process.WorkingSet64 / 1048576, OpenClIssue: devices.Issue, Gpu: usage), selected, pollMs);
            WorkPlan plan;
            try
            {
                var report = new WorkerReport(name, instance, version, metrics, results);
                long start = Stopwatch.GetTimestamp();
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
                pollMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (!connected) logger.LogInformation("Worker {Name} connected on {Version}", name, version);
                failures = 0;
                connected = true;
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                if (failures++ % 10 == 0)
                    logger.LogWarning("Worker {Name} ({Version}) failed to connect: {Reason}", name, version, ex.Message);
                connected = false;
                await Task.Delay(3000, stop);
                continue;
            }

            var settings = plan.Settings;
            pipeline.Apply(plan, devices.Get(settings.Device), cores, metrics.Failed);
            if (desktop && (settings != previous || display.Elapsed.TotalSeconds >= 15))
            {
                var profile = metrics.Profile!;
                logger.LogInformation("{Active}/{Count} games | {Speed} | {Device} | CPU {CPU:F1}% | GPU {GPU} | {Steps:F0} steps/s | threads {Used:F1}/{Limit} | poll {Poll:F1} ms",
                    metrics.Active, settings.Count, settings.Speed == 0 ? "Unlimited" : $"{settings.Speed}x",
                    settings.Device < 0 ? "CPU" : devices.Devices[settings.Device].Name, metrics.Cpu,
                    usage == null ? "N/A" : $"{usage.Percent}% {usage.UsedMiB}/{usage.TotalMiB} MiB",
                    profile.StepsPerSecond, profile.AverageThreads, profile.ThreadLimit, pollMs);
                display.Restart();
            }
            previous = settings;
            await pipeline.WaitForReport(stop);
        }
    }
}
