using System.Text.Json.Serialization;

namespace WinGlance.Core;

public sealed record WireProcess([property: JsonRequired] ProcessIdentity Identity, [property: JsonRequired] int Software, double? CpuPercent, long? PrivateWorkingSetBytes,
    double? DownloadBytesPerSecond, double? UploadBytesPerSecond, double? DiskReadBytesPerSecond, double? DiskWriteBytesPerSecond,
    [property: JsonRequired] IReadOnlyDictionary<string, double> GpuEngines, long? DedicatedGpuBytes, long? SharedGpuBytes, [property: JsonRequired] MetricState GpuState,
    IReadOnlyDictionary<StatisticMetric, UnavailableReason> Unavailable, ProcessContext? Context);
public sealed record WireAccountingProcess([property: JsonRequired] ProcessIdentity Identity, [property: JsonRequired] int Software, double ObservedSeconds,
    [property: JsonRequired] IReadOnlyDictionary<StatisticMetric, MetricAccounting> Metrics, IReadOnlyDictionary<string, MetricAccounting>? GpuEngines,
    DateTimeOffset? ObservedStartUtc, DateTimeOffset? ObservedEndUtc);
public sealed record WireAccounting(Guid CollectorRunId, long Sequence, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    double IntervalSeconds, WireAccountingProcess[] Processes, SystemAccounting? System, bool Discontinuity, string? DiscontinuityReason);
public sealed record SnapshotWire(int Version, DateTimeOffset Timestamp, double IntervalSeconds, SystemSample System,
    SoftwareIdentity[] Identities, WireProcess[] Processes, IReadOnlyDictionary<string, Capability> Capabilities, bool IsElevated,
    WireAccounting? Accounting)
{
    public const int CurrentVersion = 1;
    public static SnapshotWire From(MonitorSnapshot snapshot)
    {
        // Record equality includes every identity field, not just the grouping key.
        var indexes = new Dictionary<SoftwareIdentity, int>();
        var identities = new List<SoftwareIdentity>();
        int Index(SoftwareIdentity identity)
        {
            if (indexes.TryGetValue(identity, out int index)) return index;
            index = identities.Count; identities.Add(identity); indexes.Add(identity, index); return index;
        }
        var processes = snapshot.Processes.Select(p => new WireProcess(p.Identity, Index(p.Software), p.CpuPercent,
            p.PrivateWorkingSetBytes, p.DownloadBytesPerSecond, p.UploadBytesPerSecond, p.DiskReadBytesPerSecond, p.DiskWriteBytesPerSecond,
            p.GpuEngines, p.DedicatedGpuBytes, p.SharedGpuBytes, p.GpuState, p.Unavailable, p.Context)).ToArray();
        var a = snapshot.Accounting;
        var accounting = a is null ? null : new WireAccounting(a.CollectorRunId, a.Sequence, a.StartUtc, a.EndUtc, a.IntervalSeconds,
            a.Processes.Select(p => new WireAccountingProcess(p.Identity, Index(p.Software), p.ObservedSeconds, p.Metrics,
                p.GpuEngines, p.ObservedStartUtc, p.ObservedEndUtc)).ToArray(), a.System, a.Discontinuity, a.DiscontinuityReason);
        return new(CurrentVersion, snapshot.Timestamp, snapshot.IntervalSeconds, snapshot.System, identities.ToArray(),
            processes, snapshot.Capabilities, snapshot.IsElevated, accounting);
    }

    public MonitorSnapshot ToSnapshot()
    {
        if (Version != CurrentVersion) throw new InvalidDataException($"Unsupported collector protocol version {Version}.");
        if (Identities is null || Processes is null || System is null || Capabilities is null ||
            Identities.Length > 65536 || Processes.Length > 65536 || Accounting?.Processes is { Length: > 65536 })
            throw new InvalidDataException("Invalid snapshot collections.");
        if (!double.IsFinite(IntervalSeconds) || IntervalSeconds < 0 ||
            Processes.Any(p => p is null || p.Identity is null || p.GpuEngines is null || p.Unavailable is null) ||
            Accounting is { } a0 && (a0.Processes is null || a0.Processes.Any(p => p is null || p.Identity is null || p.Metrics is null)))
            throw new InvalidDataException("Invalid snapshot members.");
        SoftwareIdentity Resolve(int index) => index >= 0 && index < Identities.Length && Identities[index] is { } identity
            ? identity : throw new InvalidDataException("Invalid software identity reference.");
        var processes = Processes.Select(p => new ProcessSample(p.Identity, Resolve(p.Software), p.CpuPercent,
            p.PrivateWorkingSetBytes, p.DownloadBytesPerSecond, p.UploadBytesPerSecond, p.DiskReadBytesPerSecond, p.DiskWriteBytesPerSecond,
            p.GpuEngines, p.DedicatedGpuBytes, p.SharedGpuBytes, p.GpuState) { Unavailable = p.Unavailable, Context = p.Context }).ToArray();
        var a = Accounting;
        var accounting = a is null ? null : new AccountingFrame(a.CollectorRunId, a.Sequence, a.StartUtc, a.EndUtc, a.IntervalSeconds,
            a.Processes.Select(p => new ProcessAccounting(p.Identity, Resolve(p.Software), p.ObservedSeconds, p.Metrics,
                p.GpuEngines, p.ObservedStartUtc, p.ObservedEndUtc)).ToArray(), a.System, a.Discontinuity, a.DiscontinuityReason);
        return new(Timestamp, IntervalSeconds, System, processes, Capabilities, IsElevated) { Accounting = accounting };
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SnapshotWire))]
[JsonSerializable(typeof(MonitorSnapshot))]
public partial class SnapshotJsonContext : JsonSerializerContext;
