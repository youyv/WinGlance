using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using WinGlance.Core;

namespace WinGlance.Statistics;

/// <summary>Owns a single background database writer. Accept never performs disk I/O or waits for the UI.</summary>
public sealed partial class StatisticsService : IAsyncDisposable
{
    private const string SystemEntity = "@system";
    private readonly string _databasePath;
    private readonly TimeZoneInfo _timeZone;
    private readonly TimeProvider _clock;
    private readonly StatisticsRecordingTracker _recording;
    private readonly Guid _sessionId;
    private readonly string _sessionKey;
    private readonly DateTimeOffset _startedUtc;
    private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>(new() { SingleReader = true });
    private readonly CancellationTokenSource _timerStop = new();
    private readonly Task _worker, _timer;
    private readonly Dictionary<BucketKey, StoredBucket> _pending = [];
    private readonly Dictionary<BucketKey, StoredBucket> _storedReadCache = [];
    private const int StoredReadCacheLimit = 4096;
    private readonly Dictionary<StatisticsRange, StatisticsSnapshot> _queryCache = [];
    private readonly Dictionary<(string Key, string? Path), string> _stableIds = [];
    private readonly Dictionary<string, string> _statisticsIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(Guid Collector, ProcessIdentity Process), string> _instanceIds = [];
    private readonly Dictionary<(int Width, long Start, long End), DistributionPiece[]> _distributionCache = [];
    private readonly Dictionary<string, ApplicationEntry> _applications = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changedApplications = [];
    private readonly StatisticsIcons _icons;
    private readonly Dictionary<Guid, long> _sequences = [];
    private readonly Dictionary<(string Entity, StatisticMetric Metric), long> _coverageEnds = [];
    private readonly HashSet<string> _dirtyCoverage = [];
    private HashSet<string> _running = [];
    private SqliteConnection? _connection;
    private DateTimeOffset? _lastRecorded, _lastSaved, _lastReset;
    private DateTimeOffset _resetCutoff = DateTimeOffset.MinValue;
    private string? _warning, _storageWarning;
    private long? _memoryCapacity, _gpuCapacity;
    private string? _networkScope;
    private readonly TimeSpan _flushInterval;
    private long _dirtySince = long.MinValue, _queuedBytes;
    private int _periodicQueued;
    private int _accepting = 1, _queuedSamples;
    private Exception? _fatalError;
    private static long _nextDiagnosticId;
    // Used only by the single writer; lets a reset's prerequisite flush share its request ID.
    private long _activeDiagnosticId;

    private readonly Action<MigrationPoint>? _migrationCheckpoint;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Ready => _ready.Task;

    public StatisticsService(string databasePath, TimeZoneInfo? timeZone = null, Guid? sessionId = null,
        TimeProvider? timeProvider = null, int flushIntervalSeconds = 300)
        : this(databasePath, timeZone, sessionId, timeProvider, flushIntervalSeconds, null) { }

    internal StatisticsService(string databasePath, TimeZoneInfo? timeZone, Guid? sessionId,
        TimeProvider? timeProvider, int flushIntervalSeconds, Action<MigrationPoint>? checkpoint)
    {
        _migrationCheckpoint = checkpoint;
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _icons = new(Path.Combine(Path.GetDirectoryName(_databasePath)!, "StatisticsIcons"));
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        _clock = timeProvider ?? TimeProvider.System;
        _flushInterval = TimeSpan.FromSeconds(flushIntervalSeconds is 30 or 120 or 300 ? flushIntervalSeconds : 300);
        _recording = new(_clock);
        _sessionId = sessionId ?? Guid.NewGuid();
        _sessionKey = _sessionId.ToString("N");
        _startedUtc = _clock.GetUtcNow();
        _worker = Task.Run(RunAsync);
        _timer = Task.Run(TimerAsync);
    }

    public Guid SessionId => _sessionId;
    public int FlushIntervalSeconds => (int)_flushInterval.TotalSeconds;

    public StatisticsRecordingProgress ReadRecordingProgress() => _recording.Read();

