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

public sealed record TrainingTrial(TribalWeights Weights, TrainingScore Baseline);
public sealed record GenerationResult(int Generation, int BaselineWins, int? ChampionWins, bool Promoted,
    int Candidates = 1, int Best = 1);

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
    public TrainingTrial[] Trials { get; init; } = [new(new TribalWeights().Mutate(), new())];
    public TrainingScore Challenge { get; init; } = new();
    public GenerationResult[] History { get; init; } = [];
    public int? Finalist { get; init; }
    public bool Validating => Finalist.HasValue;
    internal TribalWeights Candidate => Trials[Finalist ?? 0].Weights;
    internal TrainingScore Baseline => Trials[Finalist ?? 0].Baseline;

    // All mutations in this generation descend from the same frozen champion.
    internal TrainingProgress Expand(int capacity)
    {
        int count = (capacity + Sample - 1) / Sample;
        if (Validating || count <= Trials.Length) return this;
        var trials = new TrainingTrial[count];
        Trials.CopyTo(trials, 0);
        for (int i = Trials.Length; i < count; i++) trials[i] = new(Champion.Mutate(), new());
        return this with { Trials = trials };
    }

    internal TrainingProgress Record(MatchResult match, HashSet<Guid> challengers) =>
        Record(new TrainingScore().Add(match, challengers), Finalist ?? 0);

    internal TrainingProgress Record(TrainingScore outcome, int index)
    {
        var current = Validating ? Challenge : Trials[index].Baseline;
        var score = new TrainingScore(current.Wins + outcome.Wins, current.Losses + outcome.Losses,
            current.Draws + outcome.Draws, current.ScoreDifference + outcome.ScoreDifference);
        var next = this with { Completed = Completed + 1 };
        if (Finalist is int finalist)
        {
            next = next with { Challenge = score };
            return score.Games < Sample ? next : next.Finish(finalist);
        }

        var trials = (TrainingTrial[])Trials.Clone();
        trials[index] = trials[index] with { Baseline = score };
        next = next with { Trials = trials };
        if (trials.Any(t => t.Baseline.Games < Sample)) return next;

        int best = Enumerable.Range(0, trials.Length)
            .OrderByDescending(i => trials[i].Baseline.Wins)
            .ThenByDescending(i => trials[i].Baseline.ScoreDifference).First();
        return trials[best].Baseline.Wins >= RequiredWins ? next with { Finalist = best } : next.Finish(best);
    }

    private TrainingProgress Finish(int best)
    {
        bool promote = Challenge.Wins >= RequiredWins;
        var winner = Trials[best];
        var champion = promote ? winner.Weights : Champion;
        var result = new GenerationResult(Generation, winner.Baseline.Wins, Validating ? Challenge.Wins : null,
            promote, Trials.Length, best + 1);
        return new TrainingProgress
        {
            Completed = Completed, Generation = Generation + 1,
            ChampionGeneration = promote ? Generation : ChampionGeneration,
            ChampionBaselineWins = promote ? winner.Baseline.Wins : ChampionBaselineWins,
            Promotions = Promotions + (promote ? 1 : 0), Champion = champion,
            Trials = [new(champion.Mutate(), new())],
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
        if (root.TryGetProperty("Trials", out _)) return progress;

        // A legacy file contains one trial, possibly already in validation.
        TribalWeights ReadWeights(string key)
        {
            var value = root.GetProperty(key);
            if (value.TryGetProperty("Romans", out _) || value.TryGetProperty("Germans", out _) ||
                value.TryGetProperty("Greeks", out _) || value.TryGetProperty("Mongols", out _) ||
                value.TryGetProperty("Persians", out _)) return value.Deserialize<TribalWeights>();
            var shared = value.Deserialize<BotWeights>();
            return new(shared, shared, shared, shared, shared);
        }
        var baseline = root.GetProperty("Baseline").Deserialize<TrainingScore>()!;
        return progress with
        {
            Champion = ReadWeights("Champion"), Trials = [new(ReadWeights("Candidate"), baseline)],
            Finalist = baseline.Games == Sample ? 0 : null
        };
    }
}

internal sealed class TrainingTimings
{
    internal long Economy, World, Bots, Spatial;
    internal void Measure(ref long start, ref long counter)
    {
        long now = Stopwatch.GetTimestamp();
        counter += now - start;
        start = now;
    }
}

internal sealed record TrainingMatch(GameRoom Room, HashSet<Guid> Challengers)
{
    internal static TrainingMatch Create(TrainingProgress progress, int index = 0)
    {
        HashSet<Guid> challengers = [];
        var room = GameRoom.CreateTrainingMatch(challengers);
        room.Timings = new();
        room.BotOrchestrator.IntelCache.ThreatMap.Timings = room.Timings;
        room.BotOrchestrator.RegisterAgent(new UtilityV2BotAgent(
            progress.Validating ? progress.Champion : default, challengers, progress.Trials[index].Weights));
        return new(room, challengers);
    }
}
