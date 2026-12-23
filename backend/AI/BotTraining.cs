using System.Diagnostics;
using System.Text.Json;
using Warzone.AI.Core;
using Warzone.AI.Profiles;

namespace Warzone;

public sealed record BotTactics(
    double AttackDelay, double AttackInterval, double ReserveShare, double CavalryShare, double SpearShare,
    double MainHall, double Warehouse, double Barracks, double Stable, double SiegeWorkshop,
    double Smithy, double Hospital, double Wall, double Market,
    double? SiegePowerMultiplier = null, double? BoomWindowMultiplier = null,
    double? RetreatBias = null, double? DiplomacyBias = null,
    double Preservation = .5, double Patience = .5, double Opportunism = .5, double LeaderPressure = .5)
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
        int index = ((skill % TrainingEvolution.ParamCount) + TrainingEvolution.ParamCount) % TrainingEvolution.ParamCount;
        double Change(double value, double step = .08, double min = -.55, double max = .55)
        {
            double delta = Math.Max(1e-4, Random.Shared.NextDouble() * step * scale);
            int sign = Random.Shared.Next(2) == 0 ? -1 : 1;
            double candidate = value + sign * delta;
            if (candidate < min || candidate > max) candidate = value - sign * delta;
            return Math.Clamp(candidate, min, max);
        }

        if (index < 6)
        {
            return index switch
            {
                0 => this with { Economy = Change(Economy) },
                1 => this with { Military = Change(Military) },
                2 => this with { Defense = Change(Defense) },
                3 => this with { Oasis = Change(Oasis) },
                4 => this with { Raid = Change(Raid) },
                _ => this with { Siege = Change(Siege) }
            };
        }

        var t = Tactics ?? new BotTactics(30, 10, .20, .45, .40, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1.0, 1.0, 0.0, 0.0);
        var updated = index switch
        {
            6 => t with { AttackDelay = Change(t.AttackDelay, 30, 0, 180) },
            7 => t with { AttackInterval = Change(t.AttackInterval, 10, 0, 60) },
            8 => t with { ReserveShare = Change(t.ReserveShare, .10, 0, .50) },
            9 => t with { CavalryShare = Change(t.CavalryShare, .15, 0, 1) },
            10 => t with { SpearShare = Change(t.SpearShare, .15, 0, 1) },
            11 => t with { MainHall = Change(t.MainHall) },
            12 => t with { Warehouse = Change(t.Warehouse) },
            13 => t with { Barracks = Change(t.Barracks) },
            14 => t with { Stable = Change(t.Stable) },
            15 => t with { SiegeWorkshop = Change(t.SiegeWorkshop) },
            16 => t with { Smithy = Change(t.Smithy) },
            17 => t with { Hospital = Change(t.Hospital) },
            18 => t with { Wall = Change(t.Wall) },
            19 => t with { Market = Change(t.Market) },
            20 => t with { SiegePowerMultiplier = Change(t.SiegePowerMultiplier ?? 1.0, .18, .65, 1.50) },
            21 => t with { BoomWindowMultiplier = Change(t.BoomWindowMultiplier ?? 1.0, .24, .40, 1.60) },
            22 => t with { RetreatBias = Change(t.RetreatBias ?? 0.0, .08, -.20, .20) },
            23 => t with { DiplomacyBias = Change(t.DiplomacyBias ?? 0.0, .10, -.25, .25) },
            24 => t with { Preservation = Change(t.Preservation, .3, 0, 1) },
            25 => t with { Patience = Change(t.Patience, .3, 0, 1) },
            26 => t with { Opportunism = Change(t.Opportunism, .3, 0, 1) },
            _ => t with { LeaderPressure = Change(t.LeaderPressure, .3, 0, 1) }
        };
        return this with { Tactics = updated };
    }

    internal BotWeights Mutate(double scale)
    {
        double Shift(double value, double step = .08, double min = -.55, double max = .55) =>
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
            Hospital: Shift(t?.Hospital ?? 0), Wall: Shift(t?.Wall ?? 0), Market: Shift(t?.Market ?? 0),
            SiegePowerMultiplier: Shift(t?.SiegePowerMultiplier ?? 1.0, .18, .65, 1.50),
            BoomWindowMultiplier: Shift(t?.BoomWindowMultiplier ?? 1.0, .24, .40, 1.60),
            RetreatBias: Shift(t?.RetreatBias ?? 0.0, .08, -.20, .20),
            DiplomacyBias: Shift(t?.DiplomacyBias ?? 0.0, .10, -.25, .25),
            Preservation: Shift(t?.Preservation ?? .5, .3, 0, 1),
            Patience: Shift(t?.Patience ?? .5, .3, 0, 1),
            Opportunism: Shift(t?.Opportunism ?? .5, .3, 0, 1),
            LeaderPressure: Shift(t?.LeaderPressure ?? .5, .3, 0, 1));
        return new(Shift(Economy), Shift(Military), Shift(Defense), Shift(Oasis), Shift(Raid), Shift(Siege), tactics);
    }

    internal BotPersonalityProfile Apply(BotPersonalityProfile p) => p with
    {
        EconomyBias = p.EconomyBias + Economy, MilitaryBias = p.MilitaryBias + Military,
        DefenseBias = p.DefenseBias + Defense, OasisBias = p.OasisBias + Oasis,
        RaidBias = p.RaidBias + Raid, SiegeBias = p.SiegeBias + Siege,
        DiplomacyTrust = Math.Clamp(p.DiplomacyTrust + (Tactics?.DiplomacyBias ?? 0), 0.05, 0.95),
        Tactics = Tactics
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

    public double EffectiveWins => Wins + 0.5 * Draws;

    public double WinRate => Games == 0 ? 0.5 : EffectiveWins / Games;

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

    // Pure signal for single-tribe focused training: removes coin-flip noise when a symmetric non-focus tribe wins the FFA.
    internal TrainingScore AddFocused(MatchResult result, HashSet<Guid> challengers,
        IReadOnlyDictionary<Guid, RoomPlayer> players, TribeType focus)
    {
        long focusDiff = 0;
        foreach (var rank in result.Rankings)
        {
            if (players.TryGetValue(rank.PlayerId, out var p) && p.Tribe == focus)
                focusDiff += challengers.Contains(rank.PlayerId) ? rank.Score : -rank.Score;
        }
        // Scale 2-vs-2 focusDiff by 2 so AverageScoreGap = ScoreDifference / (4 * Games) equals per-bot score gap of the focused tribe.
        var score = this with { ScoreDifference = ScoreDifference + focusDiff * 2 };

        bool challengerWon = false, opponentWon = false;
        foreach (var winnerId in result.WinnerIds)
        {
            if (!players.TryGetValue(winnerId, out var p) || p.Tribe != focus) continue;
            if (challengers.Contains(winnerId)) challengerWon = true;
            else opponentWon = true;
        }
        if (challengerWon || opponentWon)
        {
            if (challengerWon && opponentWon) return score with { Draws = Draws + 1 };
            return challengerWon ? score with { Wins = Wins + 1 } : score with { Losses = Losses + 1 };
        }
        if (focusDiff > 0) return score with { Wins = Wins + 1 };
        if (focusDiff < 0) return score with { Losses = Losses + 1 };
        return score with { Draws = Draws + 1 };
    }
}