    public bool Accept(MonitorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Accounting is null || Volatile.Read(ref _accepting) == 0 || _fatalError is not null) return false;
        if (Interlocked.Increment(ref _queuedSamples) > 60)
        { Interlocked.Decrement(ref _queuedSamples); Volatile.Write(ref _warning, "统计队列已满，部分采集区间未记录。"); return false; }
        var work = new SampleWork(snapshot);
        // Admission may run inside the collector lifecycle gate. Only capture the timestamp
        // here; emit its queue latency from the worker, never invoke diagnostic listeners here.
        Interlocked.Add(ref _queuedBytes, work.EstimatedBytes);
        if (_queue.Writer.TryWrite(work)) return true;
        Interlocked.Add(ref _queuedBytes, -work.EstimatedBytes);
        Interlocked.Decrement(ref _queuedSamples);
        return false;
    }

    public Task<StatisticsSnapshot> QueryAsync(StatisticsRange range, CancellationToken cancellationToken = default) =>
        Enqueue(() => Query(range), cancellationToken, "query");

    public Task<ApplicationStatisticsDetail> QueryApplicationAsync(StatisticsRange range, string appId,
        CancellationToken cancellationToken = default) => Enqueue(() =>
        {
            var context = CreateQueryContext(range, cancellationToken);
            if (appId == SystemEntity || !_applications.ContainsKey(appId)) return new ApplicationStatisticsDetail(null, []);
            var totals = ReadRange(context, true, appId);
            ApplicationStatistics? application = null;
            if (totals.Count > 0 && _applications.TryGetValue(appId, out var entry))
            {
                var data = Merge(totals.Select(row => row.Data));
                application = new(appId, entry.Software, data.ObservedSeconds, _running.Contains(appId), entry.LastSeenUtc, data.SnapshotMetrics());
            }
            return new ApplicationStatisticsDetail(application, ReadTrend(context, appId));
        }, cancellationToken, "queryApplication");

    internal Task<T> OnWriterAsync<T>(Func<SqliteConnection, T> action) =>
        Enqueue(() => action(_connection!), default, "inspect");

    public Task ResetAsync(StatisticsRange range, CancellationToken cancellationToken = default) =>
        Enqueue(() => { Reset(range); return true; }, cancellationToken, "reset", "reset");

    public Task FlushAsync(CancellationToken cancellationToken = default) =>
        Enqueue(() => { Flush("manual", _activeDiagnosticId); return true; }, cancellationToken, "flush", "manual");

    private Task<T> Enqueue<T>(Func<T> action, CancellationToken cancellationToken, string operation, string? flushReason = null)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<T>(cancellationToken);
        if (_fatalError is { } error) return Task.FromException<T>(new IOException("统计存储不可用。", error));
        if (Volatile.Read(ref _accepting) == 0) return Task.FromException<T>(new ObjectDisposedException(nameof(StatisticsService)));
        var work = new RequestWork<T>(action, operation, flushReason, cancellationToken);
        work.Queued();
        if (!_queue.Writer.TryWrite(work))
        { work.Rejected(); return Task.FromException<T>(new ObjectDisposedException(nameof(StatisticsService))); }
        return work.Completion.Task.WaitAsync(cancellationToken);
    }

    private async Task TimerAsync()
    {
        try
        {
            while (!_timerStop.IsCancellationRequested)
            {
                var delay = TimeSpan.FromTicks(_flushInterval.Ticks - _clock.GetUtcNow().UtcTicks % _flushInterval.Ticks);
                long oldest = Volatile.Read(ref _dirtySince);
                if (oldest != long.MinValue)
                {
                    var remaining = _flushInterval - _clock.GetElapsedTime(oldest);
                    if (remaining > TimeSpan.Zero && remaining < delay) delay = remaining;
                }
                await Task.Delay(delay, _clock, _timerStop.Token).ConfigureAwait(false);
                if (Interlocked.Exchange(ref _periodicQueued, 1) != 0) continue;
                var work = new FlushWork();
                work.Queued();
                if (!_queue.Writer.TryWrite(work)) { work.Rejected(); break; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunAsync()
    {
        try
        {
            Initialize();
            _ready.TrySetResult();
            await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                _activeDiagnosticId = work.DiagnosticId;
                long executionStarted = work.Started();
                try
                {
                    switch (work)
                    {
                        case SampleWork sample:
                            Interlocked.Decrement(ref _queuedSamples);
                            Interlocked.Add(ref _queuedBytes, -sample.EstimatedBytes);
                            Process(sample.Snapshot);
                            if (_dirtySince != long.MinValue &&
                                (_clock.GetElapsedTime(_dirtySince) >= _flushInterval || EstimatedPendingBytes() > 64L * 1024 * 1024))
                                Flush("threshold");
                            break;
                        case FlushWork:
                            try { Flush("periodic", work.DiagnosticId); }
                            finally { Volatile.Write(ref _periodicQueued, 0); }
                            break;
                        default: work.Execute(); break;
                    }
                    work.Finished(executionStarted);
                }
                catch (OperationCanceledException) when (work.IsCancellationRequested)
                {
                    work.Cancel();
                }
                catch (Exception ex)
                {
                    if (work is SampleWork failedSample)
                    {
                        _retryIconCleanup = true;
                        _warning = $"{LocalWarningTime(failedSample.Snapshot.Accounting!.EndUtc)} 的统计帧未记录：{ex.Message}";
                    }
                    else _storageWarning = $"统计暂未完整保存：{ex.Message}";
                    work.Failed(ex, executionStarted);
                    work.Fail(ex);
                }
            }
            Flush("exit");
        }
        catch (Exception ex)
        {
            _fatalError = ex;
            _ready.TrySetException(ex);
            _queue.Writer.TryComplete(ex);
            while (_queue.Reader.TryRead(out var remaining))
            { remaining.Failed(ex, 0); remaining.Fail(ex); }
        }
        finally { _icons.Dispose(); _connection?.Dispose(); }
    }

    private sealed record FrameChanges(long? Memory, long? Gpu, string? Network)
    {
        internal Dictionary<BucketKey, StoredBucket> Buckets { get; } = [];
        internal Dictionary<(string Entity, StatisticMetric Metric), long> Coverage { get; } = [];
    }

    internal Action? BeforeFramePublish { get; set; }
    private readonly Dictionary<(Guid Run, ProcessIdentity Identity), (string Key, long Seen)> _bindings = [];
    private long _bindingFrame;

    private Dictionary<ProcessIdentity, string> ValidateBindings(MonitorSnapshot snapshot, AccountingFrame frame)
    {
        var seen = new Dictionary<ProcessIdentity, string>();
        void Check(ProcessIdentity identity, SoftwareIdentity software)
        {
            if (identity.StartTimeUtcTicks <= 0 || software.StatisticsKey is not { } key) return;
            if (seen.TryGetValue(identity, out string? current) && !string.Equals(current, key, StringComparison.OrdinalIgnoreCase) ||
                _bindings.TryGetValue((frame.CollectorRunId, identity), out var old) && !string.Equals(old.Key, key, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Conflicting statistics identity for the same process generation.");
            seen[identity] = key;
        }
        foreach (var p in snapshot.Processes) Check(p.Identity, p.Software);
        foreach (var p in frame.Processes) Check(p.Identity, p.Software);
        return seen;
    }

    private void PublishBindings(Dictionary<ProcessIdentity, string> bindings, Guid run)
    {
        _bindingFrame++;
        foreach (var (id, key) in bindings) _bindings[(run, id)] = (key, _bindingFrame);
        if (_bindingFrame % 60 == 0)
            foreach (var key in _bindings.Where(pair => pair.Value.Seen < _bindingFrame - 60).Select(pair => pair.Key).ToArray())
                _bindings.Remove(key);
    }

    private void Process(MonitorSnapshot snapshot)
    {
        var frame = snapshot.Accounting!;
        bool knownCollector = _sequences.TryGetValue(frame.CollectorRunId, out var previous);
        if (frame.Sequence < 0 || knownCollector && frame.Sequence <= previous) return;
        var bindings = ValidateBindings(snapshot, frame);
        _distributionCache.Clear();
        var running = snapshot.Processes.Select(p => AppId(p.Software, p.Identity, frame.CollectorRunId)).ToHashSet();
        var groups = frame.Processes.GroupBy(p => AppId(p.Software, p.Identity, frame.CollectorRunId)).ToArray();
        var entries = groups.Select(group => Remember(group.Key, group.OrderByDescending(p => p.Software.IconPath is not null)
            .ThenByDescending(p => p.Software.DisplayName != p.Software.ProcessName).First(), frame)).ToArray();
        var delta = new FrameChanges(frame.System is null ? _memoryCapacity : frame.System.TotalMemoryBytes,
            frame.System is null ? _gpuCapacity : frame.System.DedicatedGpuCapacityBytes, frame.System?.NetworkScope ?? _networkScope);
        bool measured = !frame.Discontinuity && double.IsFinite(frame.IntervalSeconds) && frame.IntervalSeconds > 0 &&
            frame.EndUtc > frame.StartUtc && frame.StartUtc >= _resetCutoff;
        if (measured) BuildMeasurements(frame, groups, delta);
        foreach (var item in delta.Buckets.Values)
        {
            var data = item.Data;
            if (!double.IsFinite(data.ObservedSeconds) || !double.IsFinite(data.System?.EtwSeconds ?? 0) ||
                data.Metrics.Values.Any(metric => !double.IsFinite(metric.Integral) || !double.IsFinite(metric.ValidSeconds)))
                throw new OverflowException("Non-finite bucket accumulator.");
        }
        BeforeFramePublish?.Invoke();
        PublishBindings(bindings, frame.CollectorRunId);
        foreach (var (key, bucket) in delta.Buckets) _pending[key] = bucket;
        foreach (var (key, ticks) in delta.Coverage)
        {
            _coverageEnds[key] = ticks;
            _dirtyCoverage.Add(key.Entity);
        }
        foreach (var entry in entries)
        {
            if (!_applications.TryGetValue(entry.AppId, out var old) || old.Software != entry.Software || old.FirstSeenUtc != entry.FirstSeenUtc)
                _changedApplications.Add(entry.AppId);
            _applications[entry.AppId] = entry;
        }
        UpdateCohort(entries, frame.EndUtc);
        _catalogNeedsCleanup |= !_receivedLiveFrame || _running.Any(id => !running.Contains(id));
        _receivedLiveFrame = true;
        _running = running;
        _sequences[frame.CollectorRunId] = frame.Sequence;
        _dirtySequences.Add(frame.CollectorRunId);
        _memoryCapacity = delta.Memory; _gpuCapacity = delta.Gpu; _networkScope = delta.Network;
        _queryCache.Clear();
        if (_dirtySince == long.MinValue) Volatile.Write(ref _dirtySince, _clock.GetTimestamp());
        if (frame.Discontinuity)
        {
            _recording.BeginBaseline(!knownCollector);
            if (frame.DiscontinuityReason?.StartsWith("首次采样", StringComparison.Ordinal) != true)
                _warning = $"{LocalWarningTime(frame.EndUtc)} 发生采集中断，该时段未计入统计：{frame.DiscontinuityReason ?? "采集区间不连续"}";
        }
        else if (measured)
        {
            _lastRecorded = frame.EndUtc;
            _recording.Recorded(frame.EndUtc);
        }
    }

    private void BuildMeasurements(AccountingFrame frame, IGrouping<string, ProcessAccounting>[] groups, FrameChanges delta)
    {
        AddObserved(delta, SystemEntity, frame.StartUtc, frame.EndUtc, frame.IntervalSeconds, frame.System?.EtwQuality);
        if (frame.System is not null)
            foreach (var (metric, value) in frame.System.Metrics) AddMetric(delta, SystemEntity, metric, value, frame);
        foreach (var group in groups)
        {
            var members = group.GroupBy(p => p.Identity).Select(g => g.Last()).ToArray();
            foreach (var observed in ProcessAccountingAggregation.ObservedWindows(members, frame))
                AddObserved(delta, group.Key, observed.Start, observed.End, (observed.End - observed.Start).TotalSeconds, null);
            foreach (var metric in StatisticMetrics.All)
            {
                // Preserve exact measured counters even if another child is unavailable in the same interval.
                foreach (var member in members)
                {
                    if (!member.Metrics.TryGetValue(metric, out var raw) ||
                        raw.BytesDelta is null && raw.CpuTicksDelta is null) continue;
                    if (!TryRawWindow(raw, frame, out var start, out var end)) continue;
                    Distribute(delta, group.Key, start, end, (data, from, to, total, pieceEnd) =>
                        data.Metric(metric).AddRaw(Portion(raw.BytesDelta, from, to, total), Portion(raw.CpuTicksDelta, from, to, total)));
                }
                // Segment boundaries preserve disjoint lifetimes and avoid adding peaks measured at different times.
                var segments = ProcessAccountingAggregation.AggregateMetric(members, metric, frame);
                var coverageKey = (group.Key, metric);
                long coveredUntil = _coverageEnds.GetValueOrDefault(coverageKey);
                long previousCoverage = coveredUntil;
                foreach (var value in segments)
                {
                    if (!TryWindow(value, frame, out var start, out var end) || end.UtcTicks <= coveredUntil) continue;
                    var clipped = value;
                    if (start.UtcTicks < coveredUntil)
                    {
                        double fraction = (double)(end.UtcTicks - coveredUntil) / (end.UtcTicks - start.UtcTicks);
                        start = new(coveredUntil, TimeSpan.Zero);
                        clipped = value with { StartUtc = start, Integral = value.Integral * fraction,
                            ValidSeconds = value.ValidSeconds * fraction, IntervalSeconds = (end - start).TotalSeconds };
                    }
                    AddMetric(delta, group.Key, metric, clipped, frame);
                    coveredUntil = end.UtcTicks;
                }
                if (coveredUntil != previousCoverage)
                {
                    delta.Coverage[coverageKey] = coveredUntil;
                }
            }
        }
    }

    private void AddObserved(FrameChanges delta, string entity, DateTimeOffset start, DateTimeOffset end, double seconds, EtwQualityAccounting? quality)
    {
        if (seconds <= 0 || !double.IsFinite(seconds)) return;
        Distribute(delta, entity, start, end, (data, from, to, total, pieceEnd) =>
        {
            data.ObservedSeconds += seconds * (to - from) / total;
            if (entity != SystemEntity) return;
            var system = data.System ??= new();
            system.Capacities(delta.Memory, delta.Gpu, delta.Network);
            if (quality is null) return;
            system.UnattributedDownload = checked(system.UnattributedDownload + (Portion(quality.UnattributedDownloadBytes, from, to, total) ?? 0));
            system.UnattributedUpload = checked(system.UnattributedUpload + (Portion(quality.UnattributedUploadBytes, from, to, total) ?? 0));
            system.UnattributedRead = checked(system.UnattributedRead + (Portion(quality.UnattributedDiskReadBytes, from, to, total) ?? 0));
            system.UnattributedWrite = checked(system.UnattributedWrite + (Portion(quality.UnattributedDiskWriteBytes, from, to, total) ?? 0));
            system.UnattributedEvents = checked(system.UnattributedEvents + (Portion(quality.UnattributedEvents, from, to, total) ?? 0));
            system.LostEvents = checked(system.LostEvents + (Portion(quality.LostEvents, from, to, total) ?? 0));
            system.EtwSeconds += quality.IntervalSeconds * (to - from) / total;
            if (system.EtwStateTicks is null || end.UtcTicks > system.EtwStateTicks ||
                end.UtcTicks == system.EtwStateTicks && quality.State > system.EtwState)
            { system.EtwStateTicks = end.UtcTicks; system.EtwState = quality.State; }
        });
    }

    private bool TryRawWindow(MetricAccounting value, AccountingFrame frame, out DateTimeOffset start, out DateTimeOffset end)
    {
        if (TryWindow(value, frame, out start, out end)) return true;
        if (value.StartUtc is not { } from || value.EndUtc is not { } to || from < _resetCutoff ||
            from >= to || to > frame.EndUtc) return false;
        start = from; end = to;
        return true;
    }

    private bool TryWindow(MetricAccounting value, AccountingFrame frame, out DateTimeOffset start, out DateTimeOffset end)
    {
        bool valid = ProcessAccountingAggregation.TryMetricWindow(value, frame, out var window);
        start = window.Start; end = window.End;
        return valid && start >= _resetCutoff;
    }

    private void AddMetric(FrameChanges delta, string entity, StatisticMetric metric, MetricAccounting value, AccountingFrame frame,
        bool includeCoverage = true, bool includePeak = true)
    {
        if (value.State != MetricState.Ready || value.Integral is null || value.ValidSeconds <= 0 ||
            !double.IsFinite(value.ValidSeconds) || !double.IsFinite(value.Integral.Value) || value.Integral < 0) return;
        if (!TryWindow(value, frame, out var start, out var end)) return;
        var peakTime = value.PeakUtc ?? end;
        if (peakTime < start || peakTime > end) peakTime = end;
        Distribute(delta, entity, start, end, (data, from, to, total, pieceEnd) =>
            data.Metric(metric).Add(value, (double)(to - from) / total, pieceEnd,
                Portion(value.BytesDelta, from, to, total), Portion(value.CpuTicksDelta, from, to, total), includeCoverage, false));
        if (includePeak && value.Peak is { } peak && double.IsFinite(peak) && peak >= 0)
        {
            SpikeAttribution? attribution = null;
            bool attributed = false;
            Distribute(delta, entity, peakTime.AddTicks(-1), peakTime, (data, from, to, total, pieceEnd) =>
            {
                var target = data.Metric(metric);
                if (target.Peak is null || peak > target.Peak || peak == target.Peak && (target.PeakUtc is null || peakTime <= target.PeakUtc))
                {
                    if (!attributed && entity == SystemEntity)
                    { attribution = AttributePeak(metric, value with { PeakUtc = peakTime }, frame); attributed = true; }
                    if (target.PreferPeak(peak, peakTime, attribution))
                    { target.Peak = peak; target.PeakUtc = peakTime; target.Attribution = attribution; }
                }
            });
        }
    }

    private void Distribute(FrameChanges delta, string entity, DateTimeOffset start, DateTimeOffset end,
        Action<BucketData, long, long, long, DateTimeOffset> add)
    {
        long first = start.UtcTicks, last = end.UtcTicks, total = last - first;
        if (total <= 0) return;
        int width = entity == SystemEntity ? 60 : 300;
        if (!_distributionCache.TryGetValue((width, first, last), out var pieces))
            _distributionCache[(width, first, last)] = pieces = DistributionPieces(width, first, last);
        foreach (var piece in pieces)
        {
            var dayKey = new BucketKey(_sessionKey, piece.Day, 0, piece.DayStart, entity);
            var bucketKey = new BucketKey(_sessionKey, piece.Day, width, piece.BucketStart, entity);
            add(Pending(delta, dayKey, piece.DayEnd), piece.From, piece.To, total, piece.End);
            add(Pending(delta, bucketKey, piece.BucketEnd), piece.From, piece.To, total, piece.End);
        }
    }

    private DistributionPiece[] DistributionPieces(int width, long first, long last)
    {
        var result = new List<DistributionPiece>();
        long widthTicks = TimeSpan.FromSeconds(width).Ticks;
        for (long cursor = first; cursor < last;)
        {
            var local = TimeZoneInfo.ConvertTime(new DateTimeOffset(cursor, TimeSpan.Zero), _timeZone);
            var day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var dayStart = DayStart(local.Date).UtcTicks;
            var dayEnd = DayStart(local.Date.AddDays(1)).UtcTicks;
            long bucketStart = cursor / widthTicks * widthTicks;
            long next = Math.Min(last, Math.Min(dayEnd, bucketStart + widthTicks));
            if (next <= cursor) throw new InvalidOperationException("统计时间区间无效。");
            result.Add(new(day, dayStart, dayEnd, Math.Max(bucketStart, dayStart), Math.Min(bucketStart + widthTicks, dayEnd),
                cursor - first, next - first, new(next, TimeSpan.Zero)));
            cursor = next;
        }
        return result.ToArray();
    }

    private readonly record struct DistributionPiece(string Day, long DayStart, long DayEnd,
        long BucketStart, long BucketEnd, long From, long To, DateTimeOffset End);

    private BucketData Pending(FrameChanges delta, BucketKey key, long end)
    {
        if (!delta.Buckets.TryGetValue(key, out var item))
        {
            var data = new BucketData();
            if (_pending.TryGetValue(key, out var previous)) data.Merge(previous.Data);
            delta.Buckets.Add(key, item = new(key, end, data));
        }
        return item.Data;
    }

    private static long? Portion(long? value, long from, long to, long total)
    {
        if (value is null || value < 0) return null;
        return checked((long)((Int128)value.Value * to / total - (Int128)value.Value * from / total));
    }

    private DateTimeOffset DayStart(DateTime day)
    {
        var local = DateTime.SpecifyKind(day, DateTimeKind.Unspecified);
        while (_timeZone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = _timeZone.IsAmbiguousTime(local) ? _timeZone.GetAmbiguousTimeOffsets(local).Max() : _timeZone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private string LocalWarningTime(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, _timeZone).ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private string? Warning => _warning is null ? _storageWarning : _storageWarning is null ? _warning : _warning + "；" + _storageWarning;

    private string AppId(SoftwareIdentity software, ProcessIdentity process, Guid collector)
    {
        if (software.StatisticsKey is { } key)
        {
            if (_statisticsIds.TryGetValue(key, out var existing)) return existing;
            if (_statisticsIds.Count >= 4096) _statisticsIds.Clear();
            return _statisticsIds[key] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())));
        }
        bool stable = !software.Key.StartsWith("process:", StringComparison.OrdinalIgnoreCase) &&
            (software.Key.StartsWith("package:", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(software.FilePath));
        var cacheKey = (software.Key, software.FilePath);
        if (stable && _stableIds.TryGetValue(cacheKey, out var cached)) return cached;
        var instanceKey = (collector, process);
        if (!stable && _instanceIds.TryGetValue(instanceKey, out cached)) return cached;
        string identity;
        if (software.Key.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
        {
            int separator = software.Key.IndexOf(':', "package:".Length);
            identity = separator >= 0 ? "package:" + software.Key[(separator + 1)..] : software.Key;
        }
        else if (software.Key.StartsWith("process:", StringComparison.OrdinalIgnoreCase))
            identity = $"instance:{collector:N}:{process.Pid}:{process.StartTimeUtcTicks}";
        else if (!string.IsNullOrWhiteSpace(software.FilePath))
            identity = "file:" + software.FilePath.Trim().Replace('/', '\\').TrimEnd('\\');
        else identity = $"instance:{collector:N}:{process.Pid}:{process.StartTimeUtcTicks}";
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity.ToUpperInvariant())));
        if (stable)
        {
            if (_stableIds.Count >= 4096) _stableIds.Clear();
            _stableIds[cacheKey] = id;
        }
        else
        {
            if (_instanceIds.Count >= 4096) _instanceIds.Clear();
            _instanceIds[instanceKey] = id;
        }
        return id;
    }

    private ApplicationEntry Remember(string id, ProcessAccounting process, AccountingFrame frame)
    {
        _applications.TryGetValue(id, out var previous);
        var software = process.Software;
        bool unverified = software.StatisticsKey?.StartsWith("unverified-image:", StringComparison.OrdinalIgnoreCase) == true;
        if (unverified)
        {
            var basename = software.StatisticsKey!["unverified-image:".Length..];
            var name = basename.Equals("@OTHER", StringComparison.OrdinalIgnoreCase)
                ? "其他未验证路径短命进程" : basename.ToLowerInvariant() + "（路径未验证）";
            software = new(id, name, name, null, null, SoftwareCategory.Unknown, "未验证路径")
            { StatisticsKey = software.StatisticsKey, StatisticsDisplayName = name };
        }
        else if (software.StatisticsDisplayName is { } name) software = software with { DisplayName = name };
        bool usefulName = !string.Equals(software.DisplayName, software.ProcessName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(software.DisplayName + ".exe", software.ProcessName, StringComparison.OrdinalIgnoreCase);
        var icon = unverified ? null : previous?.Software.IconPath;
        if (software.IconPath is { } source)
        {
            try { icon = _icons.Resolve(source, frame.EndUtc) ?? icon; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        if (previous?.Software.IconPath is { } oldIcon && oldIcon != icon) _retryIconCleanup = true;
        software = software with { Key = id, IconPath = icon,
            DisplayName = unverified || usefulName || previous is null ? software.DisplayName : previous.Software.DisplayName };
        return new(id, software, previous?.FirstSeenUtc ?? frame.StartUtc, frame.EndUtc);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _accepting, 0) == 0) { await _worker.ConfigureAwait(false); return; }
        _timerStop.Cancel();
        await _timer.ConfigureAwait(false);
        _queue.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
        _timerStop.Dispose();
        if (_fatalError is { } error) throw new IOException("统计数据未能完整保存。", error);
    }

    private abstract record Work
    {
        protected Work(string operation, string? flushReason = null)
        {
            Operation = operation; FlushReason = flushReason;
            _queuedAt = DiagnosticTrace.Start();
            DiagnosticId = _queuedAt == 0 ? 0 : Interlocked.Increment(ref _nextDiagnosticId);
        }
        private readonly long _queuedAt;
        private string Operation { get; }
        private string? FlushReason { get; }
        public long DiagnosticId { get; }
        public void Queued()
        {
            if (_queuedAt == 0) return;
            DiagnosticTrace.Log.StatisticsWork("queued", Operation, DiagnosticId, 0, 0, "");
            if (FlushReason is { } reason) DiagnosticTrace.Log.Flush("queued", reason, DiagnosticId, 0);
        }
        public long Started()
        {
            if (_queuedAt == 0) return 0;
            long started = Stopwatch.GetTimestamp();
            DiagnosticTrace.Log.StatisticsWork("start", Operation, DiagnosticId,
                Stopwatch.GetElapsedTime(_queuedAt, started).TotalMilliseconds, 0, "");
            return started;
        }
        public void Finished(long started)
        {
            if (started != 0) DiagnosticTrace.Log.StatisticsWork("finished", Operation, DiagnosticId,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, this is SampleWork sample ? sample.Snapshot.Processes.Count : 0, "");
        }
        public void Failed(Exception exception, long started)
        {
            if (_queuedAt != 0) DiagnosticTrace.Log.StatisticsWork("failed", Operation, DiagnosticId,
                started == 0 ? 0 : Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, exception.GetType().Name);
        }
        public void Rejected()
        {
            if (_queuedAt != 0) DiagnosticTrace.Log.StatisticsWork("rejected", Operation, DiagnosticId, 0, 0, "queueClosed");
        }
        public virtual void Execute() { }
        public virtual void Fail(Exception exception) { }
        public virtual bool IsCancellationRequested => false;
        public virtual void Cancel() { }
    }
    private long EstimatedPendingBytes() => Volatile.Read(ref _queuedBytes) + _pending.Count * 1600L +
        _dirtyCoverage.Count * 160L + _changedApplications.Count * 640L + _pending.Count(key => key.Key.Entity == SystemEntity) * 4096L;

    private sealed record SampleWork(MonitorSnapshot Snapshot) : Work("sample")
    {
        internal long EstimatedBytes { get; } = 1024L + Snapshot.Processes.Count * 512L + Snapshot.Accounting!.Processes.Count * 2048L;
    }
    private sealed record FlushWork() : Work("flush", "periodic");
    private sealed record RequestWork<T>(Func<T> Action, string Name, string? Reason, CancellationToken Token) : Work(Name, Reason)
    {
        public TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool IsCancellationRequested => Token.IsCancellationRequested;
        public override void Execute()
        {
            Token.ThrowIfCancellationRequested();
            Completion.TrySetResult(Action());
        }
        public override void Cancel() => Completion.TrySetCanceled(Token);
        public override void Fail(Exception exception) => Completion.TrySetException(exception);
    }
}
