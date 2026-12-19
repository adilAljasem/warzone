using System.Diagnostics;
using System.Text.Json;
using Warzone.AI.Core;
using Warzone.AI.Profiles;

namespace Warzone;

public sealed record BotTactics(
    double AttackDelay, double AttackInterval, double ReserveShare, double CavalryShare, double SpearShare,
    double MainHall, double Warehouse, double Barracks, double Stable, double SiegeWorkshop,
    double Smithy, double Hospital, double Wall, double Market)
{
    internal bool CanAttack(double elapsed, double protectionUntil, double lastAttack) =>
        elapsed >= protectionUntil + AttackDelay && elapsed >= lastAttack + AttackInterval;

    internal double BuildingPriority(BuildingType type) => type switch
    {
        BuildingType.MainHall => MainHall,
        BuildingType.Warehouse => Warehouse,
        BuildingType.Barracks => Barracks,
        BuildingType.Stable => Stable,
        BuildingType.SiegeWorkshop => SiegeWorkshop,
        BuildingType.Smithy => Smithy,
        BuildingType.Hospital => Hospital,
        BuildingType.Wall => Wall,
        BuildingType.Market => Market,
        _ => 0
    };
}

public readonly record struct BotWeights(double Economy, double Military, double Defense, double Oasis,
    double Raid, double Siege, BotTactics? Tactics = null)
{
    internal BotWeights Mutate()
    {
        static double Shift(double value, double step = .08, double min = -.25, double max = .25) =>
            Math.Clamp(value + (Random.Shared.NextDouble() * 2 - 1) * step, min, max);

        var t = Tactics;
        var tactics = new BotTactics(
            AttackDelay: Shift(t?.AttackDelay ?? 30, 30, 0, 180),
            AttackInterval: Shift(t?.AttackInterval ?? 10, 10, 0, 60),
            ReserveShare: Shift(t?.ReserveShare ?? .20, .10, 0, .50),
            CavalryShare: Shift(t?.CavalryShare ?? .45, .15, 0, 1),
            SpearShare: Shift(t?.SpearShare ?? .40, .15, 0, 1),
            MainHall: Shift(t?.MainHall ?? 0), Warehouse: Shift(t?.Warehouse ?? 0),
            Barracks: Shift(t?.Barracks ?? 0), Stable: Shift(t?.Stable ?? 0),
            SiegeWorkshop: Shift(t?.SiegeWorkshop ?? 0), Smithy: Shift(t?.Smithy ?? 0),
            Hospital: Shift(t?.Hospital ?? 0), Wall: Shift(t?.Wall ?? 0), Market: Shift(t?.Market ?? 0));
        return new(Shift(Economy), Shift(Military), Shift(Defense), Shift(Oasis), Shift(Raid), Shift(Siege), tactics);
    }

    internal BotPersonalityProfile Apply(BotPersonalityProfile p) => p with
    {
        EconomyBias = p.EconomyBias + Economy, MilitaryBias = p.MilitaryBias + Military,
        DefenseBias = p.DefenseBias + Defense, OasisBias = p.OasisBias + Oasis,
        RaidBias = p.RaidBias + Raid, SiegeBias = p.SiegeBias + Siege, Tactics = Tactics
    };
}

public readonly record struct TribalWeights(BotWeights Romans, BotWeights Germans, BotWeights Greeks,
    BotWeights Mongols, BotWeights Persians)
{
    internal BotWeights For(TribeType tribe) => tribe switch
    {
        TribeType.Romans => Romans,
        TribeType.Germans => Germans,
        TribeType.Greeks => Greeks,
        TribeType.Mongols => Mongols,
        TribeType.Persians => Persians,
        _ => throw new ArgumentOutOfRangeException(nameof(tribe))
    };

    internal TribalWeights Mutate() =>
        new(Romans.Mutate(), Germans.Mutate(), Greeks.Mutate(), Mongols.Mutate(), Persians.Mutate());
}

public sealed record TrainingScore(int Wins = 0, int Losses = 0, int Draws = 0, long ScoreDifference = 0)
{
    public int Games => Wins + Losses + Draws;

    public double AverageScoreGap => Games == 0 ? 0 : ScoreDifference / (4d * Games);

    internal TrainingScore Add(MatchResult result, HashSet<Guid> challengers)
    {
        var winners = result.WinnerIds;
        long difference = result.Rankings.Sum(r => challengers.Contains(r.PlayerId) ? r.Score : -r.Score);
        var score = this with { ScoreDifference = ScoreDifference + difference };
        int wins = winners.Count(challengers.Contains);
        if (winners.Length == 0 || (wins > 0 && wins < winners.Length)) return score with { Draws = Draws + 1 };
        return wins > 0 ? score with { Wins = Wins + 1 } : score with { Losses = Losses + 1 };
    }
}

public sealed record GenerationResult(int Generation, int BaselineWins, int? ChampionWins, bool Promoted);

public sealed record TrainingProgress
{
    public const int Sample = 100;
    public const int RequiredWins = 60;
    public int Generation { get; init; } = 1;
    public int ChampionGeneration { get; init; }
    public int? ChampionBaselineWins { get; init; }
    public int Promotions { get; init; }
    public int Completed { get; init; }
    public TribalWeights Champion { get; init; }
    public TribalWeights Candidate { get; init; } = new TribalWeights().Mutate();
    public TrainingScore Baseline { get; init; } = new();
    public TrainingScore Challenge { get; init; } = new();
    public GenerationResult[] History { get; init; } = [];
    public bool Validating => Baseline.Games == Sample;
    public int Remaining => Sample - (Validating ? Challenge : Baseline).Games;

