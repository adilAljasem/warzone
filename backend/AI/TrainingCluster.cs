namespace Warzone;

public sealed record TrainingSettings(string Name, int Count, int Speed = 5, int Threads = 1, int Device = -1,
    bool Dedicated = false, bool AutoTune = false);
public sealed record TrainingDevice(string Name, double Speedup, string Backend = "OpenCL");
public sealed record GpuUsage(int Percent, int UsedMiB, int TotalMiB);
public sealed record BatchMetrics(double PairsPerSecond, double BatchesPerSecond, double RoomsPerBatch, double Milliseconds);
public sealed record TrainingProfile(int ThreadLimit, int PeakThreads, double AverageThreads, bool Protected,
    double StepsPerSecond, double PollMs, double QueueMs, double GpuWaitMs, double GcPauseMsPerSecond,
    double AllocatedMiBPerSecond, int Collections, int PendingResults);
public sealed record WorkerMetrics(int Cores, TrainingDevice[] Devices, int Active = 0, double Speed = 0,
    double Minutes = 0, double Cpu = 0, long MemoryMb = 0, double Economy = 0, double World = 0,
    double Bots = 0, double Spatial = 0, int Device = -1, long GpuBatches = 0, string? Warning = null, bool Failed = false, string? OpenClIssue = null, BatchMetrics? Batch = null, GpuUsage? Gpu = null, TrainingProfile? Profile = null);
public sealed record TrainingNode(TrainingSettings Settings, WorkerMetrics Metrics, bool Online, int Completed, int Assigned, int LastHour, int LastMinute, int Target);
public sealed record TrainingStatus(TrainingProgress Progress, TrainingNode[] Nodes, bool Failed, int[] ActiveTrials, int PromotionsToday);
internal sealed record FinishedGame(Guid Id, TrainingScore Score, long?[]? TribeGaps = null);
internal sealed record WorkerReport(string Name, Guid Instance, string Version, WorkerMetrics Metrics, FinishedGame[] Results);
internal readonly record struct TrainingJob(Guid Id, int Trial, bool Validation, int Seed = 0, bool Swap = false, int FocusTribe = -1, int Slot = 0);
internal sealed record WorkPlan(TrainingSettings Settings, TrainingJob[] Games, TrainingProgress? Progress, bool Busy);

internal sealed class BotTraining(TimeProvider time)
{
    internal const int MaxGames = 500;
    private readonly Dictionary<string, (DateTimeOffset Expires, string? Name, Guid Instance)> pairings = [];

