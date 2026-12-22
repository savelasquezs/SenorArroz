using SenorArroz.Domain.Enums;

namespace SenorArroz.Application.Common.Helpers;

public record TrackingGap(DateTime From, DateTime To);
public record TrackingCoverage(double Percent, DateTime? LastPoint, IReadOnlyList<TrackingGap> Gaps)
{
    public static TrackingCoverage Calculate(DateTime start, DateTime end,
        IEnumerable<(DateTime At, DeliveryTrackingMode? Mode)> samples, int activeSeconds, int lightSeconds)
    {
        var gaps = new List<TrackingGap>();
        var previous = start;
        DateTime? last = null;
        var tolerance = 90d;
        foreach (var (at, mode) in samples)
        {
            if (at < previous || at > end) continue;
            var interval = mode == DeliveryTrackingMode.Light ? lightSeconds : activeSeconds;
            var limit = Math.Max(90, interval * 1.5);
            if ((at - previous).TotalSeconds > (last == null ? limit : Math.Min(tolerance, limit)))
                gaps.Add(new(previous, at));
            previous = at;
            last = at;
            tolerance = limit;
        }
        if (end > previous && (last == null || (end - previous).TotalSeconds > tolerance))
            gaps.Add(new(previous, end));
        var seconds = (end - start).TotalSeconds;
        var covered = seconds - gaps.Sum(g => (g.To - g.From).TotalSeconds);
        return new(last == null || seconds <= 0 ? 0 : Math.Round(100 * covered / seconds, 1), last, gaps);
    }
}
