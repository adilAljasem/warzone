namespace Warzone;

public sealed record TrainingSettings(string Name, int Count, int Speed = 5, int Threads = 1, int Device = -1);
public sealed record TrainingDevice(string Name, double Speedup);
public sealed record WorkerMetrics(int Cores, TrainingDevice[] Devices, int Active = 0, double Speed = 0,
    double Minutes = 0, double Cpu = 0, long MemoryMb = 0, double Economy = 0, double World = 0,
    double Bots = 0, double Spatial = 0, int Device = -1, long GpuBatches = 0, string? Warning = null, bool Failed = false, string? OpenClIssue = null);
public sealed record TrainingNode(TrainingSettings Settings, WorkerMetrics Metrics, bool Online, int Completed, int Assigned, int LastHour);
public sealed record TrainingStatus(TrainingProgress Progress, TrainingNode[] Nodes, bool Failed, int[] ActiveTrials, int PromotionsToday);
internal sealed record FinishedGame(Guid Id, TrainingScore Score);
internal sealed record WorkerReport(string Name, Guid Instance, string Version, WorkerMetrics Metrics, FinishedGame[] Results);
internal readonly record struct TrainingJob(Guid Id, int Trial, bool Validation);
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
        internal readonly Dictionary<long, int> Completions = [];

        internal void Prune(long minute)
        {
            foreach (long key in Completions.Keys.Where(k => k <= minute - 60).ToArray())
                Completions.Remove(key);
        }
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
        {
            var now = time.GetUtcNow();
            foreach (var node in nodes.Values) node.Prune(now.ToUnixTimeSeconds() / 60);
            var active = nodes.Values.Where(Online).SelectMany(n => n.Games).Select(g => g.Trial).Distinct().ToArray();
            return new(Progress, nodes.Values.Select(n => new TrainingNode(n.Settings, n.Metrics,
                Online(n), n.Completed, Online(n) ? n.Games.Count : 0, n.Completions.Values.Sum())).ToArray(),
                failed, active, Progress.PromotionTimes.Count(t => t > now.AddDays(-1)));
        }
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
        int slots = workers.Sum(n => n.Settings.Count - n.Games.Count);
        if (slots == 0) return;
        var reserved = workers.SelectMany(n => n.Games).GroupBy(g => g.Trial).ToDictionary(g => g.Key, g => g.Count());
        int cursor = 0;
        void Assign(TrainingTrial trial)
        {
            int available = TrainingProgress.Sample - (trial.Validation ?? trial.Baseline).Games
                - reserved.GetValueOrDefault(trial.Id);
            while (slots > 0 && available > 0)
            {
                var node = workers[cursor];
                cursor = (cursor + 1) % workers.Length;
                if (node.Games.Count >= node.Settings.Count) continue;
                node.Games.Add(new(Guid.NewGuid(), trial.Id, trial.Validation != null));
                slots--;
                available--;
            }
        }

        // Fill validations in qualification order, then finish partial baselines before mutating again.
        foreach (var trial in Progress.Trials.OrderByDescending(t => t.Validation != null))
        {
            Assign(trial);
            if (slots == 0) return;
        }
        while (slots > 0)
        {
            Progress = Progress.AddCandidate();
            Assign(Progress.Trials[^1]);
        }
    }

    internal WorkPlan Poll(WorkerReport report, bool busy)
    {
        lock (gate)
        {
            if (report.Version != TrainingWorker.Version)
                throw new GameRuleException("worker", $"Expected worker version {TrainingWorker.Version}.");
            if (report.Instance == Guid.Empty ||
                string.IsNullOrWhiteSpace(report.Name) || report.Name.Length > 64 ||
                report.Metrics?.Cores is not (>= 1 and <= 4096) || report.Metrics.Devices is not { Length: <= 32 }
                || report.Results is not { Length: <= 100 })
                throw new GameRuleException("worker", "Invalid worker report.");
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
            long minute = node.Seen.ToUnixTimeSeconds() / 60;
            foreach (var result in report.Results)
            {
                if (failed || result?.Score is not { Games: 1, Wins: >= 0, Losses: >= 0, Draws: >= 0 } score) continue;
                int slot = node.Games.FindIndex(game => game.Id == result.Id);
                if (slot < 0) continue;
                int trial = node.Games[slot].Trial;
                node.Games.RemoveAt(slot);
                int champion = next.ChampionGeneration;
                next = next.Record(score, trial, node.Seen);
                if (next.ChampionGeneration != champion)
                    foreach (var worker in nodes.Values) worker.Games.RemoveAll(g => g.Validation);
                node.Completed++;
            }
            if (next != Progress)
            {
                node.Prune(minute);
                node.Completions[minute] = node.Completions.GetValueOrDefault(minute) + next.Completed - Progress.Completed;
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
