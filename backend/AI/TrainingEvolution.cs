namespace Warzone;

public sealed record TribeScore(int Games = 0, int Wins = 0, int Draws = 0, long Gap = 0)
{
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

internal static class TrainingEvolution
{
    internal static readonly TribeType[] Tribes = Enum.GetValues<TribeType>();

    internal static string Method(int roll, int misses) => roll switch
    {
        < 15 => "refine",
        < 30 => misses > 100 ? "explore" : "refine",
        < 55 => "cross",
        < 75 => "tribe",
        < 90 => "skill",
        _ => "explore"
    };

    internal static TrainingTrial Create(TrainingProgress state)
    {
        var random = Random.Shared;
        var method = Method(random.Next(100), state.SincePromotion);
        if (method == "cross" && state.Elites.Length < 2) method = "refine";
        var champion = state.Champion;
        double scale = state.SincePromotion switch { <= 20 => .35, <= 50 => .7, _ => 1.25 };
        int target = random.Next(Tribes.Length);
        int skill = random.Next(6);
        TribalWeights weights = method switch
        {
            "cross" => Cross(state.Elites),
            "tribe" => TribalWeights.Build(t => (int)t == target ? champion.For(t).Mutate(scale) : champion.For(t)),
            "skill" => TribalWeights.Build(t => champion.For(t).MutateSkill(skill, scale)),
            "explore" => new TribalWeights().Mutate(3),
            _ => champion.Mutate(scale)
        };
        return new(weights, new(), state.Generation + 1, Method: method);
    }

    private static TribalWeights Cross(TrainingTrial[] elites)
    {
        // Draw distinct parents. Compare only paired scores against the fixed baseline.
        int first = Random.Shared.Next(elites.Length);
        int second = (first + Random.Shared.Next(1, elites.Length)) % elites.Length;
        var a = elites[first];
        var b = elites[second];
        var picks = new bool[Tribes.Length];
        for (int i = 0; i < picks.Length; i++)
        {
            var left = a.Tribes?[i];
            var right = b.Tribes?[i];
            picks[i] = left is { Games: >= 30 } && right is { Games: >= 30 }
                ? (left.Wins + .5 * left.Draws) / left.Games >= (right.Wins + .5 * right.Draws) / right.Games
                : Random.Shared.Next(2) == 0;
        }
        if (picks.All(p => p == picks[0])) picks[Random.Shared.Next(picks.Length)] = !picks[0];
        return TribalWeights.Build(t => (picks[(int)t] ? a : b).Weights.For(t)).Mutate(.1);
    }
}