    internal string PairDesktop()
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            foreach (var key in pairings.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToArray())
                pairings.Remove(key);
            if (pairings.Count >= 64) throw new GameRuleException("training", "Too many pairing codes.");
            var code = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            pairings[code] = (now.AddMinutes(5), null, Guid.Empty);
            return code;
        }
    }

    internal bool CanPair(string code)
    {
        lock (gate) return pairings.TryGetValue(code, out var session) && session.Expires > time.GetUtcNow();
    }

    private sealed class Node(string name)
    {
        internal TrainingSettings Settings = new(name, 0);
        internal WorkerMetrics Metrics = new(0, []);
        internal Guid Instance;
        internal DateTimeOffset Seen;
        internal int Completed;
        internal int Target;
        private DateTimeOffset sampleStart;
        private double rateSum, previousRate;
        private int samples, previousTarget;
        private bool? protectedMode;

        internal void ResetTarget()
        {
            Target = Settings.AutoTune ? Math.Min(Settings.Count, Math.Max(8, Settings.Threads * 4)) : Settings.Count;
            previousRate = 0;
            protectedMode = null;
            ResetSample();
        }

        private void ResetSample()
        {
            sampleStart = default;
            rateSum = 0;
            samples = 0;
        }

        internal void Tune()
        {
            if (!Settings.AutoTune || Settings.Count == 0 || Metrics.Profile is not { } p) return;
            if (protectedMode != p.Protected)
            {
                ResetSample();
                previousRate = 0;
                protectedMode = p.Protected;
            }
            // Drain excess leases naturally and avoid sampling while rooms are starting up.
            if (Games.Count != Target || Metrics.Active < Target * .85 || p.StepsPerSecond <= 0) return;
            if (Seen < sampleStart) return;
            if (sampleStart == default) sampleStart = Seen;
            rateSum += p.StepsPerSecond;
            if (++samples < 8 || Seen - sampleStart < TimeSpan.FromSeconds(15)) return;
            double rate = rateSum / samples;
            ResetSample();
            if (previousRate > 0 && rate < previousRate * 1.05)
            {
                Target = previousTarget;
                previousRate = 0;
                sampleStart = Seen.AddSeconds(45);
                return;
            }
            previousRate = rate;
            previousTarget = Target;
            Target = Math.Min(Settings.Count, Target + Math.Max(4, Target / 2));
            if (Target == previousTarget) previousRate = 0;
        }
        internal readonly Queue<(DateTimeOffset At, int Count)> Recent = [];
        internal readonly Dictionary<long, int> Completions = [];

        internal void Prune(DateTimeOffset now)
        {
            long minute = now.ToUnixTimeSeconds() / 60;
            while (Recent.TryPeek(out var item) && item.At <= now.AddMinutes(-1)) Recent.Dequeue();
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
            foreach (var node in nodes.Values) node.Prune(now);
            var active = nodes.Values.Where(Online).SelectMany(n => n.Games).Select(g => g.Trial).Distinct().ToArray();
            return new(Progress, nodes.Values.Select(n => new TrainingNode(n.Settings, n.Metrics,
                Online(n), n.Completed, Online(n) ? n.Games.Count : 0, n.Completions.Values.Sum(), n.Recent.Sum(r => r.Count), n.Target)).ToArray(),
                failed, active, Progress.PromotionTimes.Count(t => t > now.AddDays(-1)));
        }
    }

    internal void RestoreChampion(int id, int expected)
    {
        lock (gate)
        {
            var version = Progress.Previous.SingleOrDefault(v => v.Id == id);
            if (failed || version == null || Progress.ChampionGeneration != expected)
                throw new GameRuleException("training", "Champion changed or version unavailable.");
            var next = Progress.ChangeChampion(version);
            if (path != null) next.Save(path);
            Progress = next;
            var activeIds = next.Trials.Select(t => t.Id).ToHashSet();
            foreach (var node in nodes.Values) node.Games.RemoveAll(g => g.Validation || !activeIds.Contains(g.Trial));
            Allocate();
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
                    || s.Count is < 0 or > MaxGames || s.Speed is not (0 or 1 or 5 or 10 or 20)
                    || s.Count > 0 && (!Online(node) || s.Threads < 1 || s.Threads > node.Metrics.Cores
                        || s.Device < -1 || s.Device >= node.Metrics.Devices.Length))
                    throw new GameRuleException("training", "Check worker availability, limits and devices.");
            }
            foreach (var s in changes)
            {
                var node = nodes[s.Name];
                var settings = s.Count == 0 ? new(node.Settings.Name, 0) : s;
                if (node.Settings != settings)
                {
                    node.Settings = settings;
                    node.ResetTarget();
                }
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
        int slots = workers.Sum(n => Math.Max(0, n.Target - n.Games.Count));
        if (slots == 0) return;
        var reserved = workers.SelectMany(n => n.Games).GroupBy(g => g.Trial).ToDictionary(g => g.Key, g => g.Count());
        int cursor = 0;
        void Assign(TrainingTrial trial)
        {
            int available = Math.Max(0, trial.Target - trial.Current.Games - reserved.GetValueOrDefault(trial.Id));
            int stage = trial.Stage;
            int seedBase = trial.SeedBase != 0 ? trial.SeedBase : trial.Id;
            int focus = trial.FocusTribe ?? -1;
            if (available == 0) return;
            // Reissue only missing sides after a disconnect, capacity change or restart.
            var used = trial.OccupiedSlots();
            foreach (var worker in workers)
                foreach (var job in worker.Games)
                    if (job.Trial == trial.Id) used[job.Slot] = true;
            int seq = 0;
            while (slots > 0 && available > 0)
            {
                var node = workers[cursor];
                cursor = (cursor + 1) % workers.Length;
                if (node.Games.Count >= node.Target) continue;
                while (used[seq]) seq++;
                int pairIndex = seq / 2;
                bool swap = (seq & 1) == 1;
                int seed = trial.Method == "benchmark"
                    ? 104729 + pairIndex * 7919
                    : unchecked(seedBase + stage * 1000003 + pairIndex * 7919);
                if (seed == 0) seed = 1;
                node.Games.Add(new(Guid.NewGuid(), trial.Id, trial.Validation != null, seed, swap, focus, seq++));
                slots--;
                available--;
            }
        }

        // Fill confirmations, champion benchmarks, then validations, then baseline screenings before creating new candidates.
        foreach (var trial in Progress.Trials
            .OrderByDescending(t => t.Confirmation != null)
            .ThenByDescending(t => t.Method == "benchmark")
            .ThenByDescending(t => t.Validation != null))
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

    internal WorkPlan Poll(WorkerReport report, bool busy, string? desktopCode = null)
    {
        lock (gate)
        {
            string expected = desktopCode == null ? TrainingWorker.Version : TrainingWorker.DesktopVersion;
            if (report.Version != expected)
                throw new GameRuleException("worker", $"Expected worker version {expected}.");
            if (report.Instance == Guid.Empty ||
                string.IsNullOrWhiteSpace(report.Name) || report.Name.Length > 64 ||
                report.Metrics?.Cores is not (>= 1 and <= 4096) || report.Metrics.Devices is not { Length: <= 32 }
                || report.Results is not { Length: <= MaxGames })
                throw new GameRuleException("worker", "Invalid worker report.");
            if (desktopCode != null)
            {
                if (!report.Name.StartsWith("win-", StringComparison.Ordinal) ||
                    !pairings.TryGetValue(desktopCode, out var session) || session.Expires <= time.GetUtcNow() ||
                    session.Name != null && (session.Name != report.Name || session.Instance != report.Instance))
                    throw new GameRuleException("worker", "Invalid desktop session.");
                pairings[desktopCode] = (time.GetUtcNow().AddMinutes(5), report.Name, report.Instance);
            }
            if (!nodes.TryGetValue(report.Name, out var node))
            {
                if (nodes.Count >= 64) throw new GameRuleException("worker", "Worker limit reached.");
                nodes.Add(report.Name, node = new(report.Name));
            }
            if (!Online(node)) node.Games.Clear();
            else if (node.Instance != report.Instance)
                throw new GameRuleException("worker", "Worker name in use.");
            var previous = node.Settings;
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
            if (node.Settings != previous) node.ResetTarget();
            node.Tune();
            var next = Progress;
            long minute = node.Seen.ToUnixTimeSeconds() / 60;
            foreach (var result in report.Results)
            {
                if (failed || result?.Score is not { Games: 1, Wins: >= 0, Losses: >= 0, Draws: >= 0 } score) continue;
                if (result.TribeGaps != null && result.TribeGaps.Length != TrainingEvolution.Tribes.Length) continue;
                int slot = node.Games.FindIndex(game => game.Id == result.Id);
                if (slot < 0) continue;
                var job = node.Games[slot];
                int trial = job.Trial;
                node.Games.RemoveAt(slot);
                int champion = next.ChampionGeneration;
                int beforeStage = next.Trials.FirstOrDefault(t => t.Id == trial)?.Stage ?? -1;
                next = next.Record(score, trial, node.Seen, result.TribeGaps, job.Slot);
                if (next.ChampionGeneration != champion)
                {
                    var activeIds = next.Trials.Select(t => t.Id).ToHashSet();
                    foreach (var worker in nodes.Values) worker.Games.RemoveAll(g => g.Validation || !activeIds.Contains(g.Trial));
                }
                else
                {
                    var afterTrial = next.Trials.FirstOrDefault(t => t.Id == trial);
                    if (afterTrial == null || afterTrial.Stage != beforeStage)
                    {
                        foreach (var worker in nodes.Values) worker.Games.RemoveAll(g => g.Trial == trial);
                    }
                }
                node.Completed++;
            }
            if (next != Progress)
            {
                node.Prune(node.Seen);
                node.Recent.Enqueue((node.Seen, next.Completed - Progress.Completed));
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
            if (node.Games.Count == 0) return new(node.Settings, [], null, busy);
            // Focused finalists use past champions for the other tribes on both sides.
            var ids = node.Games.Select(g => g.Trial).ToHashSet();
            var trials = Progress.Trials.Where(t => ids.Contains(t.Id)).ToArray();
            var plan = Progress with
            {
                Trials = trials,
                Previous = trials.Any(t => t.Confirmation != null && t.FocusTribe != null)
                    ? Progress.Previous.TakeLast(5).ToArray() : [],
                Elites = [], History = [], Benchmarks = [], PromotionTimes = [], Methods = [], Es = null
            };
            return new(node.Settings, [.. node.Games], plan, busy);
        }
    }
}