    // (1+1) evolution strategy. A fresh second sample must also beat the incumbent.
    internal TrainingProgress Record(MatchResult match, HashSet<Guid> challengers)
    {
        var next = this with
        {
            Completed = Completed + 1,
            Baseline = Validating ? Baseline : Baseline.Add(match, challengers),
            Challenge = Validating ? Challenge.Add(match, challengers) : Challenge
        };
        if (next.Baseline.Games < Sample || (next.Baseline.Wins >= RequiredWins && next.Remaining > 0)) return next;

        bool promote = next.Challenge.Wins >= RequiredWins;
        var champion = promote ? Candidate : Champion;
        var result = new GenerationResult(Generation, next.Baseline.Wins, Validating ? next.Challenge.Wins : null, promote);
        return new TrainingProgress
        {
            Completed = next.Completed, Generation = Generation + 1,
            ChampionGeneration = promote ? Generation : ChampionGeneration,
            ChampionBaselineWins = promote ? next.Baseline.Wins : ChampionBaselineWins,
            Promotions = Promotions + (promote ? 1 : 0), Champion = champion, Candidate = champion.Mutate(),
            History = History.Append(result).TakeLast(10).ToArray()
        };
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    internal static TrainingProgress Load(string path)
    {
        if (!File.Exists(path)) return new();
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var root = file.RootElement;
        var progress = root.Deserialize<TrainingProgress>() ?? throw new JsonException("Empty training state");
        if (!root.GetProperty("Champion").TryGetProperty("Economy", out _)) return progress;

        // Old saves used one shared profile. Finish the current trial with its original weights.
        TribalWeights Expand(string key)
        {
            var shared = root.GetProperty(key).Deserialize<BotWeights>();
            return new(shared, shared, shared, shared, shared);
        }
        return progress with { Champion = Expand("Champion"), Candidate = Expand("Candidate") };
    }
}

public sealed record TrainingSettings(int Count, int Speed);
public sealed record TrainingStatus(TrainingProgress Progress, TrainingSettings Settings,
    int Active = 0, double ActualSpeed = 0, double AverageMinutes = 0, bool Failed = false);

internal sealed class BotTraining
{
    internal bool LoadFailed { get; set; }
    internal volatile TrainingSettings Settings = new(0, 5);
    internal volatile TrainingStatus Status = new(new(), new(0, 5));

    internal void Configure(int count, int speed)
    {
        if (LoadFailed) throw new GameRuleException("training", "Cannot read training state. Check server logs.");
        if (count is < 0 or > 100 || speed is not (1 or 5 or 10 or 20))
            throw new GameRuleException("training", "Invalid training count or speed.");
        Settings = new(count, speed);
    }
}

internal sealed record TrainingMatch(GameRoom Room, HashSet<Guid> Challengers)
{
    internal static TrainingMatch Create(TrainingProgress progress)
    {
        HashSet<Guid> challengers = [];
        var room = GameRoom.CreateTrainingMatch(challengers);
        room.BotOrchestrator.RegisterAgent(new UtilityV2BotAgent(
            progress.Validating ? progress.Champion : default, challengers, progress.Candidate));
        return new(room, challengers);
    }
}

internal sealed class TrainingWorker(GameServer server, ILogger<TrainingWorker> logger) : BackgroundService
{
    private readonly BotTraining training = server.Training;
    private readonly List<TrainingMatch> matches = [];
    private readonly string path = Path.GetFullPath("bot-training/evolution-v1.json");

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try { training.Status = new(TrainingProgress.Load(path), training.Settings); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Cannot load bot training state. Training disabled.");
            training.LoadFailed = true;
            training.Status = training.Status with { Failed = true };
            return Task.CompletedTask;
        }
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var settings = training.Settings;
            var progress = training.Status.Progress;
            if (settings.Count == 0)
            {
                matches.Clear();
                training.Status = new(progress, settings, Failed: training.Status.Failed);
                await Task.Delay(500, stoppingToken);
                continue;
            }

            try
            {
                var watch = Stopwatch.StartNew();
                int target = Math.Min(settings.Count, progress.Remaining);
                if (matches.Count > target) matches.RemoveRange(target, matches.Count - target);
                // Ramp up allocations. Never schedule more matches than the current sample needs.
                for (int i = 0; i < 5 && matches.Count < target; i++) matches.Add(TrainingMatch.Create(progress));

                bool busy = server.HasOnlinePlayers();
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / (busy ? 4 : 2)),
                    CancellationToken = stoppingToken
                };
                Parallel.ForEach(matches, options, match =>
                {
                    if (match.Room.SpeedMultiplier != settings.Speed) match.Room.AdminSetSpeed(settings.Speed);
                    match.Room.Advance(GameLoop.StepSeconds);
                });

                foreach (var match in matches)
                    if (match.Room.Result is { } result)
                        progress = progress.Record(result, match.Challengers);
                if (matches.RemoveAll(m => m.Room.Result != null) > 0) progress.Save(path);

                double minutes = matches.Count == 0 ? 0 : matches.Average(m => m.Room.ElapsedSeconds) / 60;
                double delay = Math.Max(busy ? 25 : 5, 250 - watch.Elapsed.TotalMilliseconds);
                await Task.Delay(TimeSpan.FromMilliseconds(delay), stoppingToken);
                training.Status = new(progress, settings, matches.Count,
                    settings.Speed * GameLoop.StepSeconds / watch.Elapsed.TotalSeconds, minutes);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bot training stopped");
                training.Configure(0, settings.Speed);
                training.Status = new(training.Status.Progress, training.Settings, Failed: true);
            }
        }
    }
}
