using System.Threading.Channels;
using WinGlance.Core;
using WinGlance.Statistics;

internal static class StorageContractTests
{
    internal static Task SparseAndMerge(string _)
    {
        var instant = HourFixture.Origin;
        var app = new BucketData { ObservedSeconds = 7 };
        app.Metric(StatisticMetric.Gpu).Peak = 0;
        app.Metric(StatisticMetric.Gpu).ValidSeconds = 1;
        app.Metric(StatisticMetric.Download).Bytes = 0;
        app.Metric(StatisticMetric.DiskWrite).Bytes = 9007199254740993;
        app.Metric(StatisticMetric.Memory);
        string json = BucketPayload.Encode(app, instant.UtcTicks, false);
        var round = BucketPayload.Decode(json, instant.UtcTicks, instant.UtcTicks + 1);
        SsdHourTests.Check(!json.Contains("\"s\"") && round.Metrics.Count == 3 &&
            round.Metric(StatisticMetric.Gpu) is { Peak: 0, Integral: 0, ValidSeconds: 1, Bytes: null } &&
            round.Metric(StatisticMetric.Download) is { Peak: null, Bytes: 0, ValidSeconds: 0 } &&
            round.Metric(StatisticMetric.DiskWrite).Bytes == 9007199254740993, "sparse nulls, zeros and 64-bit raw counters");
        BucketData Data(long seq, MetricState state)
        {
            var data = new BucketData { System = new() { EtwStateTicks = instant.UtcTicks, EtwState = state } };
            var metric = data.Metric(StatisticMetric.Cpu);
            metric.Peak = 12; metric.PeakUtc = instant;
            metric.Attribution = new(StatisticMetric.Cpu, instant, instant.AddSeconds(-1), instant, 12, HourFixture.Run, seq, null, AttributionQuality.Complete, []);
            return data;
        }
        var left = Data(2, MetricState.Error); var right = Data(1, MetricState.Ready);
        var ab = new BucketData(); ab.Merge(left); ab.Merge(right);
        var ba = new BucketData(); ba.Merge(right); ba.Merge(left);
        SsdHourTests.Check(BucketPayload.Encode(ab, instant.UtcTicks, true) == BucketPayload.Encode(ba, instant.UtcTicks, true) &&
            ab.System?.EtwState == MetricState.Error && ab.Metric(StatisticMetric.Cpu).Attribution?.Sequence == 1, "ETW state precedence and attribution tie");
        return Task.CompletedTask;
    }

    internal static async Task CadenceAndExport(string path)
    {
        foreach (int seconds in new[] { 30, 120, 300 })
        {
            var clock = new ControlledClock(HourFixture.Origin.AddSeconds(7));
            var fixture = new HourFixture(1);
            await using var service = new StatisticsService(path + seconds, TimeZoneInfo.Utc, timeProvider: clock, flushIntervalSeconds: seconds);
            var timer = await clock.Timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            SsdHourTests.Check(timer.Due == TimeSpan.FromSeconds(seconds - 7), "aligned UTC boundary");
            service.Accept(fixture.Frame(1));
            var request = new StatisticsExportRequest(StatisticsRange.CurrentSession, false, "", "overview", "name", false, clock.Now);
            var export = await service.CaptureExportAsync(request);
            SsdHourTests.Check(export.Applications.Single().ObservedSeconds == 1 && export.LastSavedUtc is null && service.WriteTransactions == 0,
                "read-consistent export barrier");
            clock.Now = HourFixture.Origin.AddSeconds(seconds); timer.Fire();
            for (int i = 0; i < 100 && (await service.QueryAsync(StatisticsRange.Today)).LastSavedUtc is null; i++) await Task.Delay(5);
            SsdHourTests.Check(service.WriteTransactions == 1, "boundary flush persisted data");
            service.Accept(fixture.Frame(2)); await service.OnWriterAsync(_ => true);
            clock.Now = clock.Now.AddHours(-1);
            clock.Stamp += TimeSpan.FromSeconds(seconds).Ticks;
            service.Accept(fixture.Frame(3)); await service.OnWriterAsync(_ => true);
            SsdHourTests.Check(service.WriteTransactions == 2, "monotonic oldest-dirty deadline across clock rollback");
            service.Accept(fixture.Frame(4));
        }
    }

    private sealed class ControlledClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now = now;
        internal long Stamp;
        internal Channel<(TimeSpan Due, Action Fire)> Timers { get; } = Channel.CreateUnbounded<(TimeSpan, Action)>();
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override ITimer CreateTimer(TimerCallback cb, object? state, TimeSpan due, TimeSpan period)
        { Timers.Writer.TryWrite((due, () => cb(state))); return new Stub(); }
        private sealed class Stub : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
