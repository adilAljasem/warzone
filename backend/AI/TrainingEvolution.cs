namespace Warzone;

public sealed record TribeScore(int Games = 0, int Wins = 0, int Draws = 0, long Gap = 0)
{
    public double WinRate => Games == 0 ? 0.5 : (Wins + 0.5 * Draws) / Games;
    public double AverageGap => Games == 0 ? 0.0 : (double)Gap / Games;

    internal static TribeScore[] Add(TribeScore[]? scores, long?[] gaps)
    {
        var next = scores == null ? new TribeScore[gaps.Length] : (TribeScore[])scores.Clone();
        for (int i = 0; i < gaps.Length; i++)
        {
            var s = next[i] ?? new TribeScore();
            next[i] = gaps[i] is long gap
                ? new(s.Games + 1, s.Wins + (gap > 0 ? 1 : 0), s.Draws + (gap == 0 ? 1 : 0), s.Gap + gap)
                : s;
        }
        return next;
    }
}

public sealed record MethodStats(int Finished = 0, int Qualified = 0, int Promoted = 0);
public sealed record SavedChampion(int Id, TribalWeights Weights, int? BaselineWins, TribeScore[]? Tribes);
public sealed record EsSample(double[] Vector, double Fitness);

public sealed record TribeEsState(
    double[] Mean,
    double[] Diag,
    double[] Path,
    double Sigma = 0.14,
    int Updates = 0,
    EsSample[]? Samples = null,
    bool PendingMeanCheck = false,
    int BoundsVersion = 0);

internal static class TrainingEvolution
{
    internal const int ParamCount = 28;
    internal const int EsBatchSize = 8;
    internal const int EsParents = 4;
    internal const int CurrentBoundsVersion = 3;
    internal const double ChampionAnchorFitness = 1.50;
    private const double MeanLearningRate = 0.65;

    internal static readonly TribeType[] Tribes = Enum.GetValues<TribeType>();

    // (Min, Max, Default) for each of the per-tribe trainable parameters.
    internal static readonly (double Min, double Max, double Default)[] Bounds =
    [
        (-0.55, 0.55, 0.0),   // 0: Economy
        (-0.55, 0.55, 0.0),   // 1: Military
        (-0.55, 0.55, 0.0),   // 2: Defense
        (-0.55, 0.55, 0.0),   // 3: Oasis
        (-0.55, 0.55, 0.0),   // 4: Raid
        (-0.55, 0.55, 0.0),   // 5: Siege
        (0.0, 180.0, 30.0),   // 6: AttackDelay
        (0.0, 60.0, 10.0),    // 7: AttackInterval
        (0.0, 0.50, 0.20),    // 8: ReserveShare
        (0.0, 1.0, 0.45),     // 9: CavalryShare
        (0.0, 1.0, 0.40),     // 10: SpearShare
        (-0.55, 0.55, 0.0),   // 11: MainHall
        (-0.55, 0.55, 0.0),   // 12: Warehouse
        (-0.55, 0.55, 0.0),   // 13: Barracks
        (-0.55, 0.55, 0.0),   // 14: Stable
        (-0.55, 0.55, 0.0),   // 15: SiegeWorkshop
        (-0.55, 0.55, 0.0),   // 16: Smithy
        (-0.55, 0.55, 0.0),   // 17: Hospital
        (-0.55, 0.55, 0.0),   // 18: Wall
        (-0.55, 0.55, 0.0),   // 19: Market
        (0.65, 1.50, 1.0),    // 20: SiegePowerMultiplier
        (0.40, 1.60, 1.0),    // 21: BoomWindowMultiplier
        (-0.20, 0.20, 0.0),   // 22: RetreatBias
        (-0.25, 0.25, 0.0),   // 23: DiplomacyBias
        (0, 1, .5), // 24: Preservation
        (0, 1, .5), // 25: Patience
        (0, 1, .5), // 26: Opportunism
        (0, 1, .5), // 27: LeaderPressure
    ];

