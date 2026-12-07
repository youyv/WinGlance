using WinGlance.Core;

namespace WinGlance.Statistics;

public sealed partial class StatisticsService
{
    private SpikeAttribution? AttributePeak(StatisticMetric metric, MetricAccounting system, AccountingFrame frame)
    {
        if (!SpikeSnapshots.Metrics.Contains(metric) || !TryWindow(system, frame, out var start, out var end)) return null;
        var at = system.PeakUtc ?? end;
        var quality = SpikeSnapshots.Quality(frame, metric);
        string? engine = metric == StatisticMetric.Gpu ? frame.System?.GpuEngine : null;
        var contributors = new List<SpikeContributor>();
        // Never combine independent per-process maxima. Rates are computed from this frame's
        // source intervals and are labelled as such. Source clock differences remain explicit.
        foreach (var group in frame.Processes.GroupBy(p => AppId(p.Software, p.Identity, frame.CollectorRunId)))
        {
            var members = group.GroupBy(p => p.Identity).Select(p => p.Last()).ToArray();
            if (metric == StatisticMetric.Gpu)
            {
                if (engine is null) { quality |= AttributionQuality.Unavailable; continue; }
                members = members.Select(p =>
                {
                    var selected = p.GpuEngines?.GetValueOrDefault(engine) ??
                        (p.GpuEngines is not null && p.Metrics.GetValueOrDefault(metric) is { State: MetricState.Ready } gpu
                            ? gpu with { Integral = 0, Peak = 0 } : new(null, 0, State: MetricState.Error));
                    return p with { Metrics = new Dictionary<StatisticMetric, MetricAccounting> { [metric] = selected },
                        GpuEngines = new Dictionary<string, MetricAccounting> { [engine] = selected } };
                }).ToArray();
            }
            var segments = ProcessAccountingAggregation.AggregateMetric(members, metric, frame);
            // Native CPU/ETW/PDH clocks end at different points inside one collection pass.
            // Prefer a segment covering the peak instant; otherwise use the last overlapping
            // source interval from this SAME frame, explicitly marked DifferentWindow below.
            // Disjoint old/exited tails are excluded rather than shifted to a new system spike.
            var matching = segments.Where(v => TryWindow(v, frame, out var a, out var b) &&
                a < end && b > start && b <= frame.EndUtc).OrderBy(v => v.EndUtc ?? frame.EndUtc).ToArray();
            if (matching.Length == 0)
            {
                quality |= segments.Count == 0 ? AttributionQuality.MissingMembers : AttributionQuality.DifferentWindow;
                continue;
            }
            var source = matching.LastOrDefault(v => TryWindow(v, frame, out var a, out var b) && a < at && b >= at) ?? matching[^1];
            TryWindow(source, frame, out var from, out var to);
            if (from != start || to != end) quality |= AttributionQuality.DifferentWindow;
            double value = source.Integral!.Value / source.ValidSeconds;
            if (!double.IsFinite(value) || value < 0) { quality |= AttributionQuality.MissingMembers; continue; }
            var software = members[0].Software;
            contributors.Add(new(group.Key, software.StatisticsDisplayName ?? software.DisplayName, value, from, to));
        }
        return new(metric, at, start, end, system.Peak, frame.CollectorRunId, frame.Sequence, engine, quality, contributors);
    }
}