internal enum StageDecision { Continue, Pass, Reject }

public sealed record TrainingTrial(TribalWeights Weights, TrainingScore Baseline, int Id, TrainingScore? Validation = null,
    TrainingScore? Confirmation = null, string Method = "legacy", TribeScore[]? Tribes = null,
    int? FocusTribe = null, int SeedBase = 0, TribeScore[]? VsChampionTribes = null)
{
    public bool[]? FinishedSlots { get; init; }

    internal bool[] OccupiedSlots()
    {
        if (FinishedSlots != null) return (bool[])FinishedSlots.Clone();
        var slots = new bool[Target];
        // Legacy saves only recorded how many games had finished.
        Array.Fill(slots, true, 0, Math.Min(Current.Games, Target));
        return slots;
    }

    internal TrainingScore Current => Confirmation ?? Validation ?? Baseline;
    internal int Stage => Confirmation != null ? 2 : Validation != null ? 1 : 0;
    internal int Target => Confirmation != null ? TrainingProgress.ConfirmationSample
        : Validation != null ? TrainingProgress.ValidationSample
        : TrainingProgress.BaselineSample;
}

public sealed record GenerationResult(int Generation, int BaselineWins, int? ChampionWins, bool Promoted,
    int Candidates = 1, int Best = 1, int? ConfirmationWins = null, string Method = "legacy",
    int BaselineGames = 100, int? ValidationGames = null, int? ConfirmationGames = null, int? FocusTribe = null, int EvaluationVersion = 1);

