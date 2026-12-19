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
    internal BotWeights MutateSkill(int skill, double scale)
    {
        double Change(double value)
        {
            double step = Random.Shared.NextDouble() * .08 * scale;
            int sign = Random.Shared.Next(2) == 0 ? -1 : 1;
            return Math.Abs(value + sign * step) <= .25 ? value + sign * step : value - sign * step;
        }
        return skill switch
        {
            0 => this with { Economy = Change(Economy) },
            1 => this with { Military = Change(Military) },
            2 => this with { Defense = Change(Defense) },
            3 => this with { Oasis = Change(Oasis) },
            4 => this with { Raid = Change(Raid) },
            _ => this with { Siege = Change(Siege) }
        };
    }

    internal BotWeights Mutate(double scale)
    {
        double Shift(double value, double step = .08, double min = -.25, double max = .25) =>
            Math.Clamp(value + (Random.Shared.NextDouble() * 2 - 1) * step * scale, min, max);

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

    internal static TribalWeights Build(Func<TribeType, BotWeights> pick) =>
        new(pick(TribeType.Romans), pick(TribeType.Germans), pick(TribeType.Greeks),
            pick(TribeType.Mongols), pick(TribeType.Persians));

    internal TribalWeights Mutate(double scale = 1) =>
        new(Romans.Mutate(scale), Germans.Mutate(scale), Greeks.Mutate(scale), Mongols.Mutate(scale), Persians.Mutate(scale));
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

public sealed record TrainingTrial(TribalWeights Weights, TrainingScore Baseline, int Id, TrainingScore? Validation = null,
    TrainingScore? Confirmation = null, string Method = "legacy", TribeScore[]? Tribes = null)
{
    internal TrainingScore Current => Confirmation ?? Validation ?? Baseline;
    internal int Target => Confirmation == null ? TrainingProgress.Sample : TrainingProgress.ConfirmationSample;
}
public sealed record GenerationResult(int Generation, int BaselineWins, int? ChampionWins, bool Promoted,
    int Candidates = 1, int Best = 1, int? ConfirmationWins = null, string Method = "legacy");

public sealed record TrainingProgress
{
    public const int Sample = 100;
    public const int RequiredWins = 60;
    public const int ConfirmationSample = 300;
    public const int ConfirmationWins = 180;
    public int Generation { get; init; } = 1;
    public int ChampionGeneration { get; init; }
    public int? ChampionBaselineWins { get; init; }
    public int Promotions { get; init; }
    public int Completed { get; init; }
    public TribalWeights Champion { get; init; }
    public TrainingTrial[] Trials { get; init; } = [new(new TribalWeights().Mutate(.35), new(), 1, Method: "refine")];
    public GenerationResult[] History { get; init; } = [];
    public DateTimeOffset[] PromotionTimes { get; init; } = [];

    public int SincePromotion { get; init; }
    public TrainingTrial[] Elites { get; init; } = [];
    public SavedChampion[] Previous { get; init; } = [];
    public TribeScore[]? ChampionTribes { get; init; }
    public TribeScore[]? TribeTotals { get; init; }
    public Dictionary<string, MethodStats> Methods { get; init; } = [];

    internal TrainingProgress AddCandidate() => this with
    {
        Generation = Generation + 1,
        Trials = [.. Trials, TrainingEvolution.Create(this)]
    };

    internal TrainingProgress Record(TrainingScore outcome, int id, DateTimeOffset now, long?[]? gaps = null)
    {
        int index = Array.FindIndex(Trials, t => t.Id == id);
        var trial = Trials[index];
        var current = trial.Current;
        var score = new TrainingScore(current.Wins + outcome.Wins, current.Losses + outcome.Losses,
            current.Draws + outcome.Draws, current.ScoreDifference + outcome.ScoreDifference);
        var next = this with { Completed = Completed + 1 };
        if (trial.Validation == null && gaps != null)
        {
            trial = trial with { Tribes = TribeScore.Add(trial.Tribes, gaps) };
            next = next with { TribeTotals = TribeScore.Add(TribeTotals, gaps) };
        }
        trial = trial.Confirmation != null ? trial with { Confirmation = score }
            : trial.Validation != null ? trial with { Validation = score } : trial with { Baseline = score };
        if (score.Games < trial.Target)
        {
            var trials = (TrainingTrial[])Trials.Clone();
            trials[index] = trial;
            return next with { Trials = trials };
        }

        var others = Trials.Where(t => t.Id != id);
        if (trial.Validation == null && score.Wins >= RequiredWins)
            return next with { Trials = [.. others, trial with { Validation = new() }] };
        if (trial.Validation != null && trial.Confirmation == null && score.Wins >= RequiredWins)
            return next with { Trials = [.. others, trial with { Confirmation = new() }] };

        bool promote = trial.Confirmation?.Wins >= ConfirmationWins;
        var result = new GenerationResult(id, trial.Baseline.Wins, trial.Validation?.Wins, promote,
            ConfirmationWins: trial.Confirmation?.Wins, Method: trial.Method);
        var stats = Methods.GetValueOrDefault(trial.Method) ?? new();
        var methods = new Dictionary<string, MethodStats>(Methods)
        {
            [trial.Method] = new(stats.Finished + 1, stats.Qualified + (trial.Validation == null ? 0 : 1),
                stats.Promoted + (promote ? 1 : 0))
        };
        next = next with
        {
            History = History.Append(result).TakeLast(100).ToArray(),
            Elites = Elites.Append(trial).OrderByDescending(t => t.Baseline.Wins)
                .ThenByDescending(t => t.Baseline.ScoreDifference).Take(10).ToArray(),
            Methods = methods, SincePromotion = promote ? 0 : SincePromotion + 1, Trials = others.ToArray()
        };
        if (!promote) return next;
        return next.ChangeChampion(new(id, trial.Weights, trial.Baseline.Wins, trial.Tribes)) with
        {
            Promotions = Promotions + 1,
            PromotionTimes = [.. PromotionTimes.Where(t => t > now.AddDays(-1)), now]
        };
    }

    internal TrainingProgress ChangeChampion(SavedChampion version) => this with
    {
        Previous = Previous.Where(v => v.Id != version.Id)
            .Append(new(ChampionGeneration, Champion, ChampionBaselineWins, ChampionTribes)).TakeLast(10).ToArray(),
        ChampionGeneration = version.Id, ChampionBaselineWins = version.BaselineWins,
        Champion = version.Weights, ChampionTribes = version.Tribes,
        Trials = Trials.Select(t => t.Validation == null ? t :
            t with { Validation = new(), Confirmation = null }).ToArray()
    };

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
        var challenge = root.TryGetProperty("Challenge", out var oldScore)
            ? oldScore.Deserialize<TrainingScore>()! : new TrainingScore();
        if (root.TryGetProperty("Trials", out var saved))
        {
            if (saved.GetArrayLength() == 0 || saved[0].TryGetProperty("Id", out _)) return progress;

            // Older batches shared a generation number and a single finalist.
            int finalist = root.TryGetProperty("Finalist", out var best) && best.ValueKind == JsonValueKind.Number
                ? best.GetInt32() : -1;
            int id = progress.Generation;
            var trials = new List<TrainingTrial>();
            if (finalist >= 0)
                trials.Add(progress.Trials[finalist] with { Id = id++, Validation = challenge });
            for (int i = 0; i < progress.Trials.Length; i++)
            {
                if (i == finalist) continue;
                var trial = progress.Trials[i];
                if (trial.Baseline.Games < Sample) trials.Add(trial with { Id = id });
                else if (trial.Baseline.Wins >= RequiredWins) trials.Add(trial with { Id = id, Validation = new() });
                else progress = progress with { History = progress.History
                    .Append(new GenerationResult(id, trial.Baseline.Wins, null, false)).TakeLast(10).ToArray() };
                id++;
            }
            return progress with { Trials = trials.ToArray(), Generation = id - 1 };
        }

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
            Champion = ReadWeights("Champion"), Trials = [new(ReadWeights("Candidate"), baseline,
                progress.Generation, baseline.Games == Sample ? challenge : null)]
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
    internal int StepsLeft;
    internal AI.Spatial.NodeThreatMap Map => Room.BotOrchestrator.IntelCache.ThreatMap;

    internal void AdvanceUntilBatch(bool batch = true)
    {
        if (Map.Pending) Room.FinishTrainingStep();
        while (StepsLeft > 0 && Room.Status == RoomStatus.Running)
        {
            StepsLeft--;
            if (Room.AdvanceStep(GameLoop.StepSeconds, batch)) break;
        }
    }

    internal FinishedGame Finish(Guid id, MatchResult result)
    {
        var gaps = new long?[TrainingEvolution.Tribes.Length];
        foreach (var rank in result.Rankings)
        {
            int tribe = (int)Room.Players[rank.PlayerId].Tribe;
            gaps[tribe] = (gaps[tribe] ?? 0) + (Challengers.Contains(rank.PlayerId) ? rank.Score : -rank.Score);
        }
        return new(id, new TrainingScore().Add(result, Challengers), gaps);
    }

    internal static TrainingMatch Create(TrainingProgress progress, int id)
    {
        var trial = progress.Trials.Single(t => t.Id == id);
        HashSet<Guid> challengers = [];
        var room = GameRoom.CreateTrainingMatch(challengers);
        room.Timings = new();
        room.BotOrchestrator.IntelCache.ThreatMap.Timings = room.Timings;
        room.BotOrchestrator.RegisterAgent(new UtilityV2BotAgent(
            trial.Validation != null ? progress.Champion : default, challengers, trial.Weights));
        return new(room, challengers);
    }
}
