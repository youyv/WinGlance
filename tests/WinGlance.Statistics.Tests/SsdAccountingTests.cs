using System.Security.Cryptography;
using System.Text;
using WinGlance.Core;
using WinGlance.Statistics;
using WinGlance.Windows.Identity;
using WinGlance.Windows.Telemetry;

internal static class SsdAccountingTests
{
    private static readonly DateTimeOffset Origin = HourFixture.Origin;
    private static void Require(bool value, string message) => SsdHourTests.Check(value, message);
    private static SoftwareIdentity Live(string name, string? path, int pid) =>
        new(IdentityPolicy.GroupKey(pid, Origin.UtcTicks, name, path, 1), name, name + ".exe", path, null, SoftwareCategory.Application, "fixture");
    internal static async Task IdentityAndIntervals(string path)
    {
        const string hostPath = @"C:\Windows\System32\svchost.exe";
        var live = Live("svchost", hostPath, 1);
        var first = StatisticsIdentity.Bind(live, null, null);
        var services = new[] { new HostedService("Dnscache", ""), new HostedService("DNSCACHE", "") };
        var late = StatisticsIdentity.Bind(live, first, services);
        Require(first.StatisticsKey == "host:" + hostPath.ToUpperInvariant() && first.StatisticsKey == late.StatisticsKey, "first-frame svchost remains sticky after SCM update");
        var next = StatisticsIdentity.Bind(live, null, services);
        Require(next.StatisticsKey == "service-host:" + hostPath.ToUpperInvariant() + ":DNSCACHE" &&
            next.StatisticsDisplayName!.Contains("DNSCACHE"), "fresh generation admits sorted/deduplicated proven services");
        Require(StatisticsIdentity.Bind(live, null, [new("user+service", "")]).StatisticsKey == first.StatisticsKey, "unadmitted service fallback");
        var unknown = Enumerable.Range(0, 1000).Select(i => StatisticsIdentity.Bind(Live("unknown" + i, null, i), null, null)).ToArray();
        Require(unknown.Select(s => s.StatisticsKey).Distinct().Single() == "unverified-image:@OTHER" &&
            unknown.Select(s => s.StatisticsDisplayName).Distinct().Single() == "其他未验证路径短命进程", "fixed unverified bound");
        Require(StatisticsIdentity.Bind(Live("git", null, 2), null, null).StatisticsKey == "unverified-image:GIT", "versioned basename");
        Require(VolumeDevicePaths.Match(@"\Device\Vol10\app", [( @"\Device\Vol1", @"C:\" )]) is null &&
            VolumeDevicePaths.Match(@"\Device\Vol1\sub\app", [(@"\Device\Vol1", @"C:\"), (@"\Device\Vol1\sub", @"D:\mount")]) == @"D:\mount\app", "whole component longest mount");

        long born = Origin.UtcTicks;
        var zero = TerminalCpuAccounting.Measure(born, born + 5000, 0, 0, born, born + 5000, 4, null, false);
        Require(zero is { CpuTicksDelta: 0, Peak: 0, ValidSeconds: .0005 }, "verified submillisecond CPU zero");
        var tail = TerminalCpuAccounting.Measure(born, born + 200000, 1000, 2000, born, born + 200000, 4, (born + 100000, 1700), true);
        Require(tail?.CpuTicksDelta == 1300 && tail.StartUtc?.UtcTicks == born + 100000, "same-generation baseline delta");
        Require(TerminalCpuAccounting.Measure(born, born + 10000, long.MaxValue, 1, born, born + 20000, 4, null, false) is null &&
            TerminalCpuAccounting.Measure(born, born + 10000, 1, 1, born + 1, born + 20000, 4, null, false) is null, "overflow and recording boundary");
        var clock = new TestClock(Origin);
        await using var store = new StatisticsService(path, TimeZoneInfo.Utc, timeProvider: clock);
        var fixture = new HourFixture(2);
        for (int i = 1; i <= 300; i++)
        {
            var frame = fixture.Frame(i);
            var members = frame.Accounting!.Processes.Select((p, j) =>
            {
                var host = StatisticsIdentity.Bind(Live("svchost", hostPath, j + 1), i >= 16 ? first : null, i >= 16 ? services : null);
                return p with { Software = host, Metrics = new Dictionary<StatisticMetric, MetricAccounting>
                    { [StatisticMetric.Download] = new(1000000,1,1000000,BytesDelta:1000000) } };
            }).ToArray();
            clock.Set(frame.Timestamp);
            Require(store.Accept(frame with { Processes = frame.Processes.Select((p,j) => p with { Software = members[j].Software }).ToArray(),
                Accounting = frame.Accounting with { Processes = members } }), "group admission");
            if (i % 40 == 0) await store.OnWriterAsync(_ => true);
        }
        var app = (await store.QueryAsync(StatisticsRange.CurrentSession)).Applications.Single();
        var download = app.Metrics[StatisticMetric.Download];
        Require(app.ObservedSeconds == 300 && app.IsRunning && download.Bytes == 600000000 && download.Average == 2000000 && download.Peak == 2000000,
            "300s concurrent host aggregation");
        var one = fixture.Frame(1).Accounting!;
        var longLived = one.Processes[0];
        var shortLived = one.Processes[1] with { Identity = new(42, Origin.AddMilliseconds(400).UtcTicks),
            ObservedSeconds = 0, ObservedEndUtc = Origin.AddMilliseconds(420), Metrics = new Dictionary<StatisticMetric, MetricAccounting>() };
        var windows = ProcessAccountingAggregation.AggregateMetric([longLived, shortLived], StatisticMetric.Memory, one);
        Require(Math.Abs(windows.Sum(w => w.ValidSeconds) - .98) < 1e-12 &&
            ProcessAccountingAggregation.ObservedWindows([longLived,shortLived], one).Sum(w => (w.End - w.Start).TotalSeconds) == 1, "three-endpoint gauge gap");
        var pkg = Live("App", @"C:\App.exe", 42) with { Key = "package:17:Family|Application" };
        foreach (var identity in new[] { pkg, Live("App", @"C:\App.exe", 42) })
        {
            var key = StatisticsIdentity.Bind(identity, null, null).StatisticsKey!;
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())));
            var liveFrame = fixture.Frame(301) with { Processes = [] };
            var p = liveFrame.Accounting!.Processes[0] with { Software = identity };
            liveFrame = liveFrame with { Accounting = liveFrame.Accounting with { CollectorRunId = Guid.NewGuid(), Processes = [p] } };
            store.Accept(liveFrame);
            Require((await store.QueryApplicationAsync(StatisticsRange.CurrentSession, hash)).Application is not null, "legacy file/package public hash");
        }
    }

    internal static async Task AtomicCoverage(string path)
    {
        var fixture = new HourFixture(2);
        var clock = new TestClock(Origin);
        await using var store = new StatisticsService(path, TimeZoneInfo.Utc, timeProvider: clock);
        var first = fixture.Frame(1);
        store.BeforeFramePublish = () => throw new InvalidOperationException("pre-publish fault");
        store.Accept(first);
        var failed = await store.QueryAsync(StatisticsRange.Today);
        Require(failed.Applications.Count == 0 && failed.System.ObservedSeconds == 0 && failed.LastRecordedUtc is null, "no half frame");
        store.BeforeFramePublish = null;
        store.Accept(first); store.Accept(first);
        await store.FlushAsync();
        var applied = await store.QueryAsync(StatisticsRange.Today);
        Require(applied.Applications.Count == 2 && applied.System.ObservedSeconds == 1 && applied.Applications.All(a => a.ObservedSeconds == 1), "idempotent full-frame retry");
        var second = fixture.Frame(9);
        var member = second.Accounting!.Processes[0];
        // Advance only one vector slot while another metric already ends at a later tick.
        var interval = new MetricAccounting(1,1,1,StartUtc:Origin,EndUtc:Origin.AddSeconds(1));
        var delayed = member with { Metrics = new Dictionary<StatisticMetric, MetricAccounting> {
            [StatisticMetric.Gpu] = interval with { StartUtc = Origin.AddSeconds(8), EndUtc = Origin.AddSeconds(9) } } };
        store.Accept(second with { Accounting = second.Accounting with { Processes = [delayed] } });
        await store.FlushAsync();
        string vectorSql = "SELECT vector FROM coverage ORDER BY finish DESC LIMIT 1";
        string before = await store.OnWriterAsync(db => { using var c = db.CreateCommand(); c.CommandText = vectorSql; return (string)c.ExecuteScalar()!; });
        long writes = store.CoverageWrites;
        var third = fixture.Frame(10);
        var lag = member with { Metrics = new Dictionary<StatisticMetric, MetricAccounting> {
            [StatisticMetric.Cpu] = interval with { StartUtc=Origin.AddSeconds(1), EndUtc=Origin.AddSeconds(2) } } };
        store.Accept(third with { Accounting = third.Accounting! with { Processes = [lag] } });
        await store.FlushAsync();
        string after = await store.OnWriterAsync(db => { using var c = db.CreateCommand(); c.CommandText = vectorSql; return (string)c.ExecuteScalar()!; });
        long max = await store.OnWriterAsync(db => { using var c = db.CreateCommand(); c.CommandText = "SELECT max(finish) FROM coverage"; return (long)c.ExecuteScalar()!; });
        Require(before != after && store.CoverageWrites == writes + 1 && max == Origin.AddSeconds(9).UtcTicks, "dirty full vector with unchanged max");
    }

    internal static async Task CatalogAndVersions(string path)
    {
        var fixture = new HourFixture(2);
        var clock = new TestClock(Origin);
        string source = Path.Combine(Path.GetDirectoryName(path)!, "source.png");
        File.WriteAllBytes(source, [1, 2, 3]);
        var stamp = File.GetLastWriteTimeUtc(source);
        MonitorSnapshot Frame(int seq, DateTimeOffset at, bool both, bool baseline)
        {
            var f = fixture.Frame(seq);
            var members = f.Accounting!.Processes.Take(both ? 2 : 1).Select(p => p with { Software = p.Software with { IconPath = source } }).ToArray();
            return f with { Timestamp = at, Processes = [], Accounting = f.Accounting with
                { StartUtc = at.AddSeconds(-1), EndUtc = at, Processes = members, Discontinuity = baseline } };
        }
        await using (var store = new StatisticsService(path, TimeZoneInfo.Utc, HourFixture.Session, clock))
        {
            store.Accept(Frame(1, Origin, true, false)); await store.FlushAsync();
            string oldIcon = (await store.QueryAsync(StatisticsRange.Today)).Applications.Select(a => a.Software.IconPath!).Distinct().Single();
            Require(store.IconCopies == 1, "coalesced copy");
            long writes = store.ApplicationWrites;
            store.Accept(Frame(2, Origin.AddSeconds(2), true, true));
            store.Accept(Frame(3, Origin.AddSeconds(-1), false, true));
            await store.FlushAsync();
            Require(store.ApplicationWrites == writes, "baseline and clock rollback zero catalog writes");
            var rolledBack = (await store.QueryAsync(StatisticsRange.Today)).Applications.OrderBy(a => a.Software.ProcessName).ToArray();
            Require(rolledBack[0].LastSeenUtc == Origin.AddSeconds(-1) && rolledBack[1].LastSeenUtc == Origin.AddSeconds(2),
                "reception order wins across a backwards clock step");
            File.WriteAllBytes(source, [3,2,1]); File.SetLastWriteTimeUtc(source, stamp);
            var replacement = Frame(4, Origin.AddMinutes(11), false, true);
            // Filesystem change notification is asynchronous. Keep delivering the same source
            // without advancing its timestamp or the content revalidation interval.
            for (int i = 0; i < 100 && store.IconCopies == 1; i++)
            {
                store.Accept(replacement with { Accounting = replacement.Accounting! with { Sequence = i + 4 } });
                await store.OnWriterAsync(_ => true);
                if (store.IconCopies == 1) await Task.Delay(10);
            }
            await store.FlushAsync();
            var apps = (await store.QueryAsync(StatisticsRange.Today)).Applications;
            Require(store.IconCopies == 2 && apps.Select(a => a.Software.IconPath).Distinct().Count() == 2 &&
                apps.All(a => File.Exists(a.Software.IconPath)), "immutable source version, same length and timestamp");
        }
        await using var reopened = new StatisticsService(path, TimeZoneInfo.Utc, HourFixture.Session, clock);
        var persisted = (await reopened.QueryAsync(StatisticsRange.Today)).Applications.OrderBy(a => a.Software.ProcessName).ToArray();
        Require(persisted[0].LastSeenUtc == Origin.AddMinutes(11) && persisted[1].LastSeenUtc == Origin.AddSeconds(2),
            "latest remembered baseline and departed cohort after restart");
    }
}
