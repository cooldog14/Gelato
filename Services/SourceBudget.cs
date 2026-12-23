using MediaBrowser.Model.Dto;

namespace Gelato.Services;

internal static class SourceBudget
{
    internal static bool FullHd(string? name) => name?.Contains("1080", StringComparison.OrdinalIgnoreCase) == true;

    internal static int Best<T>(IReadOnlyList<T> rows, Func<T, MediaSourceInfo> source, int limit)
    {
        if (limit <= 0 || rows.Count < 2) return 0;
        var best = 0;
        var bestRank = (Tier: 4, Rate: 0d);
        var runtime = source(rows[0]).RunTimeTicks;
        for (var i = 0; i < rows.Count; i++)
        {
            var s = source(rows[i]);
            // A provider's short error clip must not win on bitrate.
            if (runtime is > 0 && s.RunTimeTicks is > 0 && s.RunTimeTicks < runtime / 2) continue;
            var rate = s.Bitrate is > 0 ? s.Bitrate.Value
                : s.Size is > 0 && s.RunTimeTicks is > 0 ? s.Size.Value * 8d * TimeSpan.TicksPerSecond / s.RunTimeTicks.Value : 0;
            if (rate <= 0) continue;
            if (i == 0 && rate <= limit) return 0;
            var rank = rate <= limit ? (FullHd(s.Name) ? 0 : 1, -rate) : (2, rate);
            if (rank.CompareTo(bestRank) >= 0) continue;
            bestRank = rank;
            best = i;
        }
        return best;
    }
}