public sealed record TrainingProgress
{
    public const int BaselineSample = 60;
    public const int BaselineRequiredWins = 33; // 55.0%
    public const int ValidationSample = 80;
    public const int ValidationRequiredWins = 43; // 53.75%
    public const int ConfirmationSample = 200;
    public const int ConfirmationWins = 118; // 59.0%

    // Aliases retained for compatibility with external references.
    public const int Sample = BaselineSample;
    public const int RequiredWins = BaselineRequiredWins;

    public int Generation { get; init; } = 1;
    public int ChampionGeneration { get; init; }
    public int? ChampionBaselineWins { get; init; }
    public int Promotions { get; init; }
    public int Completed { get; init; }
    public TribalWeights Champion { get; init; }
    public TrainingTrial[] Trials { get; init; } = [new(new TribalWeights().Mutate(.35), new(), 1, Method: "refine", SeedBase: 1)];
    public GenerationResult[] History { get; init; } = [];
    public DateTimeOffset[] PromotionTimes { get; init; } = [];

    public int SincePromotion { get; init; }
    public TrainingTrial[] Elites { get; init; } = [];
    public SavedChampion[] Previous { get; init; } = [];
    public TribeScore[]? ChampionTribes { get; init; }
    public TribeScore[]? TribeTotals { get; init; }
    public Dictionary<string, MethodStats> Methods { get; init; } = [];
    public TribeEsState[]? Es { get; init; }
    public bool PendingBenchmark { get; init; }
    public GenerationResult[] Benchmarks { get; init; } = [];
    public int EvaluationVersion => 2;
    public BotDifficulty ConfirmationDifficulty => BotDifficulty.Hard;

    internal static StageDecision EvaluateStage(TrainingScore score, int stage)
    {
        return stage switch
        {
            0 => EvaluateSprt(score, BaselineSample, BaselineRequiredWins, 0.55, p0: 0.45, p1: 0.60, minReject: 20, minPass: 28, rejectBound: -2.20, passBound: 2.60),
            1 => EvaluateSprt(score, ValidationSample, ValidationRequiredWins, 0.5375, p0: 0.46, p1: 0.58, minReject: 24, minPass: 36, rejectBound: -2.20, passBound: 2.60),
            _ => EvaluateSprt(score, ConfirmationSample, ConfirmationWins, 0.59, p0: 0.50, p1: 0.59, minReject: 48, minPass: 80, rejectBound: -2.60, passBound: 5.00)
        };
    }

    internal static StageDecision EvaluateSprt(TrainingScore score, int target, int requiredWins, double requiredRate,
        double p0, double p1, int minReject, int minPass, double rejectBound, double passBound)
    {
        int games = score.Games;
        double effective = score.EffectiveWins;
        int horizon = Math.Max(target, games);
        double needed = horizon == target ? requiredWins : Math.Ceiling(horizon * requiredRate - 1e-9);

        if (games >= target)
            return effective >= needed ? StageDecision.Pass : StageDecision.Reject;

        // Exact mathematical impossibility or clinch.
        if (effective + (target - games) < needed) return StageDecision.Reject;
        if (effective >= needed && games >= minPass) return StageDecision.Pass;

        // Check SPRT on even game counts so paired mirrored-seed matches stay balanced.
        if (games < minReject || (games & 1) != 0) return StageDecision.Continue;

        double losses = games - effective;
        double llr = effective * Math.Log(p1 / p0) + losses * Math.Log((1.0 - p1) / (1.0 - p0));
        if (llr <= rejectBound) return StageDecision.Reject;
        if (games >= minPass && llr >= passBound) return StageDecision.Pass;
        return StageDecision.Continue;
    }