    private static readonly double[] RecombinationWeights = BuildWeights(EsParents);
    private static readonly double MuEff = 1.0 / RecombinationWeights.Sum(w => w * w);
    private static readonly double ChiN = Math.Sqrt(ParamCount) * (1.0 - 1.0 / (4.0 * ParamCount) + 1.0 / (21.0 * ParamCount * ParamCount));

    private static double[] BuildWeights(int mu)
    {
        var raw = new double[mu];
        double sum = 0;
        for (int i = 0; i < mu; i++)
        {
            raw[i] = Math.Log(mu + 0.5) - Math.Log(i + 1);
            sum += raw[i];
        }
        for (int i = 0; i < mu; i++) raw[i] /= sum;
        return raw;
    }

    internal static double[] Encode(BotWeights w)
    {
        var t = w.Tactics;
        double[] raw =
        [
            w.Economy, w.Military, w.Defense, w.Oasis, w.Raid, w.Siege,
            t?.AttackDelay ?? Bounds[6].Default,
            t?.AttackInterval ?? Bounds[7].Default,
            t?.ReserveShare ?? Bounds[8].Default,
            t?.CavalryShare ?? Bounds[9].Default,
            t?.SpearShare ?? Bounds[10].Default,
            t?.MainHall ?? Bounds[11].Default,
            t?.Warehouse ?? Bounds[12].Default,
            t?.Barracks ?? Bounds[13].Default,
            t?.Stable ?? Bounds[14].Default,
            t?.SiegeWorkshop ?? Bounds[15].Default,
            t?.Smithy ?? Bounds[16].Default,
            t?.Hospital ?? Bounds[17].Default,
            t?.Wall ?? Bounds[18].Default,
            t?.Market ?? Bounds[19].Default,
            t?.SiegePowerMultiplier ?? Bounds[20].Default,
            t?.BoomWindowMultiplier ?? Bounds[21].Default,
            t?.RetreatBias ?? Bounds[22].Default,
            t?.DiplomacyBias ?? Bounds[23].Default,
            t?.Preservation ?? Bounds[24].Default,
            t?.Patience ?? Bounds[25].Default,
            t?.Opportunism ?? Bounds[26].Default,
            t?.LeaderPressure ?? Bounds[27].Default
        ];
        var vec = new double[ParamCount];
        for (int i = 0; i < ParamCount; i++)
        {
            var (min, max, _) = Bounds[i];
            vec[i] = Math.Clamp((raw[i] - min) / (max - min), 0.0, 1.0);
        }
        return vec;
    }

    internal static BotWeights Decode(double[] vec)
    {
        double Val(int i)
        {
            var (min, max, _) = Bounds[i];
            double u = i < vec.Length ? Math.Clamp(vec[i], 0.0, 1.0) : 0.5;
            return min + u * (max - min);
        }

        var tactics = new BotTactics(
            AttackDelay: Val(6),
            AttackInterval: Val(7),
            ReserveShare: Val(8),
            CavalryShare: Val(9),
            SpearShare: Val(10),
            MainHall: Val(11),
            Warehouse: Val(12),
            Barracks: Val(13),
            Stable: Val(14),
            SiegeWorkshop: Val(15),
            Smithy: Val(16),
            Hospital: Val(17),
            Wall: Val(18),
            Market: Val(19),
            SiegePowerMultiplier: Val(20),
            BoomWindowMultiplier: Val(21),
            RetreatBias: Val(22),
            DiplomacyBias: Val(23),
            Preservation: Val(24), Patience: Val(25), Opportunism: Val(26), LeaderPressure: Val(27));

        return new BotWeights(Val(0), Val(1), Val(2), Val(3), Val(4), Val(5), tactics);
    }

    internal static TribeEsState CreateEsState(BotWeights weights, double sigma = 0.14, int updates = 0)
    {
        var diag = new double[ParamCount];
        Array.Fill(diag, 1.0);
        return new TribeEsState(Encode(weights), diag, new double[ParamCount], sigma, updates, [], false, CurrentBoundsVersion);
    }

