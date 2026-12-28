namespace SpireAutopilot;

// A local sensitivity estimate, not a forecast of the actual post-fight run.
// Each point is tested against the same opening frame, never against the previous point.
internal sealed record AdvisorHpBudget(int Floor, int[] Levels, double[] Predictions)
{
    internal static int Limit(int hp, int maxHp, int lossLimit, bool protectHalfHp)
    {
        if (maxHp <= 0 || hp <= 0 || hp > maxHp || lossLimit < 0) return 0;
        int minimum = protectHalfHp ? maxHp - maxHp / 2 : 1;
        int survivable = Math.Max(0, hp - minimum);
        return lossLimit == 0 ? survivable : Math.Min(survivable, lossLimit);
    }

    // Probe a midpoint before the limit. Narrow the interval only near a cutoff.
    // Both ends must stay ordered; never extrapolate to an untested HP value.
    internal static AdvisorHpBudget? Measure(int hp, int limit, double dropPercent, Func<int, double?> predict)
    {
        if (limit <= 0 || limit >= hp || !(dropPercent is > 0 and <= 100) ||
            predict(hp) is not double baseline || !(baseline is > 0 and < 1)) return null;
        var levels = new List<int> { hp };
        var predictions = new List<double> { baseline };
        // Percentage points from the opening prediction. Accept exact boundaries
        // despite floating-point error (e.g. 0.80 - 0.75).
        double tolerance = dropPercent / 100 + 1e-12;
        int good = 0, bad = limit + 1;
        double high = baseline, low = -1;
        while (bad - good > 1)
        {
            int loss = good > 0 && bad > limit ? limit : good + (bad - good) / 2;
            int sample = hp - loss;
            if (predict(sample) is not double p || !(p >= 0 && p > low && p < high)) return null;
            levels.Add(sample);
            predictions.Add(p);
            if (baseline - p <= tolerance) { good = loss; high = p; }
            else { bad = loss; low = p; }
        }
        return new(good == 0 ? 0 : hp - good, levels.ToArray(), predictions.ToArray());
    }
}
