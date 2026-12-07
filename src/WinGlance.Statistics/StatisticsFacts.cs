using Microsoft.Data.Sqlite;

namespace WinGlance.Statistics;

public sealed partial class StatisticsService
{
    private sealed class FactWriter : IDisposable
    {
        private const string KeyWhere = "day_num=$day AND kind=$kind AND sid=$sid AND start=$start AND eid=$eid";
        private readonly StatisticsService _store;
        private readonly SqliteCommand _dictionary, _partition, _read, _insert, _update;
        private readonly Dictionary<string, long> _added = [];
        private readonly HashSet<(long Sid, int Day, bool Trend)> _days = [];

        internal FactWriter(StatisticsService store, SqliteTransaction tx)
        {
            _store = store;
            _dictionary = store.Command("INSERT INTO entities(app_id) VALUES($id) RETURNING eid", tx);
            _partition = store.Command("""
                INSERT INTO session_days VALUES($sid,$day,$has)
                ON CONFLICT(sid,day_num) DO UPDATE SET has_300=1 WHERE excluded.has_300=1 AND has_300=0
                """, tx);
            _read = store.Command("SELECT data,finish FROM bucket_rows WHERE " + KeyWhere, tx);
            _insert = store.Command("""
                INSERT INTO bucket_rows(day_num,kind,sid,start,eid,finish,data) VALUES($day,$kind,$sid,$start,$eid,$finish,$data)
                ON CONFLICT(day_num,kind,sid,start,eid) DO NOTHING RETURNING 1
                """, tx);
            _update = store.Command("UPDATE bucket_rows SET data=$data,finish=$finish WHERE " + KeyWhere, tx);
        }

        internal long Entity(string id)
        {
            if (_store._entityIds.TryGetValue(id, out long eid) || _added.TryGetValue(id, out eid)) return eid;
            Parameter(_dictionary, "$id", id);
            return _added[id] = (long)_dictionary.ExecuteScalar()!;
        }

        internal StoredBucket Write(StoredBucket item)
        {
            var key = item.Key;
            long sid = _store._sessionIds[key.Session], eid = Entity(key.Entity);
            int day = DayNum(key.Day);
            if (_days.Add((sid, day, key.Kind == 300)))
            {
                Parameter(_partition, "$sid", sid); Parameter(_partition, "$day", day);
                Parameter(_partition, "$has", key.Kind == 300 ? 1 : 0);
                _partition.ExecuteNonQuery();
            }
            void Bind(SqliteCommand cmd)
            {
                Parameter(cmd, "$sid", sid); Parameter(cmd, "$eid", eid); Parameter(cmd, "$day", day);
                Parameter(cmd, "$kind", key.Kind); Parameter(cmd, "$start", key.Start);
            }
            var data = item.Data;
            long end = item.End;
            Bind(_insert);
            Parameter(_insert, "$finish", end);
            Parameter(_insert, "$data", BucketPayload.Encode(data, key.Start, eid == 0));
            if (_insert.ExecuteScalar() is long)
            {
                _store.InsertedBuckets++;
                return item;
            }
            _store.PriorPayloadReads++;
            Bind(_read);
            using (var reader = _read.ExecuteReader())
            {
                if (!reader.Read()) throw new InvalidDataException("Missing conflicting bucket.");
                data = BucketPayload.Decode(reader.GetString(0), key.Start, reader.GetInt64(1), eid == 0);
                end = Math.Max(end, reader.GetInt64(1));
                data.Merge(item.Data);
            }
            Bind(_update);
            Parameter(_update, "$finish", end);
            Parameter(_update, "$data", BucketPayload.Encode(data, key.Start, eid == 0));
            _update.ExecuteNonQuery();
            return new(key, end, data);
        }

        internal void Committed()
        {
            foreach (var (id, eid) in _added) _store._entityIds.Add(id, eid);
        }

        public void Dispose()
        {
            _dictionary.Dispose(); _partition.Dispose(); _read.Dispose(); _insert.Dispose(); _update.Dispose();
        }
    }
}
