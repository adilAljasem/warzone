namespace Warzone;

public sealed record TrainingSettings(string Name, int Count, int Speed = 5, int Threads = 1, int Device = -1);
public sealed record TrainingDevice(string Name, double Speedup);
public sealed record WorkerMetrics(int Cores, TrainingDevice[] Devices, int Active = 0, double Speed = 0,
    double Minutes = 0, double Cpu = 0, long MemoryMb = 0, double Economy = 0, double World = 0,
    double Bots = 0, double Spatial = 0, int Device = -1, long GpuBatches = 0, string? Warning = null, bool Failed = false, string? OpenClIssue = null);
public sealed record TrainingNode(TrainingSettings Settings, WorkerMetrics Metrics, bool Online, int Completed, int Assigned);
public sealed record TrainingStatus(TrainingProgress Progress, TrainingNode[] Nodes, bool Failed);
internal sealed record FinishedGame(Guid Id, TrainingScore Score);
internal sealed record WorkerReport(string Name, Guid Instance, string Version, WorkerMetrics Metrics, FinishedGame[] Results);
internal readonly record struct TrainingJob(Guid Id, int Trial);
internal sealed record WorkPlan(TrainingSettings Settings, TrainingJob[] Games, TrainingProgress? Progress, bool Busy);

internal sealed class BotTraining(TimeProvider time)
{
    private sealed class Node(string name)
    {
        internal TrainingSettings Settings = new(name, 0);
        internal WorkerMetrics Metrics = new(0, []);
        internal Guid Instance;
        internal DateTimeOffset Seen;
        internal int Completed;
        internal readonly List<TrainingJob> Games = [];
    }

    private readonly Dictionary<string, Node> nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private string? path;
    private bool failed;
    internal volatile TrainingProgress Progress = new();

    internal void Initialize(string file, string[] expected, ILogger logger)
    {
        path = file;
        foreach (var name in expected) nodes.TryAdd(name, new(name));
        try { Progress = TrainingProgress.Load(file); }
        catch (Exception ex)
        {
            failed = true;
            logger.LogError(ex, "Cannot restore training state. Training disabled.");
        }
    }

    private bool Online(Node node) => time.GetUtcNow() - node.Seen < TimeSpan.FromSeconds(30);

    internal TrainingStatus GetStatus()
    {
        lock (gate)
            return new(Progress, nodes.Values.Select(n => new TrainingNode(n.Settings, n.Metrics,
                Online(n), n.Completed, Online(n) ? n.Games.Count : 0)).ToArray(), failed);
    }

    internal void Configure(TrainingSettings[] changes)
    {
        lock (gate)
        {
            if (failed || changes == null || changes.Length is 0 or > 64)
                throw new GameRuleException("training", "Training unavailable.");
            foreach (var s in changes)
            {
                if (s == null || string.IsNullOrWhiteSpace(s.Name) || !nodes.TryGetValue(s.Name, out var node)
                    || s.Count is < 0 or > 100 || s.Speed is not (1 or 5 or 10 or 20)
                    || s.Count > 0 && (!Online(node) || s.Threads < 1 || s.Threads > node.Metrics.Cores
                        || s.Device < -1 || s.Device >= node.Metrics.Devices.Length))
                    throw new GameRuleException("training", "Check worker availability, limits and devices.");
            }
            foreach (var s in changes)
            {
                var node = nodes[s.Name];
                node.Settings = s.Count == 0 ? new(node.Settings.Name, 0) : s;
                if (node.Games.Count > s.Count) node.Games.RemoveRange(s.Count, node.Games.Count - s.Count);
            }
            Allocate();
        }
    }

    // Only the coordinator owns the sample budget. A lost worker's old IDs can never score again.
    private void Allocate()
    {
        foreach (var node in nodes.Values)
            if (!Online(node)) node.Games.Clear();
        var workers = nodes.Values.Where(n => Online(n) && n.Settings.Count > 0).ToArray();
        if (workers.Length == 0) return;
        Progress = Progress.Expand(workers.Sum(n => n.Settings.Count));

        // Each ID reserves one remaining result for one candidate, even before the worker starts.
        var free = new int[Progress.Trials.Length];
        if (Progress.Finalist is int best)
            free[best] = TrainingProgress.Sample - Progress.Challenge.Games;
        else
            for (int i = 0; i < free.Length; i++)
                free[i] = TrainingProgress.Sample - Progress.Trials[i].Baseline.Games;
        foreach (var node in workers)
            foreach (var game in node.Games) free[game.Trial]--;

        int slots = workers.Sum(n => n.Settings.Count - n.Games.Count);
        int remaining = Math.Min(slots, free.Sum());
        int cursor = 0;
        while (remaining > 0)
        {
            foreach (var node in workers)
            {
                if (node.Games.Count >= node.Settings.Count) continue;
                while (free[cursor] == 0) cursor = (cursor + 1) % free.Length;
                node.Games.Add(new(Guid.NewGuid(), cursor));
                free[cursor]--;
                cursor = (cursor + 1) % free.Length;
                if (--remaining == 0) break;
            }
            // Rotate so paired workers do not always run different candidates.
            cursor = (cursor + 1) % free.Length;
        }
    }

    internal WorkPlan Poll(WorkerReport report, bool busy)
    {
        lock (gate)
        {
            if (report.Version != TrainingWorker.Version || report.Instance == Guid.Empty ||
                string.IsNullOrWhiteSpace(report.Name) || report.Name.Length > 64 ||
                report.Metrics?.Cores is not (>= 1 and <= 4096) || report.Metrics.Devices is not { Length: <= 32 }
                || report.Results is not { Length: <= 100 })
                throw new GameRuleException("worker", "Invalid worker or incompatible version.");
            if (!nodes.TryGetValue(report.Name, out var node))
            {
                if (nodes.Count >= 64) throw new GameRuleException("worker", "Worker limit reached.");
                nodes.Add(report.Name, node = new(report.Name));
            }
            if (!Online(node)) node.Games.Clear();
            else if (node.Instance != report.Instance)
                throw new GameRuleException("worker", "Worker name in use.");
            if (node.Settings.Device >= 0 && (node.Settings.Device >= report.Metrics.Devices.Length ||
                node.Metrics.Devices[node.Settings.Device].Name != report.Metrics.Devices[node.Settings.Device].Name))
                node.Settings = node.Settings with { Device = -1 };
            if (node.Settings.Threads > report.Metrics.Cores)
                node.Settings = node.Settings with { Threads = report.Metrics.Cores };
            node.Instance = report.Instance;
            node.Seen = time.GetUtcNow();
            node.Metrics = report.Metrics;
            if (report.Metrics.Failed)
            {
                node.Games.Clear();
                node.Settings = new(node.Settings.Name, 0);
            }
            var next = Progress;
            foreach (var result in report.Results)
            {
                if (failed || result?.Score is not { Games: 1, Wins: >= 0, Losses: >= 0, Draws: >= 0 } score) continue;
                int slot = node.Games.FindIndex(game => game.Id == result.Id);
                if (slot < 0) continue;
                int trial = node.Games[slot].Trial;
                node.Games.RemoveAt(slot);
                next = next.Record(score, trial);
                node.Completed++;
            }
            if (next != Progress)
            {
                try
                {
                    if (path != null) next.Save(path);
                    Progress = next;
                }
                catch
                {
                    failed = true;
                    foreach (var n in nodes.Values) { n.Games.Clear(); n.Settings = new(n.Settings.Name, 0); }
                    throw;
                }
            }
            Allocate();
            return new(node.Settings, [.. node.Games], node.Games.Count == 0 ? null : Progress, busy);
        }
    }
}
