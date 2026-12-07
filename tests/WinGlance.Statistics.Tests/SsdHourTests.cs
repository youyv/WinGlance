using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinGlance.Statistics;

internal static class SsdHourTests
{
    internal static async Task Run(string path)
    {
        foreach (int count in new[] { 100, 250 })
        {
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "hour-" + count)).FullName;
            using var child = Child("--ssd-hour", directory, count.ToString());
            string output = await child.StandardOutput.ReadToEndAsync();
            await child.WaitForExitAsync();
            Console.Write(output);
            if (child.ExitCode != 0) throw new Exception($"WAL child exited {child.ExitCode}");
        }
    }

    internal static Process Child(params string[] args)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    internal static async Task Measure(string directory, int count)
    {
        string path = Path.Combine(directory, "hour-" + Guid.NewGuid().ToString("N") + ".db");
        var fixture = new HourFixture(count);
        var clock = new HourClock();
        await using var store = new StatisticsService(path, TimeZoneInfo.Utc, HourFixture.Session, clock);
        Check(store.Accept(fixture.Frame(0)), "warmup admission");
        await store.FlushAsync();
        await store.OnWriterAsync(db =>
        {
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA wal_autocheckpoint=0"; command.ExecuteNonQuery();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using var row = command.ExecuteReader();
            Check(row.Read() && row.GetInt64(0) == 0 && row.GetInt64(1) == 0, "clean WAL baseline");
            return true;
        });
        long apps = store.ApplicationWrites, reads = store.PriorPayloadReads, inserts = store.InsertedBuckets;
        long tx = store.WriteTransactions, coverage = store.CoverageWrites;
        ulong io = WalCycle.WriteTransfer();
        for (int second = 1; second <= 3600; second++)
        {
            clock.Now = HourFixture.Origin.AddSeconds(second);
            Check(store.Accept(fixture.Frame(second)), "hour frame admission");
            if (second % 300 == 0)
            {
                long before = store.CoverageWrites;
                await store.FlushAsync();
                Check(store.CoverageWrites - before == count, "one coverage write per entity per batch");
            }
            else if (second % 40 == 0) await store.OnWriterAsync(_ => true);
        }
        var wal = WalCycle.Read(path + "-wal");
        ulong transfer = WalCycle.WriteTransfer() - io;
        long atIdle = store.WriteTransactions;
        await store.FlushAsync();
        var idle = WalCycle.Read(path + "-wal");
        long[] sql = await store.OnWriterAsync(db =>
        {
            long Scalar(string sql)
            {
                using var command = db.CreateCommand(); command.CommandText = sql;
                return (long)command.ExecuteScalar()!;
            }
            return new[] { Scalar("PRAGMA page_count"), Scalar("PRAGMA freelist_count"),
                Scalar("SELECT count(*) FROM buckets WHERE kind=300 AND entity<>'@system'"),
                Scalar("SELECT count(*) FROM buckets WHERE kind=60 AND entity='@system'"),
                Scalar("SELECT sum(length(cast(data AS blob))) FROM bucket_rows"), Scalar("PRAGMA auto_vacuum") };
        });
        var report = new { Applications = count, Wal = wal, ProcessWriteBytes = transfer, PageCount = sql[0], FreelistCount = sql[1],
            AppTrendRows = sql[2], SystemTrendRows = sql[3], PayloadBytes = sql[4], AutoVacuum = sql[5],
            ApplicationWrites = store.ApplicationWrites - apps, Inserts = store.InsertedBuckets - inserts,
            PriorPayloadReads = store.PriorPayloadReads - reads, CoverageWrites = store.CoverageWrites - coverage,
            Transactions = atIdle - tx, IdleTransactions = store.WriteTransactions - atIdle, IdleFrames = idle.Frames - wal.Frames,
            IconCopies = store.IconCopies };
        string json = JsonSerializer.Serialize(report);
        Console.WriteLine(json);
        await File.WriteAllTextAsync(Path.Combine(directory, "wal-hour.json"), json);
        Check(sql[2] == count * 12 && sql[3] == 60 && sql[5] == 2, "exact trend counts and incremental format");
        Check(report.Inserts == count * 12 + 60 + count + 1 && report.PriorPayloadReads == (count + 1) * 11,
            "only previously committed daily keys may read old payloads");
        Check(report.ApplicationWrites == 0 && report.CoverageWrites == count * 12 && report.Transactions == 12,
            "steady catalog, vector and commit counts");
        Check(report.IdleTransactions == 0 && report.IdleFrames == 0 && idle == wal, "idle empty flush");
        Check(wal.PageSize == 4096 && wal.Commits == 12 && transfer >= (ulong)wal.Bytes, "single WAL cycle and process I/O cross-check");
        int reference = count switch { 100 => 586, 250 => 1000, _ => throw new ArgumentOutOfRangeException(nameof(count)) };
        Check(wal.Frames <= reference * 110 / 100 && wal.Frames <= 1018 && wal.Bytes <= 4 * 1024 * 1024, "hourly WAL budget");
        VerifyTail(path + "-wal", wal);
    }

    private static void VerifyTail(string path, WalCycle expected)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[source.Length];
        source.ReadExactly(bytes);
        int length = checked((int)expected.Bytes);
        using var partial = new MemoryStream(bytes, 0, length - 1);
        Check(WalCycle.Read(partial).Commits == expected.Commits - 1, "torn commit frame");
        bytes[length - 1] ^= 1;
        using var corrupt = new MemoryStream(bytes);
        Check(WalCycle.Read(corrupt).Commits == expected.Commits - 1, "corrupt rolling checksum");
        bytes[16] ^= 1;
        try { WalCycle.Read(new MemoryStream(bytes)); throw new Exception("Accepted a damaged WAL header"); }
        catch (InvalidDataException) { }
    }

    internal static void Check(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }
}
