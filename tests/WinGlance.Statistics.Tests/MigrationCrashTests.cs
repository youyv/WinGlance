using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinGlance.Core;
using WinGlance.Statistics;
using static SsdHourTests;

internal static class MigrationCrashTests
{
    private static readonly DateTimeOffset Now = HourFixture.Origin;
    private static readonly Guid Current = HourFixture.Session;
    private const string Previous = "8ef0060c503647c7a847e50fd7e9629f";
    private static string Id(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(@"FILE:C:\FIXTURE\" + name + ".EXE")));

    internal static async Task CrashChild(string path, MigrationPoint point)
    {
        await using var service = new StatisticsService(path, TimeZoneInfo.Utc, Current, new TestClock(Now), 300, reached =>
        {
            if (reached != point) return;
            Console.WriteLine(reached); Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        await service.Ready;
        throw new Exception("Migration missed requested crash point");
    }

    internal static async Task Run(string path)
    {
        foreach (var point in Enum.GetValues<MigrationPoint>())
        {
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, point.ToString())).FullName;
            string dbPath = Path.Combine(directory, "v2.db");
            Seed(dbPath);
            long before = new FileInfo(dbPath).Length;
            using (var child = Child("--ssd-migrate", dbPath, point.ToString()))
            {
                try
                {
                    string? reached = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
                    SsdHourTests.Check(reached == point.ToString(), "child stopped at requested migration stage: " + reached);
                }
                finally
                {
                    if (!child.HasExited) child.Kill();
                    await child.WaitForExitAsync();
                }
            }
            using (var db = Open(dbPath))
            {
                bool v2 = point == MigrationPoint.BeforeLogicalCommit;
                SsdHourTests.Check(Long(db, "PRAGMA user_version") == (v2 ? 0 : 3), "crash version");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM sqlite_schema WHERE name='buckets' AND type='table'") == (v2 ? 1 : 0), "atomic view switch");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM meta WHERE name='repackPending' AND value='1'") == (v2 ? 0 : 1), "crash repack flag");
                SsdHourTests.Check(Long(db, "PRAGMA auto_vacuum") == (point == MigrationPoint.AfterVacuum ? 2 : 0), "crash physical format");
                if (v2) SsdHourTests.Check(Long(db, "SELECT count(*) FROM buckets") == 7, "rolled back legacy rows");
            }
            var clock = new TestClock(Now);
            await using var store = new StatisticsService(dbPath, TimeZoneInfo.Utc, Current, clock);
            await store.Ready;
            var detail = await store.QueryApplicationAsync(StatisticsRange.CurrentSession, Id("CURRENT"));
            SsdHourTests.Check(detail.Application?.Metrics[StatisticMetric.Download].Bytes == 302, "old current-session day and current day exact bytes");
            SsdHourTests.Check(detail.Application!.Metrics[StatisticMetric.Cpu].CpuTicks == 604 && detail.Application.LastSeenUtc == Now.AddSeconds(-3),
                "migration exact ticks and last seen");
            var snapshot = await store.QueryAsync(StatisticsRange.CurrentSession);
            SsdHourTests.Check(snapshot.StartUtc == Now.AddDays(-12) && snapshot.LastResetUtc == Now.AddMinutes(-1), "session start and reset date");
            using (var db = Open(dbPath))
            {
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM buckets WHERE entity='@system' AND kind=60") == 1, "standard SQL system trend");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM buckets WHERE entity<>'@system' AND kind=3600") == 1, "standard SQL app trend");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM buckets WHERE kind=0") == 3, "retained daily keys");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM applications") == 3, "defer bucketless catalog pruning");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM applications WHERE id='@system'") == 0, "system dictionary only");
                SsdHourTests.Check(Long(db, "SELECT count(*) FROM meta WHERE name='repackPending'") == 0, "repack complete");
                SsdHourTests.Check(Long(db, "PRAGMA auto_vacuum") == 2 && Long(db, "SELECT count(*) FROM pragma_foreign_key_check") == 0, "verified format");
                SsdHourTests.Check(Long(db, "SELECT sequence FROM sequences") == 41 &&
                    Long(db, "SELECT cast(value AS integer) FROM meta WHERE name='resetCutoff'") == Now.AddMinutes(-1).UtcTicks, "sequence and reset cutoff");
                SsdHourTests.Check(Long(db, "SELECT max(finish) FROM coverage") == Now.UtcTicks, "converted coverage");
            }
            string icons = Path.Combine(directory, "StatisticsIcons");
            SsdHourTests.Check(!File.Exists(Path.Combine(icons, new string('F', 64) + ".png")), "post-commit old orphan GC");
            await store.ResetAsync(StatisticsRange.CurrentSession);
            SsdHourTests.Check(!File.Exists(Path.Combine(icons, Id("CURRENT") + ".png")) && File.Exists(Path.Combine(icons, Id("SHARED") + ".png")), "independent surviving unknown-source icons");
            var other = (await store.QueryAsync(StatisticsRange.Today)).Applications.Single();
            SsdHourTests.Check(other.AppId == Id("SHARED") && other.Metrics[StatisticMetric.Download].Bytes == 50, "other session retained after reset");
            SsdHourTests.Check(new FileInfo(dbPath).Length < before, "physical space reclaimed");
        }
    }

    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open(); return db;
    }
    private static long Long(SqliteConnection db, string sql)
    { using var command = db.CreateCommand(); command.CommandText = sql; return (long)command.ExecuteScalar()!; }

    private static void Seed(string path)
    {
        using var db = Open(path);
        using var write = db.CreateCommand();
        void Exec(string sql, params (string Name, object Value)[] args)
        {
            write.Parameters.Clear(); write.CommandText = sql;
            foreach (var (name, value) in args) write.Parameters.AddWithValue("$" + name, value);
            write.ExecuteNonQuery();
        }
        Exec("""
            CREATE TABLE meta(name TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE sequences(collector TEXT PRIMARY KEY,sequence INTEGER);
            CREATE TABLE applications(id TEXT PRIMARY KEY,json TEXT);
            CREATE TABLE sessions(id TEXT PRIMARY KEY,started INTEGER);
            CREATE TABLE coverage(entity TEXT,metric INTEGER,finish INTEGER,PRIMARY KEY(entity,metric));
            CREATE TABLE buckets(session TEXT,day TEXT,kind INTEGER,start INTEGER,finish INTEGER,entity TEXT,json TEXT,
                PRIMARY KEY(session,day,kind,start,entity));
            """);
        Exec("INSERT INTO sessions VALUES($id,$start),($other,$start)", ("id", Current.ToString("N")), ("other", Previous), ("start", Now.AddDays(-12).UtcTicks));
        Exec("INSERT INTO sequences VALUES($id,41)", ("id", HourFixture.Run.ToString("N")));
        Exec("INSERT INTO meta VALUES('lastReset',$ticks),('resetCutoff',$ticks)", ("ticks", Now.AddMinutes(-1).UtcTicks.ToString(CultureInfo.InvariantCulture)));
        string icons = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "StatisticsIcons")).FullName;
        foreach (string name in new[] { "CURRENT", "SHARED", "BUCKETLESS" })
        {
            string id = Id(name), icon = Path.Combine(icons, id + ".png");
            File.WriteAllBytes(icon, [1, 2, 3]);
            var app = new ApplicationEntry(id, new(id, name, name + ".exe", @"C:\Fixture\" + name + ".exe", null, SoftwareCategory.Application, "fixture", icon), Now.AddDays(-12), Now.AddSeconds(-3));
            Exec("INSERT INTO applications VALUES($id,$json)", ("id", id), ("json", JsonSerializer.Serialize(app, StatisticsJsonContext.Default.ApplicationEntry)));
        }
        File.WriteAllBytes(Path.Combine(icons, new string('F', 64) + ".png"), [1,2,3]);
        Exec("INSERT INTO coverage VALUES($id,0,$ticks),($id,5,$other)", ("id", Id("CURRENT")), ("ticks", Now.UtcTicks), ("other", Now.AddSeconds(-1).UtcTicks));
        void Fact(string session, string entity, int day, int kind, long bytes, bool pad = false)
        {
            var at = Now.AddDays(day);
            var data = new BucketData { ObservedSeconds = 1 };
            data.Metric(StatisticMetric.Download).AddRaw(bytes, null);
            data.Metric(StatisticMetric.Cpu).AddRaw(null, 2 * bytes);
            var legacy = new LegacyBucketData { ObservedSeconds = data.ObservedSeconds, Metrics = data.Metrics };
            string json = JsonSerializer.Serialize(legacy, StatisticsJsonContext.Default.LegacyBucketData) + (pad ? new string(' ', 1048576) : "");
            Exec("INSERT INTO buckets VALUES($s,$day,$kind,$start,$finish,$id,$json)",
                ("s", session), ("day", at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("kind", kind),
                ("start", at.UtcTicks), ("finish", at.AddSeconds(1).UtcTicks), ("id", entity), ("json", json));
        }
        Fact(Current.ToString("N"), Id("CURRENT"), -10, 0, 201);
        Fact(Current.ToString("N"), Id("CURRENT"), 0, 0, 101);
        Fact(Current.ToString("N"), Id("CURRENT"), -10, 300, 201, true);
        Fact(Previous, Id("SHARED"), -10, 0, 1);
        Fact(Previous, Id("SHARED"), 0, 0, 50);
        Fact(Previous, Id("SHARED"), -2, 3600, 50);
        Fact(Previous, "@system", 0, 60, 20);
    }
}
