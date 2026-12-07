using System.Buffers.Binary;
using System.Text.Json;
using WinGlance.Core;

internal static class ProtocolRegression
{
    internal static async Task Run(Action<bool, string> check)
    {
        var identity = new SoftwareIdentity("same-key", "中文\nApplication", "app", "C:\\app.exe", "Publisher", SoftwareCategory.Application, "fixture");
        ProcessSample Make(int pid, SoftwareIdentity software) => new(new(pid, 100 + pid), software, null, 10, 0, 0, 0, 0, new Dictionary<string, double>(), 0, 0)
        {
            Unavailable = new Dictionary<StatisticMetric, UnavailableReason> { [StatisticMetric.Cpu] = UnavailableReason.WarmingUp },
            Context = new([new("Dnscache", "DNS Client")], new(new(1, 1), "Parent fixture"))
        };
        var processes = new[] { Make(10, identity), Make(11, identity with { }), Make(12, identity with { IconPath = "C:\\new.ico", DisplayName = "Resolved name" }) };
        var end = DateTimeOffset.UtcNow;
        var snapshot = new MonitorSnapshot(end, 1, new(1, 100, 50, 1, 1, 1, 1, 1, "网卡"), processes,
            new Dictionary<string, Capability> { ["cpu"] = new(MetricState.Ready, "ready") }, false)
        { Accounting = new(Guid.NewGuid(), 20, end.AddSeconds(-1), end, 1,
            processes.Select(p => new ProcessAccounting(p.Identity, p.Software, 1, new Dictionary<StatisticMetric, MetricAccounting>
            { [StatisticMetric.Cpu] = new(1, 1, 1, StartUtc: end.AddSeconds(-1), EndUtc: end) })).ToArray()) };
        var wire = SnapshotWire.From(snapshot);
        check(wire.Identities.Length == 2 && wire.Processes[0].Software == wire.Processes[1].Software &&
            wire.Accounting!.Processes[2].Software == wire.Processes[2].Software && wire.Processes[0].Software != wire.Processes[2].Software,
            "Wire identities deduplicate all fields across live and accounting while preserving resolved metadata");
        using var encoded = new MemoryStream();
        using var writer = new SnapshotPipeWriter();
        await writer.WriteAsync(encoded, snapshot);
        await writer.WriteAsync(encoded, snapshot with { Accounting = snapshot.Accounting! with { Sequence = 21 } });
        using var fragmented = new FragmentedStream(encoded.ToArray());
        using var reader = new SnapshotPipeReader();
        var first = (await reader.ReadAsync(fragmented))!;
        var second = (await reader.ReadAsync(fragmented))!;
        check(first.Processes[0].Software == identity && first.Processes[2].Software.DisplayName == "Resolved name" &&
            first.Processes[0].CpuPercent is null && first.Processes[0].Unavailable[StatisticMetric.Cpu] == UnavailableReason.WarmingUp,
            "Fragmented UTF-8 framing preserves text, nulls and metric reasons");
        check(first.Accounting!.CollectorRunId == snapshot.Accounting!.CollectorRunId && first.Accounting.Sequence == 20 && second.Accounting!.Sequence == 21,
            "Framing retains run identity, accounting windows and sequence order");
        check(first.Processes[0].Context?.Services.Single().Name == "Dnscache" && first.Processes[0].Context?.Parent?.Name == "Parent fixture" &&
            first.Processes[0].Software.Key == identity.Key, "Read-only service/parent context survives IPC without modifying group keys");
        check(await reader.ReadAsync(fragmented) is null, "EOF between frames is clean");
        foreach (int length in new[] { 0, -1, SnapshotPipeWriter.MaximumFrameBytes + 1 })
        {
            var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, length);
            await Reject(header, "Invalid frame length is rejected before payload allocation: " + length);
        }
        await Reject([1, 2], "Truncated frame header is rejected");
        await Reject(encoded.ToArray()[..12], "Truncated frame body is rejected");
        foreach (var malformed in new[] { wire with { Version = 999 }, wire with { Processes = [wire.Processes[0] with { Software = 99 }] } })
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(malformed, SnapshotJsonContext.Default.SnapshotWire);
            using var stream = new MemoryStream();
            await writer.WriteEncodedAsync(stream, payload);
            await Reject(stream.ToArray(), "Unknown version or dangling software reference is rejected");
        }
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            bool cancelled = false;
            try { await reader.ReadAsync(new MemoryStream(encoded.ToArray()), cancellation.Token); } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "Pending frame reads honor cancellation");
        }
        bool oversized = false;
        try { writer.Encode(snapshot with { System = snapshot.System with { NetworkInterface = new string('x', SnapshotPipeWriter.MaximumFrameBytes) } }); }
        catch (InvalidDataException) { oversized = true; }
        check(oversized, "Outbound frame buffers also enforce the 16 MiB hard limit");
        async Task Reject(byte[] bytes, string message)
        {
            bool rejected = false;
            try { using var input = new FragmentedStream(bytes); await reader.ReadAsync(input); }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException) { rejected = true; }
            check(rejected, message);
        }
    }
    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], token);
    }
}
