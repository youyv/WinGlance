using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace WinGlance.Core;

[Flags]
public enum AttributionQuality { Complete = 0, MissingMembers = 1, Discontinuity = 2, LostEvents = 4, Unattributed = 8, DifferentWindow = 16, Unavailable = 32 }

// No executable paths or mutable identity objects are retained or exported.
public sealed record SpikeContributor(string Key, string Name, double Value,
    DateTimeOffset? StartUtc = null, DateTimeOffset? EndUtc = null);

public sealed class SpikeAttribution
{
    public StatisticMetric Metric { get; }
    public DateTimeOffset Timestamp { get; }
    public DateTimeOffset StartUtc { get; }
    public DateTimeOffset EndUtc { get; }
    public double? SystemValue { get; }
    public Guid CollectorRunId { get; }
    public long Sequence { get; }
    public string? GpuEngine { get; }
    public AttributionQuality Quality { get; }
    public IReadOnlyList<SpikeContributor> Contributors { get; }
    [JsonConstructor]
    public SpikeAttribution(StatisticMetric metric, DateTimeOffset timestamp, DateTimeOffset startUtc,
        DateTimeOffset endUtc, double? systemValue, Guid collectorRunId, long sequence, string? gpuEngine,
        AttributionQuality quality, IReadOnlyList<SpikeContributor> contributors)
    {
        Metric = metric; Timestamp = timestamp; StartUtc = startUtc; EndUtc = endUtc;
        SystemValue = systemValue; CollectorRunId = collectorRunId; Sequence = sequence;
        GpuEngine = gpuEngine; Quality = quality;
        Contributors = Array.AsReadOnly(contributors.Where(c => double.IsFinite(c.Value) && c.Value >= 0)
            .OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(3).ToArray());
    }
}

public sealed record SystemHistoryPoint(DateTimeOffset Timestamp, IReadOnlyDictionary<StatisticMetric, SpikeAttribution> Metrics)
{
    public double? Cpu => Metrics.GetValueOrDefault(StatisticMetric.Cpu)?.SystemValue;
    public double? Gpu => Metrics.GetValueOrDefault(StatisticMetric.Gpu)?.SystemValue;
}

public static class SpikeSnapshots
{
    public static IReadOnlyList<StatisticMetric> Metrics { get; } = Array.AsReadOnly(new[]
        { StatisticMetric.Cpu, StatisticMetric.Gpu, StatisticMetric.Download, StatisticMetric.Upload, StatisticMetric.DiskRead, StatisticMetric.DiskWrite });

    public static SystemHistoryPoint Live(MonitorSnapshot frame)
    {
        var groups = frame.Processes.GroupBy(p => p.Software.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.GroupBy(p => p.Identity).Select(p => p.Last()).ToArray()).ToArray();
        var result = new Dictionary<StatisticMetric, SpikeAttribution>();
        foreach (var metric in Metrics)
        {
            double? system = SystemValue(frame.System, metric);
            var quality = system is null ? AttributionQuality.Unavailable : AttributionQuality.Complete;
            quality |= Quality(frame.Accounting, metric);
            string? engine = metric == StatisticMetric.Gpu ? frame.System.GpuEngine : null;
            if (metric == StatisticMetric.Gpu && engine is null) quality |= AttributionQuality.Unavailable;
            var candidates = new List<SpikeContributor>();
            foreach (var members in groups)
            {
                double sum = 0; bool valid = true;
                foreach (var p in members)
                {
                    double? value = metric == StatisticMetric.Gpu
                        ? p.GpuState == MetricState.Ready && engine is not null ? p.GpuEngines.GetValueOrDefault(engine) : null
                        : ProcessMetricAvailability.Value(p, metric);
                    if (value is not { } v || !double.IsFinite(v) || v < 0) { valid = false; break; }
                    sum += v;
                }
                if (!valid || !double.IsFinite(sum)) { quality |= AttributionQuality.MissingMembers; continue; }
                candidates.Add(new(members[0].Software.Key, members[0].Software.DisplayName, sum));
            }
            double interval = double.IsFinite(frame.IntervalSeconds) ? Math.Clamp(frame.IntervalSeconds, 0, 3600) : 0;
            result[metric] = new(metric, frame.Timestamp, frame.Timestamp.AddSeconds(-interval), frame.Timestamp,
                system, frame.Accounting?.CollectorRunId ?? Guid.Empty, frame.Accounting?.Sequence ?? 0,
                engine, quality, candidates);
        }
        return new(frame.Timestamp, new ReadOnlyDictionary<StatisticMetric, SpikeAttribution>(result));
    }

    public static AttributionQuality Quality(AccountingFrame? frame, StatisticMetric metric)
    {
        var result = frame?.Discontinuity == true ? AttributionQuality.Discontinuity : AttributionQuality.Complete;
        if (metric is StatisticMetric.Download or StatisticMetric.Upload or StatisticMetric.DiskRead or StatisticMetric.DiskWrite && frame?.System?.EtwQuality is { } q)
        {
            if (q.LostEvents > 0) result |= AttributionQuality.LostEvents;
            if (q.UnattributedEvents > 0) result |= AttributionQuality.Unattributed;
            if (q.State != MetricState.Ready) result |= AttributionQuality.Unavailable;
        }
        return result;
    }

    public static double? SystemValue(SystemSample system, StatisticMetric metric) => metric switch
    {
        StatisticMetric.Cpu => system.CpuPercent, StatisticMetric.Gpu => system.GpuPercent,
        StatisticMetric.Download => system.DownloadBytesPerSecond, StatisticMetric.Upload => system.UploadBytesPerSecond,
        StatisticMetric.DiskRead => system.DiskReadBytesPerSecond, StatisticMetric.DiskWrite => system.DiskWriteBytesPerSecond, _ => null
    };
}