    internal static TribeEsState[] EnsureEs(TribeEsState[]? existing, TribalWeights champion)
    {
        var result = new TribeEsState[Tribes.Length];
        for (int i = 0; i < Tribes.Length; i++)
        {
            var current = existing != null && i < existing.Length ? existing[i] : null;
            if (current != null && current.BoundsVersion == CurrentBoundsVersion
                && current.Mean.Length == ParamCount && current.Diag.Length == ParamCount && current.Path.Length == ParamCount)
                result[i] = current;
            else
                result[i] = CreateEsState(champion.For(Tribes[i]), updates: current?.Updates ?? 0);
        }
        return result;
    }

    internal static TribeEsState[] SyncEsToChampion(TribeEsState[]? existing, TribalWeights champion, TribalWeights previousChampion)
    {
        var es = EnsureEs(existing, champion);
        for (int i = 0; i < Tribes.Length; i++)
        {
            var tribe = Tribes[i];
            if (champion.For(tribe) == previousChampion.For(tribe)) continue;
            var s = es[i];
            es[i] = s with
            {
                Mean = Encode(champion.For(tribe)),
                Path = new double[ParamCount],
                Sigma = Math.Clamp(Math.Max(s.Sigma, 0.10), 0.04, 0.25),
                Samples = [],
                PendingMeanCheck = false,
                BoundsVersion = CurrentBoundsVersion
            };
        }
        return es;
    }

    internal static string Method(int roll, int misses, int promotions = 0) => promotions > 0
        ? roll switch
        {
            < 55 => "es",
            < 75 => "refine",
            < 87 => "tribe",
            < 94 => "cross",
            < 96 => misses > 150 ? "explore" : "skill",
            < 99 => "skill",
            _ => "explore"
        }
        : roll switch
        {
            < 45 => "es",
            < 60 => "refine",
            < 65 => misses > 100 ? "explore" : "refine",
            < 80 => "cross",
            < 90 => "tribe",
            < 95 => "skill",
            _ => "explore"
        };

