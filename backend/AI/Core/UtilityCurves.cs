namespace Warzone.AI.Core;

/// <summary>
/// Pure mathematical response curves and weighted top-K selection for Utility AI scoring.
/// Designed to be allocation-free on hot decision paths.
/// </summary>
internal static class UtilityCurves
{
    public static double Clamp01(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;

    public static double Linear(double x, double min, double max)
    {
        if (!double.IsFinite(x) || max <= min) return x >= max ? 1.0 : 0.0;
        return Clamp01((x - min) / (max - min));
    }

    public static double InverseLinear(double x, double min, double max) =>
        1.0 - Linear(x, min, max);

    public static double Sigmoid(double x, double midpoint, double steepness = 1.0)
    {
        if (!double.IsFinite(x)) return 0.5;
        var z = -steepness * (x - midpoint);
        if (z > 40.0) return 0.0;
        if (z < -40.0) return 1.0;
        return 1.0 / (1.0 + Math.Exp(z));
    }

    public static double Diminishing(double x, double halfPoint)
    {
        if (!double.IsFinite(x) || x <= 0.0) return 0.0;
        if (halfPoint <= 0.0) return 1.0;
        return Clamp01(x / (x + halfPoint));
    }

    // Mission priorities can exceed one. Clamping erases both emergency priority and the incumbent's bonus.
    public static double ApplyHysteresis(double score, bool isCurrentChoice, double bonus = 0.12) =>
        score + (isCurrentChoice ? bonus : 0.0);

    /// <summary>
    /// Selects one candidate from up to the top K close-scoring options with probability
    /// proportional to their scores, breaking mechanical repetition without picking weak choices.
    /// </summary>
    public static bool TrySelectWeightedTopK<T>(
        ReadOnlySpan<(T Item, double Score)> candidates,
        int k,
        Random rng,
        out T selected,
        out double selectedScore,
        double minScore = 0.01,
        double closenessRatio = 0.82)
    {
        selected = default!;
        selectedScore = 0.0;
        if (candidates.Length == 0 || k <= 0) return false;

        var cap = Math.Min(k, Math.Min(candidates.Length, 16));
        Span<int> topIndices = stackalloc int[cap];
        Span<double> topScores = stackalloc double[cap];
        var count = 0;

        for (var i = 0; i < candidates.Length; i++)
        {
            var s = candidates[i].Score;
            if (!double.IsFinite(s) || s < minScore) continue;

            if (count < cap)
            {
                var pos = count++;
                while (pos > 0 && topScores[pos - 1] < s)
                {
                    topScores[pos] = topScores[pos - 1];
                    topIndices[pos] = topIndices[pos - 1];
                    pos--;
                }
                topScores[pos] = s;
                topIndices[pos] = i;
            }
            else if (s > topScores[cap - 1])
            {
                var pos = cap - 1;
                while (pos > 0 && topScores[pos - 1] < s)
                {
                    topScores[pos] = topScores[pos - 1];
                    topIndices[pos] = topIndices[pos - 1];
                    pos--;
                }
                topScores[pos] = s;
                topIndices[pos] = i;
            }
        }

        if (count == 0) return false;
        if (count == 1)
        {
            selected = candidates[topIndices[0]].Item;
            selectedScore = topScores[0];
            return true;
        }

        var threshold = topScores[0] * Math.Clamp(closenessRatio, 0.0, 1.0);
        var eligible = 0;
        var totalWeight = 0.0;
        for (var i = 0; i < count; i++)
        {
            if (topScores[i] < threshold) break;
            eligible++;
            totalWeight += topScores[i];
        }

        if (eligible <= 1 || totalWeight <= 0.0)
        {
            selected = candidates[topIndices[0]].Item;
            selectedScore = topScores[0];
            return true;
        }

        var roll = rng.NextDouble() * totalWeight;
        var cumulative = 0.0;
        for (var i = 0; i < eligible; i++)
        {
            cumulative += topScores[i];
            if (roll <= cumulative || i == eligible - 1)
            {
                selected = candidates[topIndices[i]].Item;
                selectedScore = topScores[i];
                return true;
            }
        }

        selected = candidates[topIndices[0]].Item;
        selectedScore = topScores[0];
        return true;
    }

    public static bool TrySelectWeightedTopK<T>(
        IReadOnlyList<(T Item, double Score)> candidates,
        int k,
        Random rng,
        out T selected,
        out double selectedScore,
        double minScore = 0.01,
        double closenessRatio = 0.82)
    {
        if (candidates.Count <= 32)
        {
            Span<(T Item, double Score)> buffer = new (T, double)[candidates.Count];
            for (var i = 0; i < candidates.Count; i++) buffer[i] = candidates[i];
            return TrySelectWeightedTopK((ReadOnlySpan<(T, double)>)buffer, k, rng, out selected, out selectedScore, minScore, closenessRatio);
        }

        var array = new (T Item, double Score)[candidates.Count];
        for (var i = 0; i < candidates.Count; i++) array[i] = candidates[i];
        return TrySelectWeightedTopK((ReadOnlySpan<(T, double)>)array, k, rng, out selected, out selectedScore, minScore, closenessRatio);
    }
}
