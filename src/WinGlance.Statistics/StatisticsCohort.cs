using System.Text.Json;
using Microsoft.Data.Sqlite;
using WinGlance.Core;

namespace WinGlance.Statistics;

internal sealed record ApplicationMetadata(string AppId, SoftwareIdentity Software, DateTimeOffset FirstSeenUtc);

public sealed partial class StatisticsService
{
    private readonly Dictionary<string, long> _departed = [];
    private HashSet<string> _cohort = [];
    private long _cohortTicks;
    private bool _cohortDirty, _receivedLiveFrame;
    private readonly HashSet<Guid> _dirtySequences = [];
    internal long WriteTransactions { get; private set; }
    internal long ApplicationWrites { get; private set; }
    internal long InsertedBuckets { get; private set; }
    internal long PriorPayloadReads { get; private set; }
    internal long CoverageWrites { get; private set; }
    internal long IconCopies => _icons.Copies;

    private void UpdateCohort(ApplicationEntry[] entries, DateTimeOffset end)
    {
        var current = entries.Select(entry => entry.AppId).ToHashSet();
        foreach (var old in _cohort)
            if (!current.Contains(old)) _departed[old] = _cohortTicks;
        foreach (var id in current) _departed.Remove(id);
        _cohortDirty |= end.UtcTicks != _cohortTicks || !_cohort.SetEquals(current);
        _cohort = current;
        _cohortTicks = end.UtcTicks;
    }

    private void LoadLastSeen()
    {
        using (var command = Command("SELECT e.app_id,l.ticks FROM entity_last_seen l JOIN entities e USING(eid)"))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) SetSeen(reader.GetString(0), reader.GetInt64(1));
        using var cohort = Command("SELECT ticks,eids FROM last_seen_cohort WHERE singleton=1");
        using var row = cohort.ExecuteReader();
        if (!row.Read()) return;
        _cohortTicks = row.GetInt64(0);
        var ids = _entityIds.ToDictionary(pair => pair.Value, pair => pair.Key);
        foreach (long eid in JsonSerializer.Deserialize<long[]>(row.GetString(1))!)
            if (ids.TryGetValue(eid, out var id) && _applications.ContainsKey(id))
            { _cohort.Add(id); SetSeen(id, _cohortTicks); }

        void SetSeen(string id, long ticks)
        {
            if (_applications.TryGetValue(id, out var entry)) _applications[id] = entry with { LastSeenUtc = new(ticks, TimeSpan.Zero) };
        }
    }

    private void WriteLastSeen(SqliteTransaction tx, FactWriter facts)
    {
        if (!_cohortDirty) return;
        using var write = Command("""
            INSERT INTO entity_last_seen(eid,ticks) VALUES($eid,$ticks)
            ON CONFLICT(eid) DO UPDATE SET ticks=excluded.ticks
            """, tx);
        foreach (var (id, ticks) in _departed)
        {
            Parameter(write, "$eid", facts.Entity(id)); Parameter(write, "$ticks", ticks);
            write.ExecuteNonQuery();
        }
        using var cohort = Command("INSERT OR REPLACE INTO last_seen_cohort VALUES(1,$ticks,$eids)", tx);
        Parameter(cohort, "$ticks", _cohortTicks);
        Parameter(cohort, "$eids", JsonSerializer.Serialize(_cohort.Select(facts.Entity).Order().ToArray()));
        cohort.ExecuteNonQuery();
    }
}
