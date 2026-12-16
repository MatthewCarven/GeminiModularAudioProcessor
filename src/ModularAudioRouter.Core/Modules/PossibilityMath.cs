using System.Globalization;
using System.Text;

namespace ModularAudioRouter.Core.Modules;

public enum PossibilityMode
{
    Loop = 0,
    Latch = 1,
    Dice = 2,
}

/// <summary>
/// Deterministic, zero-allocation SplitMix64 PRNG returning uniform doubles in [0, 1).
/// Ensures every possibility take is a pure function of seed and edge history (block-size independent).
/// </summary>
public struct DeterministicPossibilityRng
{
    private ulong _state;

    public DeterministicPossibilityRng(int seed)
    {
        // Golden-ratio scramble so adjacent seeds (1, 2, 3...) diverge immediately
        _state = unchecked((ulong)Math.Max(0, seed) + 0x9E3779B97F4A7C15UL);
        _ = NextUInt64();
    }

    public ulong NextUInt64()
    {
        ulong z = (_state += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform double in [0, 1) with 53-bit IEEE-754 mantissa precision.</summary>
    public double NextUnitDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));
}

/// <summary>
/// Pure, allocation-free reference semantics shared by PossibilitySeq, PossibilitySelector,
/// PossibilityAudioRouter, UI panels, and unit tests.
/// Faithfully ports Matthew Carven's PythonBinaryPossibility / pysynthrack collapse-and-deal logic.
/// </summary>
public static class PossibilityMath
{
    public const int MaxSteps = 16;
    public const int RouteOutputCount = 4;
    public const int FullRouteMask = 0b1111; // Outputs 1, 2, 3, 4

    public static readonly string[] ModeLabels = ["Loop", "Latch", "Dice"];

    // ----- PossibilitySeq (bit states: "0", "1", "?") -----

    public static string NormalizeBitState(string? state) => state?.Trim() switch
    {
        "1" => "1",
        "?" => "?",
        _ => "0",
    };

    /// <summary>Panel click gesture: 0 -> 1 -> ? -> 0 (unrecognized lands on "0").</summary>
    public static string NextBitState(string? state) => state?.Trim() switch
    {
        "0" => "1",
        "1" => "?",
        "?" => "0",
        _ => "0",
    };