    internal static double Gaussian(Random random)
    {
        double u1 = Math.Max(1e-12, 1.0 - random.NextDouble());
        double u2 = random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    internal static int SelectWeakTribe(TrainingProgress state, TribeEsState[] es, Random random)
    {
        // Prioritize tribes with lower win rates against baseline and fewer ES updates so lagging tribes catch up.
        Span<double> weights = stackalloc double[Tribes.Length];
        double total = 0;
        for (int i = 0; i < Tribes.Length; i++)
        {
            var score = state.ChampionTribes is { Length: > 0 } ct && i < ct.Length && ct[i]?.Games >= 10
                ? ct[i]
                : state.TribeTotals is { Length: > 0 } tt && i < tt.Length && tt[i]?.Games >= 10
                    ? tt[i]
                    : null;
            double winRate = score?.WinRate ?? 0.50;
            double deficit = Math.Clamp(0.80 - winRate, 0.10, 0.60);
            double freshness = 1.0 + 0.45 / (1.0 + es[i].Updates);
            weights[i] = deficit * freshness;
            total += weights[i];
        }
        double pick = random.NextDouble() * total;
        double acc = 0;
        for (int i = 0; i < Tribes.Length; i++)
        {
            acc += weights[i];
            if (pick <= acc) return i;
        }
        return Tribes.Length - 1;
    }

    internal static (TrainingTrial Trial, TribeEsState[] Es, bool StartedBenchmark) CreateWithEs(TrainingProgress state)
    {
        var random = Random.Shared;
        var champion = state.Champion;
        var es = EnsureEs(state.Es, champion);
        int seedBase = random.Next(1, int.MaxValue);

        // After a promotion, run a single 60-game full-roster benchmark vs baseline to measure true Champion progress.
        if (state.PendingBenchmark && !state.Trials.Any(t => t.Method == "benchmark"))
        {
            return (new TrainingTrial(champion, new(), state.Generation + 1, Validation: null,
                Method: "benchmark", FocusTribe: null, SeedBase: seedBase), es, true);
        }

        // Once a Champion is established, champion perturbations go straight to Validation vs Champion,
        // avoiding redundant baseline passes (94% pass rate).
        bool directValidation = state.Promotions > 0;

        // If any tribe just completed a promising ES batch update, evaluate its new mean directly against Champion.
        for (int i = 0; i < Tribes.Length; i++)
        {
            if (!es[i].PendingMeanCheck) continue;
            var updatedEs = (TribeEsState[])es.Clone();
            updatedEs[i] = es[i] with { PendingMeanCheck = false };
            var meanWeights = Decode(es[i].Mean);
            var full = TribalWeights.Build(t => (int)t == i ? meanWeights : champion.For(t));
            return (new TrainingTrial(full, new(), state.Generation + 1,
                Validation: directValidation ? new() : null,
                Method: "es-mean", FocusTribe: i, SeedBase: seedBase), updatedEs, false);
        }

        var method = Method(random.Next(100), state.SincePromotion, state.Promotions);
        if (method == "cross" && state.Elites.Length < 2 && state.Previous.Length == 0) method = "es";

        // Controlled step schedule — never explodes to destructive values during stagnation.
        double scale = state.SincePromotion switch { <= 20 => .28, <= 60 => .45, _ => .65 };
        int target = SelectWeakTribe(state, es, random);
        int skill = random.Next(ParamCount);
        int? focusTribe = null;

        TribalWeights weights;
        switch (method)
        {
            case "es":
            {
                focusTribe = target;
                var s = es[target];
                var sample = new double[ParamCount];
                for (int i = 0; i < ParamCount; i++)
                    sample[i] = Math.Clamp(s.Mean[i] + s.Sigma * s.Diag[i] * Gaussian(random), 0.0, 1.0);
                var sampledBot = Decode(sample);
                weights = TribalWeights.Build(t => (int)t == target ? sampledBot : champion.For(t));
                break;
            }
            case "cross":
                weights = Cross(state);
                break;
            case "tribe":
                focusTribe = target;
                weights = TribalWeights.Build(t => (int)t == target ? champion.For(t).Mutate(scale) : champion.For(t));
                break;
            case "skill":
                focusTribe = target;
                weights = TribalWeights.Build(t => (int)t == target ? champion.For(t).MutateSkill(skill, scale) : champion.For(t));
                break;
            case "explore":
                weights = new TribalWeights().Mutate(1.6);
                break;
            default:
                weights = champion.Mutate(scale);
                break;
        }

        // Only fresh random exploration (and initial pre-promotion trials) screen against Baseline first.
        var initialValidation = directValidation && method != "explore" ? new TrainingScore() : null;
        return (new TrainingTrial(weights, new(), state.Generation + 1,
            Validation: initialValidation, Method: method, FocusTribe: focusTribe, SeedBase: seedBase), es, false);
    }

    internal static TrainingTrial Create(TrainingProgress state) => CreateWithEs(state).Trial;

    internal static double TrialFitness(TrainingTrial trial, int? focusTribe = null)
    {
        static double ScoreMetric(TrainingScore s) =>
            s.WinRate + 0.15 * Math.Tanh(s.AverageScoreGap / 1500.0);

        if (trial.Confirmation is { Games: >= 12 } conf)
            return 2.0 + ScoreMetric(conf);
        if (trial.Validation is { Games: >= 12 } val)
            return 1.0 + ScoreMetric(val);

        double baseMetric = ScoreMetric(trial.Baseline);
        if (focusTribe is int t && trial.Tribes is { Length: > 0 } tribes && t < tribes.Length && tribes[t] is { Games: >= 10 } ts)
        {
            double tribeMetric = ts.WinRate + 0.15 * Math.Tanh(ts.AverageGap / 1500.0);
            return 0.55 * baseMetric + 0.45 * tribeMetric;
        }
        return baseMetric;
    }

    internal static double EliteScore(TrainingTrial trial)
    {
        double baseMetric = trial.Baseline.Games > 0
            ? trial.Baseline.WinRate + 0.08 * Math.Tanh(trial.Baseline.AverageScoreGap / 1500.0)
            : 0.50;
        if (trial.Confirmation is { Games: >= 16 } c)
            return 2.0 + c.WinRate + 0.08 * Math.Tanh(c.AverageScoreGap / 1500.0) + 0.10 * baseMetric;
        if (trial.Validation is { Games: >= 16 } v)
            return 1.0 + v.WinRate + 0.08 * Math.Tanh(v.AverageScoreGap / 1500.0) + 0.10 * baseMetric;
        return baseMetric;
    }

    internal static TribeEsState[] Observe(TribeEsState[]? existing, TribalWeights champion, TrainingTrial finished)
    {
        var es = EnsureEs(existing, champion);
        if (finished.FocusTribe is not int tribe || tribe < 0 || tribe >= Tribes.Length)
            return es;
        // Do not feed es-mean verification or benchmark runs back into the perturbation pool.
        if (finished.Method is "es-mean" or "benchmark") return es;

        var current = es[tribe];
        var sample = new EsSample(Encode(finished.Weights.For(Tribes[tribe])), TrialFitness(finished, tribe));
        var samples = current.Samples is { Length: > 0 } prev ? [.. prev, sample] : new[] { sample };

        var next = (TribeEsState[])es.Clone();
        if (samples.Length < EsBatchSize)
        {
            next[tribe] = current with { Samples = samples };
            return next;
        }

        next[tribe] = UpdateEsDistribution(current, samples, Encode(champion.For(Tribes[tribe])));
        return next;
    }

    // Champion-anchored damped separable CMA-ES update (prevents drifting toward losing batches).
    internal static TribeEsState UpdateEsDistribution(TribeEsState state, EsSample[] samples, double[]? championAnchor = null)
    {
        IEnumerable<EsSample> pool = championAnchor != null
            ? samples.Append(new EsSample(championAnchor, ChampionAnchorFitness))
            : samples;
        var ranked = pool.OrderByDescending(s => s.Fitness).Take(EsParents).ToArray();
        int n = ParamCount;
        double cSigma = (MuEff + 2.0) / (n + MuEff + 5.0);
        double dSigma = 1.0 + cSigma + 2.0 * Math.Max(0.0, Math.Sqrt((MuEff - 1.0) / (n + 1.0)) - 1.0);
        double cCov = Math.Min(0.15, (2.0 * MuEff) / ((n + 2.0) * (n + 2.0)));

        var newMean = new double[n];
        var newPath = new double[n];
        var newDiag = new double[n];
        double pathSq = 0;

        for (int i = 0; i < n; i++)
        {
            double step = 0;
            double weightedVar = 0;
            double sigma = Math.Max(1e-5, state.Sigma);
            double diag = Math.Max(0.1, state.Diag[i]);

            for (int k = 0; k < ranked.Length; k++)
            {
                double diff = ranked[k].Vector[i] - state.Mean[i];
                step += RecombinationWeights[k] * diff;
                double norm = diff / sigma;
                weightedVar += RecombinationWeights[k] * norm * norm;
            }

            double dampedStep = MeanLearningRate * step;
            newMean[i] = Math.Clamp(state.Mean[i] + dampedStep, 0.0, 1.0);
            double z = dampedStep / (sigma * diag);
            double p = (1.0 - cSigma) * state.Path[i] + Math.Sqrt(cSigma * (2.0 - cSigma) * MuEff) * z;
            newPath[i] = p;
            pathSq += p * p;

            double diagSq = (1.0 - cCov) * diag * diag + cCov * weightedVar;
            newDiag[i] = Math.Clamp(Math.Sqrt(Math.Max(1e-4, diagSq)), 0.35, 2.5);
        }

        double pathNorm = Math.Sqrt(pathSq);
        double newSigma = Math.Clamp(state.Sigma * Math.Exp((cSigma / dSigma) * (pathNorm / ChiN - 1.0)), 0.03, 0.28);

        // Only spend a verification trial on es-mean when at least one sample outperformed the Champion anchor
        // (or outperformed 0.55 on baseline if pre-champion).
        double bestSample = samples.Max(s => s.Fitness);
        bool worthChecking = championAnchor != null ? bestSample > ChampionAnchorFitness : bestSample > 0.55;

        return new TribeEsState(newMean, newDiag, newPath, newSigma, state.Updates + 1, [],
            PendingMeanCheck: worthChecking, BoundsVersion: CurrentBoundsVersion);
    }

    private static TribalWeights Cross(TrainingProgress state)
    {
        // Recombine current Champion (or a recent elite) with another recent elite or recent promoted Champion,
        // avoiding stale candidates from thousands of generations ago.
        int minRecentId = Math.Max(0, state.Generation - 400);
        var recentElites = state.Elites.Where(e => e.Id >= minRecentId && e.Weights != state.Champion).ToArray();
        var recentPrev = state.Previous.Where(p => p.Id > 0 && p.Weights != state.Champion).TakeLast(5).ToArray();

        if (recentElites.Length == 0 && recentPrev.Length == 0)
        {
            // Fallback to all elites if pre-promotion cold start
            if (state.Elites.Length >= 2)
            {
                int first = Random.Shared.Next(state.Elites.Length);
                int second = (first + Random.Shared.Next(1, state.Elites.Length)) % state.Elites.Length;
                var ea = state.Elites[first];
                var eb = state.Elites[second];
                return BlendParents(ea.Weights, ea.VsChampionTribes ?? ea.Tribes, eb.Weights, eb.VsChampionTribes ?? eb.Tribes);
            }
            return state.Champion.Mutate(.25);
        }

        // Anchor parent A on the current Champion (70%) or a recent elite (30%), and pick a distinct modern parent B.
        bool useChampAsA = recentElites.Length < 2 || Random.Shared.Next(10) < 7;
        TribalWeights weightsA;
        TribeScore[]? tribesA;
        TribalWeights weightsB;
        TribeScore[]? tribesB;

        if (useChampAsA)
        {
            weightsA = state.Champion;
            tribesA = state.ChampionTribes;
            int totalPool = recentElites.Length + recentPrev.Length;
            int pick = Random.Shared.Next(totalPool);
            if (pick < recentElites.Length)
            {
                weightsB = recentElites[pick].Weights;
                tribesB = recentElites[pick].VsChampionTribes ?? recentElites[pick].Tribes;
            }
            else
            {
                var prev = recentPrev[pick - recentElites.Length];
                weightsB = prev.Weights;
                tribesB = prev.Tribes;
            }
        }
        else
        {
            int first = Random.Shared.Next(recentElites.Length);
            int second = (first + Random.Shared.Next(1, recentElites.Length)) % recentElites.Length;
            weightsA = recentElites[first].Weights;
            tribesA = recentElites[first].VsChampionTribes ?? recentElites[first].Tribes;
            weightsB = recentElites[second].Weights;
            tribesB = recentElites[second].VsChampionTribes ?? recentElites[second].Tribes;
        }

        return BlendParents(weightsA, tribesA, weightsB, tribesB);
    }

    private static TribalWeights BlendParents(TribalWeights a, TribeScore[]? tribesA, TribalWeights b, TribeScore[]? tribesB)
    {
        var picks = new bool[Tribes.Length];
        for (int i = 0; i < picks.Length; i++)
        {
            var left = tribesA != null && i < tribesA.Length ? tribesA[i] : null;
            var right = tribesB != null && i < tribesB.Length ? tribesB[i] : null;
            picks[i] = left is { Games: >= 15 } && right is { Games: >= 15 }
                ? left.WinRate >= right.WinRate
                : Random.Shared.Next(2) == 0;
        }
        if (picks.All(p => p == picks[0])) picks[Random.Shared.Next(picks.Length)] = !picks[0];
        return TribalWeights.Build(t => (picks[(int)t] ? a : b).For(t)).Mutate(.06);
    }
}
