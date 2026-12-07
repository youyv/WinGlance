using WinGlance.Core;

internal sealed class HourFixture(int count)
{
    internal static readonly DateTimeOffset Origin = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    internal static readonly Guid Run = new("c29473c1-f590-489d-a2ce-39a47ef10116");
    internal static readonly Guid Session = new("26da15cb-2974-4f53-8d7e-f2ee488cb8c7");
    private static readonly Dictionary<string, double> NoEngines = [];
    private static readonly Dictionary<string, Capability> Capabilities = [];
    private readonly ProcessSample[] _live = Enumerable.Range(0, count).Select(i =>
    {
        string path = $@"C:\Synthetic\App{i:D3}.exe";
        var software = new SoftwareIdentity("file:1:" + path, $"App {i}", $"App{i:D3}.exe", path, "Synthetic", SoftwareCategory.Application, "fixture");
        return new ProcessSample(new(i + 1000, Origin.AddMinutes(-1).UtcTicks), software, 0, 0, 0, 0, 0, 0, NoEngines, 0, 0);
    }).ToArray();

    private static Dictionary<StatisticMetric, MetricAccounting> Metrics(int i) => new()
    {
        [StatisticMetric.Cpu] = new(.125, 1, .125, CpuTicksDelta: 20000),
        [StatisticMetric.Memory] = new(1048576 + i, 1, 1048576 + i),
        [StatisticMetric.Gpu] = new(0, 1, 0),
        [StatisticMetric.DedicatedGpuMemory] = new(0, 1, 0),
        [StatisticMetric.SharedGpuMemory] = new(0, 1, 0),
        [StatisticMetric.Download] = new(1024 + i, 1, 1024 + i, BytesDelta: 1024 + i),
        [StatisticMetric.Upload] = new(128, 1, 128, BytesDelta: 128),
        [StatisticMetric.DiskRead] = new(2048, 1, 2048, BytesDelta: 2048),
        [StatisticMetric.DiskWrite] = new(512, 1, 512, BytesDelta: 512)
    };
    private ProcessAccounting[]? _accounting;
    private readonly SystemAccounting _system = new(Metrics(0), "fixture", TotalMemoryBytes: 17179869184);
    internal MonitorSnapshot Frame(int second)
    {
        _accounting ??= _live.Select((p, i) => new ProcessAccounting(p.Identity, p.Software, 1, Metrics(i))).ToArray();
        var end = Origin.AddSeconds(second);
        return new(end, 1, new(0, 0, 0, 0, 0, 0, 0, 0, "fixture"), _live, Capabilities, false)
        { Accounting = new(Run, second, end.AddSeconds(-1), end, 1, _accounting, _system, second == 0) };
    }
}

internal sealed class HourClock : TimeProvider
{
    internal DateTimeOffset Now = HourFixture.Origin;
    public override DateTimeOffset GetUtcNow() => Now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new DisabledTimer();
    private sealed class DisabledTimer : ITimer
    {
        public bool Change(TimeSpan due, TimeSpan period) => true;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
