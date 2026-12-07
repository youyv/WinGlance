using WinGlance.Core;
using WinGlance.Windows.Telemetry;

DiagnosticIsolation.Ensure();
if (args.Contains("--parent-target")) { Console.ReadLine(); return; }
static void Equal(object? actual, object? expected, string test)
{
    if (!Equals(actual, expected)) throw new Exception($"{test}: {actual} != {expected}");
    Console.WriteLine("PASS " + test);
}

DiskCounterAccountingTests.Run(Equal);
Equal(AccountingMath.CpuPercent(-1, 1, 8), null, "negative CPU counter delta is unavailable");
Equal(AccountingMath.CpuPercent(80000001, 1, 8), null, "CPU over capacity is unavailable");
Equal(AccountingMath.CpuPercent(80000000, 1, 8), 100d, "exact CPU capacity remains valid");
Equal(AccountingMath.CpuPercent(100000001, 1, 10), 100d, "CPU floating rounding tolerance clamps only epsilon");
Equal(AccountingMath.CpuPercent(100000002, 1, 10), null, "CPU beyond epsilon is rejected");
Equal(AccountingMath.CpuPercent(0, 1, 8), 0d, "idle CPU is a measured zero");
Equal(AccountingMath.CpuPercent(1, double.NaN, 8), null, "invalid CPU denominator is rejected");
Equal(AccountingMath.CpuPercent(1, 1, 0), null, "missing CPU capacity is rejected");

var map = new ProcessLifetimeMap();
var paths = new ProcessPathCache();
int pathQueries = 0;
string? PathQuery() { pathQueries++; return null; }
var pathIdentity = new ProcessIdentity(88, 100);
paths.Read(pathIdentity, 0, PathQuery); paths.Read(pathIdentity, .5, PathQuery);
Equal(pathQueries, 1, "failed path queries back off within a verified lifetime");
paths.Read(pathIdentity, 1, PathQuery); paths.Read(pathIdentity, 2, PathQuery);
Equal(pathQueries, 2, "failed path query retry delay increases");
Equal(paths.Read(pathIdentity, 3, () => "C:\\app.exe"), "C:\\app.exe", "path retry can recover");
Equal(paths.Read(pathIdentity, 100, () => throw new Exception("cached path queried again")), "C:\\app.exe", "verified successful path is reused");
paths.Read(new(88, 0), 3, PathQuery); paths.Read(new(88, 0), 3, PathQuery);
Equal(paths.Count, 1, "unverified PID-zero-start identities are never cached");
Equal(paths.Read(new(88, 101), 3, () => "C:\\replacement.exe"), "C:\\replacement.exe", "PID reuse has an independent path cache entry");
paths.Retain(new HashSet<ProcessIdentity>());
Equal(paths.Count, 0, "exited process paths are evicted");
var old = new ProcessIdentity(42, 100);
var next = new ProcessIdentity(42, 200);
map.ObserveSnapshot([old], 150);
Equal(map.Resolve(42, 99), null, "before process creation stays unassigned");
Equal(map.Resolve(42, 150), old, "existing snapshot process");

map.ObserveStart(42, 202, 2, next);
Equal(map.Resolve(42, 199), old, "late old event stays old generation");
Equal(map.Resolve(42, 201), next, "new traffic gets new generation");
map.ObserveStop(42, 190, 1);
Equal(map.Resolve(42, 195), null, "stopped old lifetime cannot receive traffic");
Equal(map.Resolve(42, 210), next, "late old stop cannot close new lifetime");

map.ObserveStart(42, 300, 3, null);
Equal(map.Resolve(42, 301), null, "unresolved new process fences previous generation");
map.ObserveSnapshot([next], 310);
Equal(map.Resolve(42, 301), null, "stale snapshot cannot resurrect old process");
var third = new ProcessIdentity(42, 299);
map.ObserveSnapshot([third], 315);
Equal(map.Resolve(42, 301), third, "exact creation time upgrades unknown generation");

map.ObserveStart(42, 400, 4, new ProcessIdentity(42, 500));
Equal(map.Resolve(42, 401), null, "delayed start opening replacement PID stays unknown");
map.Invalidate();
Equal(map.Resolve(42, 301), null, "event loss invalidates attribution");

var retained = new ProcessIdentity(44, 100);
map.ObserveSnapshot([retained], TimeSpan.FromSeconds(20).Ticks);
map.ObserveSnapshot([], TimeSpan.FromSeconds(36).Ticks);
Equal(map.Resolve(44, TimeSpan.FromSeconds(35).Ticks), null, "missing stop cannot retain stale ownership forever");
map.ObserveSnapshot([old], 150);
map.ObserveStart(42, 202, 2, next);
map.ObserveStop(42, 250, 2);
map.ObserveSnapshot([next], 260);
Equal(map.Resolve(42, 260), null, "snapshot cannot reopen a known stopped lifetime");

if (OperatingSystem.IsWindows())
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable path.");
    var start = new System.Diagnostics.ProcessStartInfo(executable)
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
    if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(ParentProcessLifetime).Assembly.Location);
    start.ArgumentList.Add("--parent-target");
    using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Unable to start controlled parent target.");
    try
    {
        long creation = child.StartTime.ToUniversalTime().Ticks;
        using var parent = ParentProcessLifetime.TryOpen(child.Id, creation);
        Equal(parent?.IsAlive, true, "verified parent handle tracks a live process");
        using var mismatched = ParentProcessLifetime.TryOpen(child.Id, creation + 1);
        Equal(mismatched, null, "mismatched parent creation time is rejected");
        Equal(ParentProcessLifetime.TryOpen(child.Id, 0), null, "missing parent identity is rejected");
        child.StandardInput.WriteLine();
        Equal(child.WaitForExit(5000), true, "controlled parent exits normally");
        Equal(parent!.IsAlive, false, "retained parent handle observes exit without reopening its PID");
        using var alreadyExited = ParentProcessLifetime.TryOpen(child.Id, creation);
        Equal(alreadyExited, null, "already exited parent is a normal unavailable lifetime");
        parent.Dispose();
        Equal(parent.IsAlive, false, "disposed parent lifetime remains unavailable");
    }
    finally
    {
        if (!child.HasExited) { child.StandardInput.Close(); child.WaitForExit(5000); }
    }
}
