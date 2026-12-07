using WinGlance.Core;

namespace WinGlance.App.Services;

internal sealed record LiveFrame(MonitorSnapshot Snapshot, IReadOnlyList<SoftwareSample> Software, long Generation = 0);
internal sealed record PreparedLiveFrame(MonitorSnapshot Snapshot, IReadOnlyList<SoftwareSample> Software, SystemHistoryPoint Attribution);
internal sealed class LiveSnapshotStore
{
    private readonly object _sync = new();
    private readonly Queue<SystemHistoryPoint> _system = [];
    private LiveFrame? _latest;
    private HistoryBuffer _history = new();
    private Guid? _run;
    private long _sequence = -1;
    private readonly Queue<Guid> _retiredRuns = [];
    public bool PresentationEnabled { get => Volatile.Read(ref _presentationEnabled); set => Volatile.Write(ref _presentationEnabled, value); }
    private bool _presentationEnabled = true;
    public HistoryBuffer History { get { lock (_sync) return _history; } }
    public LiveFrame? Latest { get { lock (_sync) return _latest; } }
    internal static PreparedLiveFrame Prepare(MonitorSnapshot snapshot) => new(snapshot, SoftwareAggregator.Aggregate(snapshot.Processes), SpikeSnapshots.Live(snapshot));
    internal PreparedLiveFrame PrepareFrame(MonitorSnapshot snapshot) => PresentationEnabled ? Prepare(snapshot) : new(snapshot, [], SpikeSnapshots.Live(snapshot));
    internal LiveFrame? EnsurePresentation()
    {
        PresentationEnabled = true;
        LiveFrame? frame;
        lock (_sync) frame = _latest;
        if (frame is null || frame.Software.Count > 0 || frame.Snapshot.Processes.Count == 0) return frame;
        var software = SoftwareAggregator.Aggregate(frame.Snapshot.Processes);
        lock (_sync)
        {
            if (ReferenceEquals(_latest, frame)) _latest = frame with { Software = software };
            return _latest;
        }
    }
    // CollectorClient has already checked its session under its lifecycle gate. No aggregation,
    // file access or callbacks occur here, and no store operation calls back into the client.
    internal void CommitPrepared(long generation, PreparedLiveFrame prepared)
    {
        lock (_sync) Commit(generation, prepared);
    }
    public void Accept(MonitorSnapshot snapshot)
    {
        var prepared = PrepareFrame(snapshot);
        lock (_sync)
        {
            if (snapshot.Accounting is { } accounting)
            {
                if (accounting.CollectorRunId == _run && accounting.Sequence <= _sequence || _retiredRuns.Contains(accounting.CollectorRunId)) return;
                if (_run is { } oldRun && oldRun != accounting.CollectorRunId)
                {
                    _retiredRuns.Enqueue(oldRun);
                    while (_retiredRuns.Count > 32) _retiredRuns.Dequeue();
                }
                _run = accounting.CollectorRunId; _sequence = accounting.Sequence;
            }
            else if (_latest is { } previous && snapshot.Timestamp <= previous.Snapshot.Timestamp) return;
            Commit(0, prepared);
        }
    }
    private void Commit(long generation, PreparedLiveFrame prepared)
    {
        var snapshot = prepared.Snapshot;
        if (_latest is { } previous && snapshot.Timestamp < previous.Snapshot.Timestamp)
        {
            // Client progress is monotonic even when the wall clock moves backwards.
            _system.Clear(); _history = new();
        }
        _history.Add(snapshot.Timestamp, prepared.Software);
        if (_system.Count > 0 && _system.Last().Timestamp == snapshot.Timestamp)
        {
            var retained = _system.Take(_system.Count - 1).ToArray(); _system.Clear();
            foreach (var point in retained) _system.Enqueue(point);
        }
        _system.Enqueue(prepared.Attribution);
        while (_system.Count > 0 && (_system.Peek().Timestamp < snapshot.Timestamp.AddSeconds(-60) || _system.Count > 600)) _system.Dequeue();
        _latest = new(snapshot, prepared.Software, generation);
    }
    public SystemHistoryPoint[] SystemHistory()
    { lock (_sync) return _system.ToArray(); }
}
