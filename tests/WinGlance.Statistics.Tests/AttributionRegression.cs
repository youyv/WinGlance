using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using WinGlance.Core;
using WinGlance.Statistics;

internal static class AttributionRegression
{
    internal static async Task Run(string path)
    {
        var clock = new Clock(); var run = Guid.NewGuid();
        var start = clock.GetUtcNow();
        const string engine = "luid_0x1_0x2_phys_0_eng_0_engtype_3D";
        const string other = "luid_0x3_0x4_phys_0_eng_1_engtype_Copy";
        MonitorSnapshot Frame(long seq, double peak, string leader = "Alpha", bool partial = false, bool gap = false)
        {
            var end = start.AddSeconds(seq); var from = end.AddSeconds(-1);
            MetricAccounting M(double rate) => new(rate, 1, rate, StartUtc: from, EndUtc: end);
            var all = SpikeSnapshots.Metrics.ToDictionary(m => m, _ => M(peak));
            ProcessAccounting P(int pid, string name, double rate, double gpu, double alternate, bool missing = false) => new(
                new(pid, start.AddHours(-1).UtcTicks), new(name, name, name, "C:\\test\\" + name + ".exe", null, SoftwareCategory.Application, "test"), 1,
                SpikeSnapshots.Metrics.ToDictionary(m => m, m => missing ? new MetricAccounting(null, 0, State: MetricState.WarmingUp) : M(m == StatisticMetric.Gpu ? Math.Max(gpu, alternate) : rate)),
                new Dictionary<string, MetricAccounting> { [engine] = M(gpu), [other] = M(alternate) }, from, end);
            ProcessAccounting[] processes = [P(101, leader, 35, 8, 80), P(102, leader, 10, 7, 5, partial),
                P(103, "Beta", 20, 35, 1), P(104, "Gamma", 10, 10, 3), P(105, "Delta", 5, 2, 5)];
            var system = new SystemAccounting(all, EtwQuality: new(5, 0, 0, 0, 1, 2, 1, MetricState.Ready)) { GpuEngine = engine };
            return new(end, 1, new(peak, 1, 0, peak, peak, peak, peak, peak, "test"), [], new Dictionary<string, Capability>(), false)
            { Accounting = new(run, seq, from, end, 1, processes, system, gap, gap ? "test gap" : null) };
        }
        SpikeAttribution? Snapshot(StatisticsSnapshot snapshot, StatisticMetric metric = StatisticMetric.Cpu) => snapshot.System.Metrics[metric].Attribution;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
        string? originalKey;
        await using (var store = new StatisticsService(path, TimeZoneInfo.Utc, timeProvider: clock))
        {
            clock.Now = start.AddSeconds(1); store.Accept(Frame(1, 60));
            var first = await store.QueryAsync(StatisticsRange.Today);
            var a = Snapshot(first)!;
            Check(a.Sequence == 1 && a.Timestamp == start.AddSeconds(1) && a.StartUtc == start && a.EndUtc == start.AddSeconds(1), "peak timestamp/source interval binding");
            Check(a.Contributors.Count == 3 && a.Contributors[0].Name == "Alpha" && a.Contributors[0].Value == 45, "same-frame application aggregation and top-three bound");
            originalKey = a.Contributors[0].Key;
            Check(first.Applications.Any(p => p.AppId == originalKey), "historical contributor key selects exact application");
            Check(!originalKey.Contains("test", StringComparison.OrdinalIgnoreCase) && !originalKey.Contains('\\'), "historical attribution contains no executable path keys");
            Check(a.Contributors is not SpikeContributor[], "published contributors cannot expose a mutable input array");
            var gpu = Snapshot(first, StatisticMetric.Gpu)!;
            Check(gpu.GpuEngine == engine && gpu.Contributors[0].Name == "Beta" && gpu.Contributors[0].Value == 35 && gpu.Contributors[1].Value == 15, "GPU ranking restricted to system busiest physical engine");
            Check(Snapshot(first, StatisticMetric.Download)!.Quality.HasFlag(AttributionQuality.LostEvents | AttributionQuality.Unattributed), "quality loss/unattributed flags persist");
            await store.FlushAsync();
            clock.Now = start.AddSeconds(2); store.Accept(Frame(2, 60, "Changed"));
            Check(Snapshot(await store.QueryAsync(StatisticsRange.Today))!.Sequence == 1, "equal peak cannot replace original attribution after flush");
            clock.Now = start.AddSeconds(3); store.Accept(Frame(3, 40, "Changed"));
            await store.FlushAsync();
            Check(Snapshot(await store.QueryAsync(StatisticsRange.Today))!.Sequence == 1, "lower peak cannot replace stored attribution");
            clock.Now = start.AddSeconds(4); store.Accept(Frame(4, 75, "New", partial: true));
            var higher = Snapshot(await store.QueryAsync(StatisticsRange.Today))!;
            Check(higher.Sequence == 4 && higher.Contributors.All(p => p.Name != "New") && higher.Quality.HasFlag(AttributionQuality.MissingMembers), "higher peak atomically refreshes contributors, skips partial application");
            Check(a.Sequence == 1 && a.Contributors[0].Name == "Alpha", "earlier query remains frozen");
            clock.Now = start.AddSeconds(5); store.Accept(Frame(5, 99, gap: true));
            Check(Snapshot(await store.QueryAsync(StatisticsRange.Today))!.Sequence == 4, "discontinuity never fabricates peak attribution");
            // A late source interval must not be relabelled as the current system peak.
            var different = Frame(6, 85);
            var accounting = different.Accounting!;
            different = different with { Accounting = accounting with { Processes = accounting.Processes.Select(p => p with
                { Metrics = p.Metrics.ToDictionary(v => v.Key, v => v.Value with { EndUtc = start.AddSeconds(5), StartUtc = start.AddSeconds(4) }) }).ToArray() } };
            clock.Now = start.AddSeconds(6); store.Accept(different);
            var mismatch = Snapshot(await store.QueryAsync(StatisticsRange.Today))!;
            Check(mismatch.Contributors.Count == 0 && mismatch.Quality.HasFlag(AttributionQuality.DifferentWindow), "different source instants cannot be attached to current peak");
            await store.FlushAsync();
        }
        await using (var reopened = new StatisticsService(path, TimeZoneInfo.Utc, timeProvider: clock))
        {
            var saved = await reopened.QueryAsync(StatisticsRange.Today);
            Check(Snapshot(saved)!.Sequence == 6 && Snapshot(saved)!.SystemValue == 85, "restart restores peak and exact attribution together");
            Check(saved.SystemTrend.All(p => p.Metrics.Values.All(m => m.Attribution?.Contributors.Count is null or <= 3)), "every persisted bucket remains bounded");
            await reopened.ResetAsync(StatisticsRange.Today);
            Check(Snapshot(await reopened.QueryAsync(StatisticsRange.Today)) is null, "reset removes attributed peaks");
            clock.Now = start.AddSeconds(7); reopened.Accept(Frame(7, 20)); await reopened.FlushAsync();
        }
        // Emulate an existing database written before this additive JSON field existed.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            var rows = new List<(int Day, int Kind, long Sid, long Start, long Eid, string Json)>();
            using (var read = db.CreateCommand())
            {
                read.CommandText = "SELECT day_num,kind,sid,start,eid,finish,data FROM bucket_rows";
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    var data = BucketPayload.Decode(reader.GetString(6), reader.GetInt64(3), reader.GetInt64(5));
                    var legacy = new LegacyBucketData { Metrics = data.Metrics, ObservedSeconds = data.ObservedSeconds };
                    if (data.System is { } systemFields) legacy.Merge(systemFields);
                    var json = System.Text.Json.JsonSerializer.SerializeToNode(legacy, StatisticsJsonContext.Default.LegacyBucketData)!;
                    foreach (var metric in json["Metrics"]!.AsObject()) metric.Value!.AsObject().Remove("Attribution");
                    rows.Add((reader.GetInt32(0),reader.GetInt32(1),reader.GetInt64(2),reader.GetInt64(3),reader.GetInt64(4),json.ToJsonString()));
                }
            }
            foreach (var row in rows)
            {
                using var write = db.CreateCommand();
                write.CommandText = "UPDATE bucket_rows SET data=$json WHERE (day_num,kind,sid,start,eid)=($day,$kind,$sid,$start,$eid)";
                write.Parameters.AddWithValue("$json", row.Json); write.Parameters.AddWithValue("$day", row.Day);
                write.Parameters.AddWithValue("$kind", row.Kind); write.Parameters.AddWithValue("$sid", row.Sid);
                write.Parameters.AddWithValue("$start", row.Start); write.Parameters.AddWithValue("$eid", row.Eid);
                write.ExecuteNonQuery();
            }
            using var old = db.CreateCommand(); old.CommandText = "DELETE FROM meta WHERE name='attributionVersion'"; old.ExecuteNonQuery();
        }
        await using (var migrated = new StatisticsService(path, TimeZoneInfo.Utc, timeProvider: clock))
        {
            var old = await migrated.QueryAsync(StatisticsRange.Today);
            Check(old.System.Metrics[StatisticMetric.Cpu].Peak == 20 && Snapshot(old) is null, "legacy rows preserve totals and do not invent attribution");
            clock.Now = start.AddSeconds(8); migrated.Accept(Frame(8, 90));
            var upgraded = await migrated.QueryAsync(StatisticsRange.Today);
            Check(Snapshot(upgraded)!.Sequence == 8 && Snapshot(upgraded)!.Contributors[0].Key == originalKey, "new peaks after migration bind same stable application IDs");
        }
    }
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
