using System.Text.Json.Serialization;

namespace AgentManager.Core.Sfx;

/// <summary>A stretch of a take, in seconds from its start.</summary>
public sealed record SoundRegion(double Start, double End)
{
    [JsonIgnore]
    public double Length => End - Start;
}

public sealed record RegionOptions
{
    public double WindowSeconds { get; init; } = 0.010;

    /// <summary>Quieter gaps shorter than this stay inside one clip, so a groan that dips for a breath is not cut in two.</summary>
    public double MinGapSeconds { get; init; } = 0.30;

    /// <summary>A click of the mouse or a lip smack is shorter than any voice line worth keeping.</summary>
    public double MinLengthSeconds { get; init; } = 0.08;

    /// <summary>Kept before the first loud window: a game sound with silence before its onset starts late, so this stays short.</summary>
    public double LeadSeconds { get; init; } = 0.015;

    /// <summary>Kept after the last loud window, for the voice's own decay and breath.</summary>
    public double TailSeconds { get; init; } = 0.12;

    public double OverFloorDb { get; init; } = 12;

    public double UnderPeakDb { get; init; } = 40;

    /// <summary>The threshold never comes closer to the loudest window than this, so a take that is one continuous sound is still one clip.</summary>
    public double MinUnderPeakDb { get; init; } = 10;

    public double SilenceDb { get; init; } = -60;
}

/// <summary>
/// Splits a take into the sounds in it: one take of ten groans becomes ten clips. The threshold sits above the room's
/// noise floor (a low percentile of the take's short-window levels) and within reach of its loudest moment.
/// </summary>
public static class SoundRegions
{
    private const double FLOOR_PERCENTILE = 0.10;

    public static IReadOnlyList<SoundRegion> Find(ReadOnlySpan<float> samples, int rate, RegionOptions? options = null)
    {
        options ??= new RegionOptions();
        var window = Math.Max(1, (int)Math.Round(options.WindowSeconds * rate));
        var windows = (samples.Length + window - 1) / window;
        if (windows == 0 || rate <= 0)
        {
            return [];
        }

        var levels = Levels(samples, window);
        var peak = levels.Max();
        if (peak < options.SilenceDb)
        {
            return [];
        }

        var floor = Floor(levels);
        var threshold = Math.Min(Math.Max(floor + options.OverFloorDb, peak - options.UnderPeakDb), peak - options.MinUnderPeakDb);

        var runs = new List<(int From, int To)>();
        var start = -1;
        for (var w = 0; w <= windows; w++)
        {
            var isLoud = w < windows && levels[w] >= threshold;
            if (isLoud && start < 0)
            {
                start = w;
            }
            else if (!isLoud && start >= 0)
            {
                runs.Add((start, w));
                start = -1;
            }
        }

        var gap = (int)Math.Ceiling(options.MinGapSeconds / options.WindowSeconds);
        var merged = new List<(int From, int To)>();
        foreach (var run in runs)
        {
            if (merged.Count > 0 && run.From - merged[^1].To < gap)
            {
                merged[^1] = (merged[^1].From, run.To);
            }
            else
            {
                merged.Add(run);
            }
        }

        var duration = samples.Length / (double)rate;
        var seconds = window / (double)rate;
        var kept = merged.Where(run => (run.To - run.From) * seconds >= options.MinLengthSeconds).ToList();
        var regions = new List<SoundRegion>(kept.Count);
        for (var i = 0; i < kept.Count; i++)
        {
            var loudFrom = kept[i].From * seconds;
            var loudTo = Math.Min(duration, kept[i].To * seconds);
            var earliest = i == 0 ? 0 : (kept[i - 1].To * seconds + loudFrom) / 2;
            var latest = i == kept.Count - 1 ? duration : (loudTo + (kept[i + 1].From * seconds)) / 2;
            regions.Add(new SoundRegion(Math.Max(earliest, loudFrom - options.LeadSeconds), Math.Min(latest, loudTo + options.TailSeconds)));
        }

        return regions;
    }

    /// <summary>The room's level under a take: a low percentile of its 10 ms levels, in dBFS.</summary>
    public static double NoiseFloorDb(ReadOnlySpan<float> samples, int rate)
    {
        var window = Math.Max(1, (int)Math.Round(new RegionOptions().WindowSeconds * rate));
        return samples.Length == 0 ? -200 : Floor(Levels(samples, window));
    }

    private static double Floor(double[] levels)
    {
        var sorted = levels.Order().ToArray();
        return sorted[(int)((sorted.Length - 1) * FLOOR_PERCENTILE)];
    }

    private static double[] Levels(ReadOnlySpan<float> samples, int window)
    {
        var windows = (samples.Length + window - 1) / window;
        var levels = new double[windows];
        for (var w = 0; w < windows; w++)
        {
            var from = w * window;
            var to = Math.Min(samples.Length, from + window);
            var sum = 0.0;
            for (var i = from; i < to; i++)
            {
                sum += samples[i] * (double)samples[i];
            }

            levels[w] = 10 * Math.Log10((sum / (to - from)) + 1e-20);
        }

        return levels;
    }
}
