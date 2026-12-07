using System.Diagnostics;
using System.Text;
using System.Text.Json;
using WinGlance.Core;

string directory = Environment.GetEnvironmentVariable("WINGLANCE_DIAGNOSTICS_DIR") ?? throw new InvalidOperationException("Set an isolated WINGLANCE_DIAGNOSTICS_DIR.");
if (!Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Diagnostics path must be absolute.");
Directory.CreateDirectory(directory);
var end = DateTimeOffset.UtcNow;
var rows = new List<ProcessSample>();
var accounting = new List<ProcessAccounting>();
for (int app = 0; app < 300; app++)
{
    var software = new SoftwareIdentity("application:" + app, "Application " + app, "app" + app, "C:\\Synthetic\\Application" + app + ".exe",
        "Synthetic Publisher", SoftwareCategory.Application, "Benchmark full identity", "C:\\Synthetic\\Icons\\" + app + ".png");
    for (int child = 0; child < 2; child++)
    {
        var identity = new ProcessIdentity(app * 2 + child + 100, end.AddMinutes(-1).UtcTicks);
        rows.Add(new(identity, software, .1, 1048576, 100, 10, 200, 20, new Dictionary<string, double> { ["luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D"] = .02 }, 0, 0));
        accounting.Add(new(identity, software, 1, Enum.GetValues<StatisticMetric>().ToDictionary(m => m,
            m => new MetricAccounting(1, 1, 1, StartUtc: end.AddSeconds(-1), EndUtc: end))));
    }
}
var snapshot = new MonitorSnapshot(end, 1, new(30, 10000000, 5000000, 10000, 1000, 20000, 2000, 12, "Fixture"), rows, new Dictionary<string, Capability>(), false)
{ Accounting = new(Guid.NewGuid(), 1, end.AddSeconds(-1), end, 1, accounting) };
using var memory = new MemoryStream();
using var oldWriter = new StreamWriter(memory, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
using var oldReader = new StreamReader(memory, Encoding.UTF8, false, 1024, true);
using var writer = new SnapshotPipeWriter();
using var reader = new SnapshotPipeReader();
var oldOptions = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
async Task<(int Bytes, int Rows)> RoundTrip(bool framed)
{
    memory.Position = 0; memory.SetLength(0);
    if (framed)
    {
        await writer.WriteAsync(memory, snapshot); memory.Position = 0;
        var decoded = await reader.ReadAsync(memory);
        return (reader.LastPayloadBytes, decoded!.Processes.Count);
    }
    oldReader.DiscardBufferedData();
    await oldWriter.WriteLineAsync(JsonSerializer.Serialize(snapshot, oldOptions));
    int bytes = checked((int)memory.Length) - 2;
    memory.Position = 0;
    var result = JsonSerializer.Deserialize<MonitorSnapshot>((await oldReader.ReadLineAsync())!);
    return (bytes, result!.Processes.Count);
}
for (int warm = 0; warm < 10; warm++) { await RoundTrip(false); await RoundTrip(true); }
var results = new List<object>();
for (int round = 1; round <= 5; round++)
foreach (bool framed in round % 2 == 0 ? new[] { true, false } : new[] { false, true })
{
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    long allocated = GC.GetTotalAllocatedBytes(true);
    var timer = Stopwatch.StartNew();
    int bytes = 0;
    for (int i = 0; i < 50; i++)
    { var result = await RoundTrip(framed); bytes = result.Bytes; if (result.Rows != 600) throw new InvalidDataException("Lost process rows"); }
    timer.Stop();
    results.Add(new { Round = round, Protocol = framed ? "UTF8-framed-sourcegen-dedup" : "UTF16-line-reflection", Frames = 50,
        PayloadBytes = bytes, RoundTripMillisecondsPerFrame = timer.Elapsed.TotalMilliseconds / 50,
        AllocatedBytesPerFrame = (GC.GetTotalAllocatedBytes(true) - allocated) / 50d });
}
await File.WriteAllTextAsync(Path.Combine(directory, "protocol-benchmark.json"), JsonSerializer.Serialize(new
{ Applications = 300, Processes = 600, WarmupPerProtocol = 10, Results = results,
    Scope = "In-memory stream round trips using production frame reader/writer versus the previous line protocol. Alternating order; includes serialization, framing, decoding and identity reconstruction; excludes kernel IPC scheduling." }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine("Protocol benchmark saved to " + directory);
