using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinGlance.Core;

namespace WinGlance.Statistics;

public sealed partial class StatisticsService
{
    private DateTimeOffset _nextCatalogCleanup = DateTimeOffset.MinValue;
    private bool _catalogNeedsCleanup, _retryIconCleanup;
    private long? _compactedCutoff;
    private DateTime? _compactedDay;
    internal int CompactionCount { get; private set; }
    private void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = _databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString());
        _connection.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA journal_size_limit=4194304;");
        InitializeSchema();
        using (var command = Command("INSERT OR IGNORE INTO sessions(id,started) VALUES($id,$started)"))
        { command.Parameters.AddWithValue("$id", _sessionId.ToString("N")); command.Parameters.AddWithValue("$started", _startedUtc.UtcTicks); command.ExecuteNonQuery(); }
        using (var command = Command("SELECT collector,sequence FROM sequences"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) if (Guid.TryParse(reader.GetString(0), out var id)) _sequences[id] = reader.GetInt64(1);
        using (var command = Command("SELECT json FROM applications"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) if (JsonSerializer.Deserialize(reader.GetString(0), StatisticsJsonContext.Default.ApplicationEntry) is { } item) _applications[item.AppId] = item;
        LoadDictionaries();
        LoadCoverage();
        LoadLastSeen();
        _lastRecorded = ReadDate("lastRecorded"); _lastSaved = ReadDate("lastSaved"); _lastReset = ReadDate("lastReset");
        _resetCutoff = ReadDate("resetCutoff") ?? DateTimeOffset.MinValue;
        // A crash or a sharing violation can leave an icon after its catalog row was removed.
        CleanupOrphanIcons();
    }

    private void Flush(string reason, long diagnosticId = 0)
    {
        if (_connection is null) return;
        long started = DiagnosticTrace.Start();
        if (started != 0)
        {
            if (diagnosticId == 0) diagnosticId = Interlocked.Increment(ref _nextDiagnosticId);
            DiagnosticTrace.Log.Flush("start", reason, diagnosticId, 0);
        }
        try
        {
            FlushCore(reason, diagnosticId, started);
            if (started != 0) DiagnosticTrace.Log.Flush("finished", reason, diagnosticId,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch
        {
            if (started != 0) DiagnosticTrace.Log.Flush("failed", reason, diagnosticId,
                System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
    }

    private void FlushCore(string reason, long diagnosticId, long phaseStarted)
    {
        var saved = _clock.GetUtcNow();
        long compactCutoff = saved.AddHours(-24).UtcTicks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour;
        var compactDay = LocalDate(saved);
        bool compact = _compactedCutoff is null || compactCutoff > _compactedCutoff || _compactedDay != compactDay;
        bool cleanCatalog = _receivedLiveFrame && (_catalogNeedsCleanup || saved >= _nextCatalogCleanup);
        if (_pending.Count == 0 && _changedApplications.Count == 0 && _dirtySequences.Count == 0 &&
            _dirtyCoverage.Count == 0 && !_cohortDirty && !compact && !cleanCatalog)
        {
            if (_retryIconCleanup) CleanupOrphanIcons();
            IdleMaintenance(saved);
            return;
        }
        using var transaction = _connection!.BeginTransaction();
        WriteTransactions++;
        List<string> removed;
        List<StoredBucket> committed;
        try
        {
            FlushPhase("transaction", reason, diagnosticId, ref phaseStarted);
            using var facts = new FactWriter(this, transaction);
            // Publish cached totals only after commit, so a rollback can retry the same pending deltas.
            committed = new List<StoredBucket>(Math.Min(_pending.Count, StoredReadCacheLimit));
            foreach (var item in _pending.Values)
            {
                var merged = facts.Write(item);
                if (committed.Count < StoredReadCacheLimit) committed.Add(merged);
            }
            FlushPhase("buckets", reason, diagnosticId, ref phaseStarted);
            using (var command = Command("INSERT INTO applications(id,json) VALUES($id,$json) ON CONFLICT(id) DO UPDATE SET json=excluded.json", transaction))
            {
                var idParameter = command.Parameters.Add("$id", SqliteType.Text);
                var jsonParameter = command.Parameters.Add("$json", SqliteType.Text);
                command.Prepare();
                foreach (var id in _changedApplications)
                {
                    facts.Entity(id);
                    var entry = _applications[id];
                    var metadata = new ApplicationMetadata(id, entry.Software, entry.FirstSeenUtc);
                    idParameter.Value = id; jsonParameter.Value = JsonSerializer.Serialize(metadata, StatisticsJsonContext.Default.ApplicationMetadata);
                    ApplicationWrites++;
                    command.ExecuteNonQuery();
                }
            }
            WriteSequences(transaction);
            WriteCoverage(transaction);
            WriteLastSeen(transaction, facts);
            SetMeta("lastRecorded", _lastRecorded?.UtcTicks.ToString(CultureInfo.InvariantCulture) ?? "", transaction);
            SetMeta("lastSaved", saved.UtcTicks.ToString(CultureInfo.InvariantCulture), transaction);
            FlushPhase("metadata", reason, diagnosticId, ref phaseStarted);
            if (compact)
            {
                Compact(transaction, facts, saved);
                SetMeta("compactedCutoff", compactCutoff.ToString(CultureInfo.InvariantCulture), transaction);
                SetMeta("compactedDay", DayNum(compactDay).ToString(CultureInfo.InvariantCulture), transaction);
            }
            FlushPhase("compact", reason, diagnosticId, ref phaseStarted);
            removed = cleanCatalog ? PruneCatalog(transaction) : [];
            FlushPhase("catalog", reason, diagnosticId, ref phaseStarted);
            transaction.Commit();
            facts.Committed();
        }
        catch (SqliteException) { transaction.Rollback(); throw; }
        _cohortDirty = false; _departed.Clear(); _dirtySequences.Clear(); Volatile.Write(ref _dirtySince, long.MinValue);
        // Watermarks become visible only after commit; failed transactions retry cleanup.
        if (compact) { _compactedCutoff = compactCutoff; _compactedDay = compactDay; CompactionCount++; }
        FlushPhase("commit", reason, diagnosticId, ref phaseStarted);
        _pending.Clear(); _changedApplications.Clear(); _dirtyCoverage.Clear(); _lastSaved = saved; _storageWarning = null;
        _storedReadCache.Clear(); _queryCache.Clear();
        long cutoff = saved.AddHours(-24).UtcTicks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour;
        string oldest = LocalDate(saved).AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var item in committed)
            if (!(item.Key.Kind == 300 && item.End <= cutoff) &&
                !(string.CompareOrdinal(item.Key.Day, oldest) < 0 && (item.Key.Kind > 0 || item.Key.Session != _sessionKey)))
                _storedReadCache[item.Key] = item;
        if (cleanCatalog) CompleteCatalogCleanup(removed, saved);
        else if (_retryIconCleanup) CleanupOrphanIcons();
        FlushPhase("cache", reason, diagnosticId, ref phaseStarted);
        if (_queuedSamples == 0) IdleMaintenance(saved);
    }

    private static void FlushPhase(string phase, string reason, long id, ref long started)
    {
        if (started == 0) return;
        long finished = System.Diagnostics.Stopwatch.GetTimestamp();
        DiagnosticTrace.Log.Flush(phase, reason, id,
            System.Diagnostics.Stopwatch.GetElapsedTime(started, finished).TotalMilliseconds);
        started = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private void Compact(SqliteTransaction tx, FactWriter facts, DateTimeOffset now)
    {
        long hour = TimeSpan.TicksPerHour;
        long cutoff = now.AddHours(-24).UtcTicks / hour * hour;
        int latest = DayNum(LocalDate(new(cutoff, TimeSpan.Zero)));
        var partitions = new List<(long Sid, int Day)>();
        using (var command = Command("SELECT sid,day_num FROM session_days WHERE has_300=1 AND day_num<=$day", tx))
        {
            Parameter(command, "$day", latest);
            using var reader = command.ExecuteReader();
            while (reader.Read()) partitions.Add((reader.GetInt64(0), reader.GetInt32(1)));
        }
        foreach (var (sid, day) in partitions)
        {
            var hours = new Dictionary<BucketKey, BucketData>();
            using (var command = Command(FactSelect + " WHERE b.day_num=$day AND b.kind=300 AND b.sid=$sid AND b.finish<=$cutoff", tx))
            {
                Parameter(command, "$sid", sid); Parameter(command, "$day", day); Parameter(command, "$cutoff", cutoff);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var item = ReadBucket(reader);
                    var key = item.Key with { Kind = 3600, Start = item.Key.Start / hour * hour };
                    if (!hours.TryGetValue(key, out var data)) hours[key] = data = new();
                    data.Merge(item.Data);
                }
            }
            foreach (var (key, data) in hours) facts.Write(new(key, key.Start + hour, data));
            using var remove = Command("""
                DELETE FROM bucket_rows WHERE day_num=$day AND kind=300 AND sid=$sid AND finish<=$cutoff;
                UPDATE session_days SET has_300=0 WHERE sid=$sid AND day_num=$day AND NOT EXISTS
                  (SELECT 1 FROM bucket_rows WHERE day_num=$day AND kind=300 AND sid=$sid);
                """, tx);
            Parameter(remove, "$day", day); Parameter(remove, "$sid", sid); Parameter(remove, "$cutoff", cutoff);
            remove.ExecuteNonQuery();
        }
        using var purge = Command("""
            DELETE FROM bucket_rows WHERE day_num<$oldest AND (kind>0 OR sid<>$sid);
            DELETE FROM session_days WHERE day_num<$oldest AND NOT EXISTS
                (SELECT 1 FROM bucket_rows WHERE bucket_rows.day_num=session_days.day_num AND kind=0 AND bucket_rows.sid=session_days.sid);
            """, tx);
        Parameter(purge, "$oldest", DayNum(LocalDate(now).AddDays(-6))); Parameter(purge, "$sid", _sessionSid);
        purge.ExecuteNonQuery();
    }

    private List<string> PruneCatalog(SqliteTransaction transaction)
    {
        var removed = new List<string>();
        using (var command = Command("SELECT a.id FROM applications a JOIN entities e ON e.app_id=a.id WHERE NOT EXISTS(SELECT 1 FROM bucket_rows b WHERE b.eid=e.eid)", transaction))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) if (!_running.Contains(reader.GetString(0))) removed.Add(reader.GetString(0));
        using var delete = Command("DELETE FROM applications WHERE id=$id; DELETE FROM coverage WHERE entity=$id; DELETE FROM entities WHERE app_id=$id", transaction);
        var idParameter = delete.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in removed) { idParameter.Value = id; delete.ExecuteNonQuery(); }
        if (removed.Count > 0)
        {
            // INTEGER PRIMARY KEY values can be reused. Remove retired eids from the
            // durable cohort before any subsequent writer can allocate them again.
            Execute("""
                UPDATE last_seen_cohort SET eids=(SELECT json_group_array(value) FROM
                    (SELECT j.value FROM json_each(last_seen_cohort.eids) j JOIN entities e ON e.eid=j.value ORDER BY j.value))
                """, transaction);
        }
        return removed;
    }

    private void CompleteCatalogCleanup(IEnumerable<string> removed, DateTimeOffset now)
    {
        foreach (var id in removed)
        {
            _applications.Remove(id); _entityIds.Remove(id); _cohort.Remove(id); _departed.Remove(id);
            _changedApplications.Remove(id);
            foreach (var metric in StatisticMetrics.All) _coverageEnds.Remove((id, metric));
            _dirtyCoverage.Remove(id);
        }
        _catalogNeedsCleanup = false;
        _nextCatalogCleanup = now.AddDays(1);
        CleanupOrphanIcons();
    }

    private void CleanupOrphanIcons()
    {
        _retryIconCleanup = false;
        var directory = Path.Combine(Path.GetDirectoryName(_databasePath)!, "StatisticsIcons");
        try
        {
            if (!Directory.Exists(directory) || StatisticsIcons.IsReparsePath(directory)) return;
            // This cache owns only its SHA-256-named PNGs; never traverse a junction or another directory.
            var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _applications.Values)
                if (entry.Software.IconPath is { } icon) retained.Add(Path.GetFullPath(icon));
            foreach (var icon in Directory.EnumerateFiles(directory, "*.png", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileNameWithoutExtension(icon);
                if (name.Length != 64 || !name.All(char.IsAsciiHexDigit) || retained.Contains(Path.GetFullPath(icon))) continue;
                try
                {
                    if ((File.GetAttributes(icon) & FileAttributes.ReparsePoint) == 0)
                    { File.Delete(icon); _icons.ForgetDestination(icon); }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _retryIconCleanup = true; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { _retryIconCleanup = true; }
    }

    private readonly record struct QueryContext(StatisticsRange Range, DateTimeOffset Now, CancellationToken Token);

    private QueryContext CreateQueryContext(StatisticsRange range, CancellationToken token = default)
    {
        ValidateRange(range);
        token.ThrowIfCancellationRequested();
        return new(range, _clock.GetUtcNow(), token);
    }

    private StatisticsSnapshot Query(StatisticsRange range) => Query(CreateQueryContext(range));

    private StatisticsSnapshot Query(QueryContext context, bool useCache = true, bool includeTrend = true)
    {
        var (range, now, token) = context;
        token.ThrowIfCancellationRequested();
        if (useCache && _queryCache.TryGetValue(range, out var cached) && LocalDate(cached.EndUtc) == LocalDate(now) &&
            string.Equals(cached.Warning, Warning, StringComparison.Ordinal)) return cached;
        var totals = ReadRange(context, true, null).GroupBy(item => item.Key.Entity)
            .ToDictionary(group => group.Key, group => Merge(group.Select(item => item.Data)));
        var system = totals.GetValueOrDefault(SystemEntity) ?? new();
        var apps = new List<ApplicationStatistics>();
        foreach (var (id, total) in totals)
        {
            token.ThrowIfCancellationRequested();
            if (id == SystemEntity || !_applications.TryGetValue(id, out var entry)) continue;
            apps.Add(new(id, entry.Software, total.ObservedSeconds, _running.Contains(id), entry.LastSeenUtc, total.SnapshotMetrics()));
        }
        var start = RangeStart(range, now);
        var quality = system.System ?? new();
        var result = new StatisticsSnapshot(range, start, now, _sessionId, new(system.ObservedSeconds, system.SnapshotMetrics()),
            apps.OrderByDescending(app => app.ObservedSeconds).ThenBy(app => app.Software.DisplayName).ToArray(),
            includeTrend ? ReadTrend(context, SystemEntity) : [], _lastRecorded, _lastReset, Warning, _lastSaved,
            !quality.MemoryCapacityUnknown && quality.MemoryCapacityMin == quality.MemoryCapacityMax ? quality.MemoryCapacityMin : null,
            !quality.GpuCapacityUnknown && quality.GpuCapacityMin == quality.GpuCapacityMax ? quality.GpuCapacityMin : null,
            string.Join(" / ", quality.NetworkScopes.Order(StringComparer.Ordinal)), quality.Quality());
        if (useCache) _queryCache[range] = result;
        return result;
    }

    private IReadOnlyList<StatisticsTrendPoint> ReadTrend(QueryContext context, string entity) =>
        ReadRange(context, false, entity).GroupBy(item => TrendWindow(item, entity, context.Now))
            .OrderBy(group => group.Key.Start).Select(group =>
            {
                var total = Merge(group.Select(item => item.Data));
                return new StatisticsTrendPoint(new(group.Key.Start, TimeSpan.Zero), new(group.Key.End, TimeSpan.Zero),
                    total.ObservedSeconds, total.SnapshotMetrics());
            }).ToArray();

    private static (long Start, long End) TrendWindow(StoredBucket item, string entity, DateTimeOffset now)
    {
        long hour = TimeSpan.TicksPerHour;
        long cutoff = now.AddHours(-24).UtcTicks / hour * hour;
        if (entity != SystemEntity && item.End <= cutoff)
        { long start = item.Key.Start / hour * hour; return (start, start + hour); }
        return (item.Key.Start, item.End);
    }

    private IReadOnlyList<StoredBucket> ReadRange(QueryContext context, bool days, string? entity)
    {
        var (range, now, token) = context;
        token.ThrowIfCancellationRequested();
        string firstDay = LocalDate(now).AddDays(range == StatisticsRange.LastSevenDays ? -6 : 0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string lastDay = LocalDate(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var items = new Dictionary<BucketKey, StoredBucket>();
        IEnumerable<int> partitions;
        if (range == StatisticsRange.CurrentSession)
        {
            using var lookup = Command("SELECT day_num FROM session_days WHERE sid=$sid");
            Parameter(lookup, "$sid", _sessionSid);
            using var reader = lookup.ExecuteReader();
            var numbers = new List<int>();
            while (reader.Read()) numbers.Add(reader.GetInt32(0));
            partitions = numbers;
        }
        else partitions = Enumerable.Range(DayNum(firstDay), DayNum(lastDay) - DayNum(firstDay) + 1);
        long eid = entity is null ? -1 : _entityIds.GetValueOrDefault(entity, -1);
        if (entity is null || eid >= 0)
        {
            string sql = SelectFacts(entity is not null) + " WHERE b.day_num=$day AND " + (days ? "b.kind=0" : "b.kind>0") +
                (range == StatisticsRange.CurrentSession ? " AND b.sid=$sid" : "") + (entity is null ? "" : " AND b.eid=$eid");
            using var command = Command(sql);
            if (range == StatisticsRange.CurrentSession) Parameter(command, "$sid", _sessionSid);
            if (entity is not null) Parameter(command, "$eid", eid);
            foreach (int day in partitions)
            {
                Parameter(command, "$day", day);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var key = ReadKey(reader);
                    if (!_storedReadCache.TryGetValue(key, out var item))
                    {
                        item = ReadBucket(reader);
                        if (_storedReadCache.Count < StoredReadCacheLimit) _storedReadCache[key] = item;
                    }
                    items.Add(key, item);
                }
            }
        }
        foreach (var item in _pending.Values)
        {
            token.ThrowIfCancellationRequested();
            if ((item.Key.Kind == 0) != days || entity is not null && item.Key.Entity != entity ||
                !InRange(item.Key, range, firstDay, lastDay)) continue;
            var merged = new BucketData();
            if (items.TryGetValue(item.Key, out var existing)) merged.Merge(existing.Data);
            merged.Merge(item.Data);
            items[item.Key] = new(item.Key, item.End, merged);
        }
        return items.Values.ToArray();
    }

    private void Reset(StatisticsRange range)
    {
        ValidateRange(range);
        Flush("reset", _activeDiagnosticId);
        var now = _clock.GetUtcNow();
        string first = LocalDate(now).AddDays(range == StatisticsRange.LastSevenDays ? -6 : 0).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string last = LocalDate(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var transaction = _connection!.BeginTransaction();
        using (var command = Command("DELETE FROM bucket_rows WHERE " + (range == StatisticsRange.CurrentSession ? "sid=$session" : "day_num>=$first AND day_num<=$last"), transaction))
        {
            if (range == StatisticsRange.CurrentSession) command.Parameters.AddWithValue("$session", _sessionSid);
            else { command.Parameters.AddWithValue("$first", DayNum(first)); command.Parameters.AddWithValue("$last", DayNum(last)); }
            command.ExecuteNonQuery();
        }
        using (var clean = Command("DELETE FROM session_days WHERE NOT EXISTS (SELECT 1 FROM bucket_rows b WHERE b.day_num=session_days.day_num AND b.sid=session_days.sid)", transaction))
            clean.ExecuteNonQuery();
        WriteSequences(transaction);
        SetMeta("lastReset", now.UtcTicks.ToString(CultureInfo.InvariantCulture), transaction);
        SetMeta("resetCutoff", now.UtcTicks.ToString(CultureInfo.InvariantCulture), transaction);
        SetMeta("lastRecorded", "", transaction);
        using (var clear = Command("DELETE FROM coverage", transaction)) clear.ExecuteNonQuery();
        var removed = PruneCatalog(transaction);
        transaction.Commit();
        foreach (var key in _pending.Keys.Where(key => InRange(key, range, first, last)).ToArray()) _pending.Remove(key);
        _lastReset = now; _resetCutoff = now;
        _lastRecorded = null;
        _recording.Reset();
        _coverageEnds.Clear(); _dirtyCoverage.Clear();
        _storedReadCache.Clear(); _queryCache.Clear();
        CompleteCatalogCleanup(removed, now);
    }

    private bool InRange(BucketKey key, StatisticsRange range, string first, string last) =>
        range == StatisticsRange.CurrentSession ? key.Session == _sessionId.ToString("N") :
            string.CompareOrdinal(key.Day, first) >= 0 && string.CompareOrdinal(key.Day, last) <= 0;

    private DateTime LocalDate(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, _timeZone).Date;
    private DateTimeOffset RangeStart(StatisticsRange range, DateTimeOffset now)
    {
        if (range != StatisticsRange.CurrentSession) return DayStart(LocalDate(now).AddDays(range == StatisticsRange.LastSevenDays ? -6 : 0));
        using var command = Command("SELECT started FROM sessions WHERE id=$id");
        command.Parameters.AddWithValue("$id", _sessionId.ToString("N"));
        return command.ExecuteScalar() is long ticks ? new(ticks, TimeSpan.Zero) : _startedUtc;
    }

    private static void ValidateRange(StatisticsRange range)
    { if (!Enum.IsDefined(range)) throw new ArgumentOutOfRangeException(nameof(range)); }
    private static BucketData Merge(IEnumerable<BucketData> data)
    {
        using var values = data.GetEnumerator();
        if (!values.MoveNext()) return new();
        var first = values.Current;
        if (!values.MoveNext()) return first;
        var result = new BucketData(); result.Merge(first);
        do { result.Merge(values.Current); } while (values.MoveNext());
        return result;
    }
    private const string FactColumns = "SELECT s.id,b.day_num,b.kind,b.start,b.finish,e.app_id,b.data FROM bucket_rows b";
    private const string FactJoins = " JOIN sessions s USING(sid) JOIN entities e USING(eid)";
    private const string FactSelect = FactColumns + FactJoins;
    private static string SelectFacts(bool byEntity) => byEntity ? FactColumns + " INDEXED BY bucket_rows_entity" + FactJoins : FactSelect;
    private static BucketKey ReadKey(SqliteDataReader reader) => new(reader.GetString(0), DayText(reader.GetInt32(1)),
        reader.GetInt32(2), reader.GetInt64(3), reader.GetString(5));
    private static StoredBucket ReadBucket(SqliteDataReader reader) => new(ReadKey(reader), reader.GetInt64(4),
        BucketPayload.Decode(reader.GetString(6), reader.GetInt64(3), reader.GetInt64(4), reader.GetString(5) == SystemEntity));

    private SqliteCommand Command(string sql, SqliteTransaction? transaction = null)
    { var command = _connection!.CreateCommand(); command.CommandText = sql; command.Transaction = transaction; return command; }
    private void Execute(string sql, SqliteTransaction? tx = null) { using var command = Command(sql, tx); command.ExecuteNonQuery(); }
    private long Scalar(string sql, SqliteTransaction? tx = null) { using var command = Command(sql, tx); return (long)command.ExecuteScalar()!; }
    private static void Parameter(SqliteCommand command, string name, object value)
    { if (command.Parameters.Contains(name)) command.Parameters[name].Value = value; else command.Parameters.AddWithValue(name, value); }
    private void WriteSequences(SqliteTransaction transaction)
    {
        foreach (var collector in _dirtySequences)
        {
            long sequence = _sequences[collector];
            using var command = Command("INSERT INTO sequences(collector,sequence) VALUES($id,$sequence) ON CONFLICT(collector) DO UPDATE SET sequence=excluded.sequence", transaction);
            command.Parameters.AddWithValue("$id", collector.ToString("N")); command.Parameters.AddWithValue("$sequence", sequence); command.ExecuteNonQuery();
        }
    }
    private void SetMeta(string key, string value, SqliteTransaction transaction)
    {
        using var command = Command("INSERT INTO meta(name,value) VALUES($name,$value) ON CONFLICT(name) DO UPDATE SET value=excluded.value", transaction);
        command.Parameters.AddWithValue("$name", key); command.Parameters.AddWithValue("$value", value); command.ExecuteNonQuery();
    }
    private DateTimeOffset? ReadDate(string key)
    {
        using var command = Command("SELECT value FROM meta WHERE name=$name"); command.Parameters.AddWithValue("$name", key);
        return long.TryParse(command.ExecuteScalar() as string, out var ticks) ? new(ticks, TimeSpan.Zero) : null;
    }
}