    internal TrainingProgress AddCandidate()
    {
        var (trial, es, startedBenchmark) = TrainingEvolution.CreateWithEs(this);
        return this with
        {
            Generation = Generation + 1,
            Trials = [.. Trials, trial],
            Es = es,
            PendingBenchmark = startedBenchmark ? false : PendingBenchmark
        };
    }

    internal TrainingProgress Record(TrainingScore outcome, int id, DateTimeOffset now, long?[]? gaps = null, int? slot = null)
    {
        int index = Array.FindIndex(Trials, t => t.Id == id);
        if (index < 0) return this;
        var trial = Trials[index];
        if (slot is int position)
        {
            var finished = trial.OccupiedSlots();
            finished[position] = true;
            trial = trial with { FinishedSlots = finished };
        }
        var current = trial.Current;
        var score = new TrainingScore(current.Wins + outcome.Wins, current.Losses + outcome.Losses,
            current.Draws + outcome.Draws, current.ScoreDifference + outcome.ScoreDifference);
        var next = this with { Completed = Completed + 1 };
        if (trial.Validation == null && gaps != null)
        {
            trial = trial with { Tribes = TribeScore.Add(trial.Tribes, gaps) };
            next = next with { TribeTotals = TribeScore.Add(TribeTotals, gaps) };
        }
        else if (trial.Validation != null && gaps != null)
        {
            trial = trial with { VsChampionTribes = TribeScore.Add(trial.VsChampionTribes, gaps) };
        }

        int stage = trial.Stage;
        trial = stage == 2 ? trial with { Confirmation = score }
            : stage == 1 ? trial with { Validation = score } : trial with { Baseline = score };

        // Full-roster Champion benchmark vs Baseline: run all BaselineSample paired games without early stopping.
        if (trial.Method == "benchmark")
        {
            if (score.Games < BaselineSample)
            {
                var running = (TrainingTrial[])Trials.Clone();
                running[index] = trial;
                return next with { Trials = running };
            }
            int pct = score.Games > 0 ? (int)Math.Round(100.0 * score.EffectiveWins / score.Games) : 0;
            var benchResult = new GenerationResult(
                ChampionGeneration,
                score.Wins,
                null,
                false,
                Method: "benchmark",
                BaselineGames: Math.Max(1, score.Games), EvaluationVersion: EvaluationVersion);
            return next with
            {
                ChampionBaselineWins = pct,
                ChampionTribes = trial.Tribes,
                Benchmarks = Benchmarks.Append(benchResult).TakeLast(100).ToArray(),
                Trials = Trials.Where(t => t.Id != id).ToArray()
            };
        }

        var decision = EvaluateStage(score, stage);
        // An even result count alone does not guarantee the opposing sides have both finished.
        if (decision == StageDecision.Pass && trial.FinishedSlots is { } slots)
        {
            for (int i = 0; i < slots.Length; i += 2)
                if (slots[i] != slots[i + 1]) { decision = StageDecision.Continue; break; }
        }
        if (decision == StageDecision.Continue)
        {
            var trials = (TrainingTrial[])Trials.Clone();
            trials[index] = trial;
            return next with { Trials = trials };
        }

        trial = trial with { FinishedSlots = null };
        var others = Trials.Where(t => t.Id != id);
        if (stage == 0 && decision == StageDecision.Pass)
            return next with { Trials = [.. others, trial with { Validation = new() }] };
        if (stage == 1 && decision == StageDecision.Pass)
            return next with { Trials = [.. others, trial with { Confirmation = new() }] };

        bool promote = stage == 2 && decision == StageDecision.Pass;
        int? baselinePct = trial.Baseline.Games > 0
            ? (int)Math.Round(100.0 * trial.Baseline.EffectiveWins / trial.Baseline.Games)
            : ChampionBaselineWins;
        var result = new GenerationResult(
            id,
            trial.Baseline.Wins,
            trial.Validation?.Wins,
            promote,
            ConfirmationWins: trial.Confirmation?.Wins,
            Method: trial.Method,
            BaselineGames: trial.Baseline.Games,
            ValidationGames: trial.Validation?.Games,
            ConfirmationGames: trial.Confirmation?.Games,
            FocusTribe: trial.FocusTribe);

        var stats = Methods.GetValueOrDefault(trial.Method) ?? new();
        bool qualified = trial.Baseline.Games > 0 ? trial.Validation != null : trial.Confirmation != null;
        var methods = new Dictionary<string, MethodStats>(Methods)
        {
            [trial.Method] = new(stats.Finished + 1, stats.Qualified + (qualified ? 1 : 0),
                stats.Promoted + (promote ? 1 : 0))
        };

        // Feed every completed focused trial (even rejected ones) into the per-tribe sep-CMA-ES optimizer.
        var updatedEs = TrainingEvolution.Observe(next.Es, Champion, trial);

        // Keep top 10 distinct recent elites (evicting stale candidates > 400 generations old so Elites & Cross stay modern).
        int minEliteId = Math.Max(0, Generation - 400);
        var elites = Elites
            .Where(e => e.Id >= minEliteId && e.Weights != trial.Weights)
            .Append(trial)
            .OrderByDescending(TrainingEvolution.EliteScore)
            .ThenByDescending(t => t.Confirmation?.ScoreDifference ?? t.Validation?.ScoreDifference ?? t.Baseline.ScoreDifference)
            .Take(10)
            .ToArray();

        next = next with
        {
            History = History.Append(result).TakeLast(100).ToArray(),
            Elites = elites,
            Methods = methods,
            SincePromotion = promote ? 0 : SincePromotion + 1,
            Trials = others.ToArray(),
            Es = updatedEs
        };
        if (!promote) return next;

        // Per-tribe no-regression guard for all-tribe promotions: keep the incumbent Champion's weights
        // for any individual tribe that clearly regressed against the Champion during evaluation.
        var promotedWeights = trial.Weights;
        if (trial.FocusTribe == null && trial.VsChampionTribes is { Length: > 0 } vsTribes)
        {
            var guarded = TribalWeights.Build(tribe =>
            {
                int i = (int)tribe;
                return i < vsTribes.Length && vsTribes[i] is { Games: >= 20 } ts && ts.WinRate < 0.47
                    ? Champion.For(tribe)
                    : trial.Weights.For(tribe);
            });
            if (guarded != Champion) promotedWeights = guarded;
        }

        // Preserve known ChampionTribes when promoting a direct-to-validation candidate until benchmark refreshes them.
        var nextTribes = trial.Baseline.Games > 0 ? trial.Tribes : ChampionTribes;
        return next.ChangeChampion(new(id, promotedWeights, baselinePct, nextTribes)) with
        {
            Promotions = Promotions + 1,
            PromotionTimes = [.. PromotionTimes.Where(t => t > now.AddDays(-1)), now],
            PendingBenchmark = true
        };
    }

