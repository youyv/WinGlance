using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinGlance.Core;

namespace WinGlance.Statistics;

public sealed partial class StatisticsService
{
    private readonly Dictionary<string, long> _entityIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sessionIds = new(StringComparer.Ordinal);
    private long _sessionSid;
    private static readonly int EpochDay = DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;
    private static int DayNum(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture).DayNumber - EpochDay;
    private static int DayNum(DateTime day) => DateOnly.FromDateTime(day).DayNumber - EpochDay;
    private static string DayText(int number) => DateOnly.FromDayNumber(checked(number + EpochDay)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS meta(name TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS sequences(collector TEXT PRIMARY KEY, sequence INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS applications(id TEXT PRIMARY KEY, json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS entities(eid INTEGER PRIMARY KEY, app_id TEXT NOT NULL UNIQUE);
        INSERT OR IGNORE INTO entities(eid,app_id) VALUES(0,'@system');
        CREATE TABLE IF NOT EXISTS sessions(sid INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, started INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS session_days(sid INTEGER NOT NULL REFERENCES sessions,day_num INTEGER NOT NULL,
            has_300 INTEGER NOT NULL, PRIMARY KEY(sid,day_num)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS bucket_rows(day_num INTEGER NOT NULL,kind INTEGER NOT NULL,
            sid INTEGER NOT NULL REFERENCES sessions,start INTEGER NOT NULL,eid INTEGER NOT NULL REFERENCES entities,
            finish INTEGER NOT NULL,data TEXT NOT NULL,PRIMARY KEY(day_num,kind,sid,start,eid)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS bucket_rows_entity ON bucket_rows(eid,day_num);
        CREATE TABLE IF NOT EXISTS coverage(entity TEXT PRIMARY KEY,finish INTEGER NOT NULL,vector TEXT NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS last_seen_cohort(singleton INTEGER PRIMARY KEY CHECK(singleton=1),ticks INTEGER NOT NULL,eids TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS entity_last_seen(eid INTEGER PRIMARY KEY REFERENCES entities ON DELETE CASCADE,
            ticks INTEGER NOT NULL) WITHOUT ROWID;
        CREATE VIEW IF NOT EXISTS buckets(session,day,kind,start,finish,entity,json) AS
            SELECT s.id,date(b.day_num*86400,'unixepoch'),b.kind,b.start,b.finish,e.app_id,b.data
            FROM bucket_rows b JOIN sessions s USING(sid) JOIN entities e USING(eid);
        """;

    private void InitializeSchema()
    {
        using var tx = _connection!.BeginTransaction(deferred: false);
        using var version = Command("PRAGMA user_version", tx);
        long current = (long)version.ExecuteScalar()!;
        bool legacy = Scalar("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='buckets'", tx) != 0;
        bool empty = Scalar("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%'", tx) == 0;
        if (!(current == 3 && !legacy || (current is 0 or 2) && legacy || current == 0 && empty))
            throw new InvalidDataException($"Unsupported statistics database version {current}.");
        if (empty) Execute("PRAGMA auto_vacuum=INCREMENTAL", tx);
        if (legacy)
            Execute("""
                ALTER TABLE buckets RENAME TO old_buckets;
                ALTER TABLE sessions RENAME TO old_sessions;
                ALTER TABLE coverage RENAME TO old_coverage;
                ALTER TABLE applications RENAME TO old_applications;
                """, tx);
        Execute(Schema, tx);
        if (legacy) MigrateV2(tx);
        if (current != 3) Execute("PRAGMA user_version=3", tx);
        if (legacy) _migrationCheckpoint?.Invoke(MigrationPoint.BeforeLogicalCommit);
        tx.Commit();
        if (legacy) _migrationCheckpoint?.Invoke(MigrationPoint.AfterLogicalCommit);
        _repackPending = Scalar("SELECT count(*) FROM meta WHERE name='repackPending' AND value='1'") != 0 ||
            Scalar("PRAGMA auto_vacuum") != 2;
        TryRepack();
    }

    private void LoadDictionaries()
    {
        using (var entities = Command("SELECT app_id,eid FROM entities"))
        using (var reader = entities.ExecuteReader())
            while (reader.Read()) _entityIds.Add(reader.GetString(0), reader.GetInt64(1));
        using (var sessions = Command("SELECT id,sid FROM sessions"))
        using (var reader = sessions.ExecuteReader())
            while (reader.Read()) _sessionIds.Add(reader.GetString(0), reader.GetInt64(1));
        _sessionSid = _sessionIds[_sessionKey];
    }

    private void WriteCoverage(SqliteTransaction tx)
    {
        if (_dirtyCoverage.Count == 0) return;
        using var write = Command("""
            INSERT INTO coverage(entity,finish,vector) VALUES($entity,$finish,$vector)
            ON CONFLICT(entity) DO UPDATE SET finish=excluded.finish,vector=excluded.vector
            """, tx);
        foreach (string id in _dirtyCoverage)
        {
            long?[] vector = StatisticMetrics.All.Select(metric =>
                _coverageEnds.TryGetValue((id, metric), out long ticks) ? (long?)ticks : null).ToArray();
            BindCoverage(write, id, vector);
            write.ExecuteNonQuery();
            CoverageWrites++;
        }
    }

    private static void BindCoverage(SqliteCommand write, string entity, long?[] vector)
    {
        long max = vector.Max() ?? throw new InvalidDataException("Empty coverage vector.");
        Parameter(write, "$entity", entity);
        Parameter(write, "$finish", max);
        Parameter(write, "$vector", JsonSerializer.Serialize(vector.Select(ticks => ticks - max).ToArray()));
    }

    private void LoadCoverage()
    {
        using var command = Command("SELECT entity,finish,vector FROM coverage");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            long?[] deltas = JsonSerializer.Deserialize<long?[]>(reader.GetString(2))!;
            for (int i = 0; i < deltas.Length; i++)
                if (deltas[i] is { } delta)
                    _coverageEnds[(reader.GetString(0), (StatisticMetric)i)] = checked(reader.GetInt64(1) + delta);
        }
    }
}