    public static int UndecidedBitCount(ReadOnlySpan<string> states, int activeSteps)
    {
        int n = Math.Clamp(activeSteps, 0, Math.Min(MaxSteps, states.Length));
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            if (states[i] == "?") count++;
        }
        return count;
    }

    public static long BitPossibilityCount(ReadOnlySpan<string> states, int activeSteps) =>
        1L << UndecidedBitCount(states, activeSteps);

    public static string FormatBitPossibilities(ReadOnlySpan<string> states, int activeSteps)
    {
        int k = UndecidedBitCount(states, activeSteps);
        if (k == 0)
        {
            return "no ? -> 1 bar, decided";
        }
        long total = 1L << k;
        return $"{k} ? -> {total.ToString("N0", CultureInfo.InvariantCulture)} possible bars";
    }

    /// <summary>
    /// Resolves one bit step ("0", "1", "?") to fire/rest, mutating the 2-slot balanced bag [rests, hits].
    /// Under balanced=true and fair odds (p == 0.5), deals from whichever outcome was dealt least so far,
    /// consuming <paramref name="nextRand"/> ONLY when a real tie/choice exists.
    /// </summary>
    public static bool ResolveBitStep(
        string state,
        float odds,
        bool balanced,
        Span<int> bag,
        Func<double> nextRand)
    {
        if (state == "1") return true;
        if (state == "0") return false;

        if (balanced && MathF.Abs(odds - 0.5f) < 1e-5f)
        {
            int restCount = bag[0];
            int hitCount = bag[1];
            int value;
            if (restCount < hitCount)
            {
                value = 0; // Forced by width-1 bag — RNG not consumed
            }
            else if (hitCount < restCount)
            {
                value = 1; // Forced by width-1 bag — RNG not consumed
            }
            else
            {
                value = nextRand() < 0.5 ? 1 : 0;
            }
            bag[value]++;
            return value == 1;
        }

        return nextRand() < Math.Clamp(odds, 0f, 1f);
    }

    public static bool[] CollapseBitPattern(
        ReadOnlySpan<string> states,
        ReadOnlySpan<float> odds,
        bool balanced,
        Func<double> nextRand)
    {
        int n = Math.Min(states.Length, odds.Length);
        Span<int> bag = stackalloc int[2];
        var result = new bool[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = ResolveBitStep(states[i], odds[i], balanced, bag, nextRand);
        }
        return result;
    }

    // ----- PossibilitySelector / AudioRouter (route subsets of {1..4}) -----

    /// <summary>Parses a route state ("0", "1".."4", "13", "234", "?") into a 4-bit mask (bit 0 = Out 1 .. bit 3 = Out 4).</summary>
    public static int ParseRouteMask(string? state)
    {
        if (string.IsNullOrWhiteSpace(state))
        {
            return 0;
        }

        string trimmed = state.Trim();
        if (trimmed == "?")
        {
            return FullRouteMask;
        }

        int mask = 0;
        foreach (char ch in trimmed)
        {
            if (ch is >= '1' and <= '4')
            {
                mask |= 1 << (ch - '1');
            }
        }
        return mask;
    }

    public static int CountRouteCandidates(int mask) => System.Numerics.BitOperations.PopCount((uint)(mask & FullRouteMask));

    public static string FormatRouteMask(int mask)
    {
        int m = mask & FullRouteMask;
        if (m == 0) return "0";
        if (m == FullRouteMask) return "?";

        var sb = new StringBuilder(4);
        for (int k = 0; k < RouteOutputCount; k++)
        {
            if ((m & (1 << k)) != 0)
            {
                sb.Append((char)('1' + k));
            }
        }
        return sb.ToString();
    }

    /// <summary>Panel click gesture: 0 -> 1 -> 2 -> 3 -> 4 -> ? -> 0 (any open subset jumps to "0").</summary>
    public static string NextRouteState(string? state)
    {
        int mask = ParseRouteMask(state);
        int count = CountRouteCandidates(mask);
        if (count == 0) return "1";
        if (count == 1)
        {
            int single = System.Numerics.BitOperations.TrailingZeroCount((uint)mask) + 1;
            return single < RouteOutputCount ? (single + 1).ToString(CultureInfo.InvariantCulture) : "?";
        }
        return "0";
    }

    public static int UndecidedRouteCount(ReadOnlySpan<int> masks, int activeSteps)
    {
        int n = Math.Clamp(activeSteps, 0, Math.Min(MaxSteps, masks.Length));
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            if (CountRouteCandidates(masks[i]) >= 2)
            {
                count++;
            }
        }
        return count;
    }

    public static ulong RoutePossibilityCount(ReadOnlySpan<int> masks, int activeSteps)
    {
        int n = Math.Clamp(activeSteps, 0, Math.Min(MaxSteps, masks.Length));
        ulong product = 1UL;
        for (int i = 0; i < n; i++)
        {
            int c = CountRouteCandidates(masks[i]);
            if (c >= 2)
            {
                product *= (ulong)c;
            }
        }
        return product;
    }

    public static string FormatRoutePossibilities(ReadOnlySpan<int> masks, int activeSteps)
    {
        int k = UndecidedRouteCount(masks, activeSteps);
        if (k == 0)
        {
            return "no ? -> 1 bar, decided";
        }
        ulong total = RoutePossibilityCount(masks, activeSteps);
        return $"{k} ? -> {total.ToString("N0", CultureInfo.InvariantCulture)} possible bars";
    }

    /// <summary>
    /// Resolves one route mask to an output (1..4) or rest (0), mutating the 4-slot balanced bag.
    /// Zero heap allocations (uses stackalloc). Matches pysynthrack's resolve_route() exactly.
    /// </summary>
    public static int ResolveRouteMask(
        int mask,
        ReadOnlySpan<float> weights,
        bool balanced,
        Span<int> bag,
        Func<double> nextRand)
    {
        int m = mask & FullRouteMask;
        int candCount = CountRouteCandidates(m);
        if (candCount == 0) return 0;

        Span<int> cands = stackalloc int[RouteOutputCount];
        int ci = 0;
        for (int k = 0; k < RouteOutputCount; k++)
        {
            if ((m & (1 << k)) != 0)
            {
                cands[ci++] = k + 1;
            }
        }

        if (candCount == 1) return cands[0];

        Span<double> w = stackalloc double[RouteOutputCount];
        double total = 0.0;
        for (int i = 0; i < candCount; i++)
        {
            double wk = Math.Max(0.0, weights[cands[i] - 1]);
            w[i] = wk;
            total += wk;
        }

        if (total <= 0.0)
        {
            for (int i = 0; i < candCount; i++) w[i] = 1.0;
            total = candCount;
        }

        bool fair = true;
        for (int i = 1; i < candCount; i++)
        {
            if (Math.Abs(w[i] - w[0]) > 1e-6)
            {
                fair = false;
                break;
            }
        }

        if (balanced && fair)
        {
            int lo = int.MaxValue;
            for (int i = 0; i < candCount; i++)
            {
                int b = bag[cands[i] - 1];
                if (b < lo) lo = b;
            }

            Span<int> eligible = stackalloc int[RouteOutputCount];
            int eligibleCount = 0;
            for (int i = 0; i < candCount; i++)
            {
                int cand = cands[i];
                if (bag[cand - 1] == lo)
                {
                    eligible[eligibleCount++] = cand;
                }
            }

            int pick = eligibleCount == 1
                ? eligible[0]
                : eligible[Math.Min(eligibleCount - 1, (int)(nextRand() * eligibleCount))];
            bag[pick - 1]++;
            return pick;
        }

        double u = nextRand() * total;
        double acc = 0.0;
        for (int i = 0; i < candCount; i++)
        {
            acc += w[i];
            if (u < acc)
            {
                return cands[i];
            }
        }

        return cands[candCount - 1];
    }

    public static int[] CollapseRoutePattern(
        ReadOnlySpan<int> masks,
        ReadOnlySpan<float> weights,
        bool balanced,
        Func<double> nextRand)
    {
        Span<int> bag = stackalloc int[RouteOutputCount];
        var result = new int[masks.Length];
        for (int i = 0; i < masks.Length; i++)
        {
            result[i] = ResolveRouteMask(masks[i], weights, balanced, bag, nextRand);
        }
        return result;
    }
}