    internal TrainingProgress ChangeChampion(SavedChampion version) => this with
    {
        Previous = Previous.Where(v => v.Id != version.Id)
            .Append(new(ChampionGeneration, Champion, ChampionBaselineWins, ChampionTribes)).TakeLast(10).ToArray(),
        ChampionGeneration = version.Id, ChampionBaselineWins = version.BaselineWins,
        Champion = version.Weights, ChampionTribes = version.Tribes,
        Es = TrainingEvolution.SyncEsToChampion(Es, version.Weights, Champion),
        // Drop obsolete benchmark runs and rebase in-flight single-tribe trials onto the new Champion so
        // concurrent promotions for different tribes never clobber each other.
        Trials = Trials
            .Where(t => t.Method != "benchmark")
            .Select(t =>
            {
                var rebased = t.FocusTribe is int ft
                    ? TribalWeights.Build(tribe => (int)tribe == ft ? t.Weights.For(tribe) : version.Weights.For(tribe))
                    : t.Weights;
                return t.Validation == null
                    ? t with { Weights = rebased }
                    : t with { Weights = rebased, Validation = new(), Confirmation = null, VsChampionTribes = null, FinishedSlots = null };
            }).ToArray()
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
            if (saved.GetArrayLength() == 0 || saved[0].TryGetProperty("Id", out _))
            {
                // Restart active evaluations once when upgrading the live Hard-era engine.
                if (root.TryGetProperty(nameof(ConfirmationDifficulty), out _) && !root.TryGetProperty(nameof(EvaluationVersion), out _))
                {
                    return progress with
                    {
                        Trials = progress.Trials.Where(t => t.Method != "benchmark").Select(t => t with
                        {
                            Baseline = new(), Validation = t.Validation == null ? null : new(),
                            Confirmation = null, Tribes = null, VsChampionTribes = null, FinishedSlots = null
                        }).ToArray(),
                        PendingBenchmark = progress.Promotions > 0,
                        ChampionBaselineWins = null, ChampionTribes = null,
                        Es = TrainingEvolution.EnsureEs(progress.Es, progress.Champion)
                    };
                }

                // Do not count old Normal games toward a Hard confirmation after upgrading.
                if (!root.TryGetProperty(nameof(ConfirmationDifficulty), out var mode)
                    || mode.Deserialize<BotDifficulty>() != progress.ConfirmationDifficulty)
                {
                    for (var i = 0; i < progress.Trials.Length; i++)
                    {
                        var trial = progress.Trials[i];
                        if (trial.Confirmation is { Games: > 0 })
                            progress.Trials[i] = trial with { Confirmation = new(), VsChampionTribes = null };
                    }
                }
                return progress;
            }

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
                if (trial.Baseline.Games < 100) trials.Add(trial with { Id = id });
                else if (trial.Baseline.Wins >= 55) trials.Add(trial with { Id = id, Validation = new() });
                else progress = progress with
                {
                    History = progress.History
                        .Append(new GenerationResult(id, trial.Baseline.Wins, null, false)).TakeLast(10).ToArray()
                };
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
                progress.Generation, baseline.Games >= 100 ? challenge : null)]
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

