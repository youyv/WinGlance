using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinGlance.Core;

namespace WinGlance.Statistics;

internal enum MigrationPoint { BeforeLogicalCommit, AfterLogicalCommit, AfterVacuum }

public sealed partial class StatisticsService
{
    private bool _repackPending;
    private DateTimeOffset _nextMaintenance;

    private void MigrateV2(SqliteTransaction tx)
    {
        Execute("""
            INSERT INTO sessions(id,started) SELECT id,started FROM old_sessions;
            INSERT INTO entities(app_id) SELECT id FROM old_applications ORDER BY id;
            """, tx);
        using (var read = Command("SELECT a.id,e.eid,a.json FROM old_applications a JOIN entities e ON a.id=e.app_id", tx))
        using (var rows = read.ExecuteReader())
        using (var write = Command("INSERT INTO applications VALUES($id,$json); INSERT INTO entity_last_seen VALUES($eid,$seen);", tx))
        {
            while (rows.Read())
            {
                string id = rows.GetString(0);
                var old = JsonSerializer.Deserialize(rows.GetString(2), StatisticsJsonContext.Default.ApplicationEntry) ?? throw new JsonException();
                if (id != old.AppId || id == SystemEntity) throw new InvalidDataException("Invalid legacy catalog identity.");
                var software = old.Software;
                if (software.IconPath is { } source && Path.IsPathFullyQualified(source) &&
                    !string.Equals(Path.GetDirectoryName(Path.GetFullPath(source)),
                        Path.Combine(Path.GetDirectoryName(_databasePath)!, "StatisticsIcons"), StringComparison.OrdinalIgnoreCase))
                {
                    try { software = software with { IconPath = _icons.Resolve(source, _startedUtc) ?? source }; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                if (software.IconPath is not { } icon || !File.Exists(icon))
                {
                    string legacyIcon = Path.Combine(Path.GetDirectoryName(_databasePath)!, "StatisticsIcons", id + ".png");
                    if (id.Length == 64 && id.All(char.IsAsciiHexDigit) && File.Exists(legacyIcon) && !StatisticsIcons.IsReparsePath(legacyIcon))
                        software = software with { IconPath = legacyIcon };
                }
                Parameter(write, "$id", id); Parameter(write, "$eid", rows.GetInt64(1));
                Parameter(write, "$json", JsonSerializer.Serialize(new(id, software, old.FirstSeenUtc), StatisticsJsonContext.Default.ApplicationMetadata));
                Parameter(write, "$seen", old.LastSeenUtc.UtcTicks);
                write.ExecuteNonQuery();
            }
        }
        string oldest = LocalDate(_startedUtc).AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // LEFT JOIN makes a dangling dictionary reference fail instead of silently dropping a fact.
        using var legacyFacts = Command("""
            SELECT b.day,b.kind,s.sid,b.start,e.eid,b.finish,b.json FROM old_buckets b
            LEFT JOIN sessions s ON s.id=b.session LEFT JOIN entities e ON e.app_id=b.entity
            WHERE b.day >= $oldest OR (b.kind=0 AND b.session=$current)
            """, tx);
        Parameter(legacyFacts, "$oldest", oldest); Parameter(legacyFacts, "$current", _sessionKey);
        var expected = new Dictionary<(long Sid, int Day, int Kind), IntegerTotals>();
        using (var reader = legacyFacts.ExecuteReader())
        using (var insert = Command("INSERT INTO bucket_rows VALUES($day,$kind,$sid,$start,$eid,$finish,$data)", tx))
        {
            while (reader.Read())
            {
                int day = DayNum(reader.GetString(0)), kind = reader.GetInt32(1);
                long sid = reader.GetInt64(2), start = reader.GetInt64(3), eid = reader.GetInt64(4), finish = reader.GetInt64(5);
                var data = BucketPayload.Decode(reader.GetString(6), start, finish, eid == 0);
                Account(expected, (sid, day, kind), data);
                Parameter(insert, "$day", day); Parameter(insert, "$kind", kind); Parameter(insert, "$sid", sid);
                Parameter(insert, "$start", start); Parameter(insert, "$eid", eid); Parameter(insert, "$finish", finish);
                Parameter(insert, "$data", BucketPayload.Encode(data, start, eid == 0));
                insert.ExecuteNonQuery();
            }
        }
        Execute("INSERT INTO session_days SELECT sid,day_num,MAX(kind=300) FROM bucket_rows GROUP BY sid,day_num", tx);
        var actual = new Dictionary<(long Sid, int Day, int Kind), IntegerTotals>();
        using (var query = Command("SELECT sid,day_num,kind,start,finish,data FROM bucket_rows", tx))
        using (var reader = query.ExecuteReader())
            while (reader.Read()) Account(actual, (reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2)),
                BucketPayload.Decode(reader.GetString(5), reader.GetInt64(3), reader.GetInt64(4)));
        if (expected.Count != actual.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out var sums) ||
            !sums.Values.SequenceEqual(pair.Value.Values))) throw new InvalidDataException("Legacy bucket integer conservation failed.");
        CopyCoverage(tx);
        Execute("DROP TABLE old_buckets; DROP TABLE old_coverage; DROP TABLE old_applications; DROP TABLE old_sessions;", tx);
        CheckReferences(tx);
        SetMeta("repackPending", "1", tx);
    }

    private sealed class IntegerTotals
    {
        // Row count, six ETW counters, then bytes, ticks and presence counts for each metric.
        internal Int128[] Values { get; } = new Int128[7 + StatisticMetrics.All.Length * 4];
    }

    private static void Account(Dictionary<(long, int, int), IntegerTotals> totals, (long, int, int) key, BucketData data)
    {
        if (!totals.TryGetValue(key, out var total)) totals.Add(key, total = new());
        var v = total.Values;
        v[0]++;
        if (data.System is { } system)
        {
            v[1] += system.UnattributedDownload; v[2] += system.UnattributedUpload;
            v[3] += system.UnattributedRead; v[4] += system.UnattributedWrite; v[5] += system.UnattributedEvents; v[6] += system.LostEvents;
        }
        foreach (var (metric, value) in data.Metrics)
        {
            int i = 7 + (int)metric * 4;
            if (value.Bytes is { } bytes) { v[i] += bytes; v[i + 1]++; }
            if (value.CpuTicks is { } cpu) { v[i + 2] += cpu; v[i + 3]++; }
        }
    }

    private void CopyCoverage(SqliteTransaction tx)
    {
        using var read = Command("SELECT entity,metric,finish FROM old_coverage ORDER BY entity,metric", tx);
        using var rows = read.ExecuteReader();
        using var write = Command("INSERT INTO coverage VALUES($entity,$finish,$vector)", tx);
        string? previous = null;
        var vector = new long?[StatisticMetrics.All.Length];
        while (rows.Read())
        {
            var entity = rows.GetString(0);
            if (previous != entity && previous is not null)
            { BindCoverage(write, previous, vector); write.ExecuteNonQuery(); Array.Clear(vector); }
            previous = entity;
            vector[rows.GetInt32(1)] = rows.GetInt64(2);
        }
        if (previous is not null) { BindCoverage(write, previous, vector); write.ExecuteNonQuery(); }
    }

    private void CheckReferences(SqliteTransaction? tx = null)
    {
        using var check = Command("PRAGMA foreign_key_check", tx);
        using var result = check.ExecuteReader();
        if (result.Read()) throw new InvalidDataException("Statistics database foreign key check failed.");
    }

    private void TryRepack()
    {
        if (!_repackPending) return;
        try
        {
            if (Scalar("PRAGMA auto_vacuum") != 2 || Scalar("PRAGMA freelist_count") != 0)
            {
                long size = checked(Scalar("PRAGMA page_size") * Scalar("PRAGMA page_count"));
                var volume = new DriveInfo(Path.GetPathRoot(_databasePath)!);
                if (volume.AvailableFreeSpace < 2 * size + 4 * 1024 * 1024) return;
                Execute("PRAGMA auto_vacuum=INCREMENTAL");
                Execute("VACUUM");
                _migrationCheckpoint?.Invoke(MigrationPoint.AfterVacuum);
            }
            using var check = Command("PRAGMA integrity_check");
            if (Scalar("PRAGMA auto_vacuum") != 2 || !Equals(check.ExecuteScalar(), "ok"))
                throw new InvalidDataException("Repacked statistics database failed integrity check.");
            CheckReferences();
            // VACUUM commits the smaller image to WAL first. A checkpoint truncates the main
            // file; an external reader can postpone this part of physical reclamation.
            if (Scalar("PRAGMA wal_checkpoint(TRUNCATE)") != 0) return;
            Execute("DELETE FROM meta WHERE name='repackPending'");
            _repackPending = false;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 13) { /* Retry when readers or space permit. */ }
        catch (IOException) { /* Headroom could not be confirmed; keep the logical upgrade. */ }
    }

    private void IdleMaintenance(DateTimeOffset now)
    {
        if (now < _nextMaintenance) return;
        _nextMaintenance = now.AddHours(1);
        TryRepack();
        long free = Scalar("PRAGMA freelist_count");
        if (free * Scalar("PRAGMA page_size") > 8L * 1024 * 1024 && free > Scalar("PRAGMA page_count") * .15)
            Execute("PRAGMA incremental_vacuum(128)");
    }
}