internal sealed record TrainingMatch(GameRoom Room, HashSet<Guid> Challengers, TribeType? FocusTribe = null)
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
        var score = FocusTribe is { } focus
            ? new TrainingScore().AddFocused(result, Challengers, Room.Players, focus)
            : new TrainingScore().Add(result, Challengers);
        return new(id, score, gaps);
    }

    internal static TrainingMatch Create(TrainingProgress progress, int id, int seed = 0, bool swap = false, int focusTribe = -1)
    {
        var trial = progress.Trials.Single(t => t.Id == id);
        HashSet<Guid> challengers = [];
        int resolvedFocus = focusTribe >= 0 ? focusTribe : (trial.FocusTribe ?? -1);
        TribeType? focus = resolvedFocus >= 0 && resolvedFocus < TrainingEvolution.Tribes.Length
            ? TrainingEvolution.Tribes[resolvedFocus]
            : null;
        var difficulty = trial.Confirmation != null || trial.Method == "benchmark"
            ? progress.ConfirmationDifficulty : BotDifficulty.Normal;
        var longGame = difficulty == BotDifficulty.Hard && seed != 0 && (seed & 3) == 0;
        var room = GameRoom.CreateTrainingMatch(challengers, seed, swap, focus, difficulty, longGame);
        room.Timings = new();
        room.BotOrchestrator.IntelCache.ThreatMap.Timings = room.Timings;
        var opponent = trial.Validation != null ? progress.Champion : default;
        var candidate = trial.Weights;
        // Keep the measured tribe head-to-head. Vary only the symmetric background players.
        if (focus is { } tribe && trial.Confirmation != null && progress.Previous.Length > 0)
        {
            var prior = progress.Previous[(int)((uint)seed % progress.Previous.Length)].Weights;
            opponent = TribalWeights.Build(t => t == tribe ? progress.Champion.For(t) : prior.For(t));
            candidate = TribalWeights.Build(t => t == tribe ? trial.Weights.For(t) : prior.For(t));
        }
        room.BotOrchestrator.RegisterAgent(new UtilityV2BotAgent(opponent, challengers, candidate));
        return new(room, challengers, focus);
    }
}
