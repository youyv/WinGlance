using WinGlance.App.Services;
using WinGlance.Core;

internal static class Batch1Regression
{
    internal static async Task Run(Action<bool, string> check)
    {
        var identity = new SoftwareIdentity("app", "App", "app", null, null, SoftwareCategory.Application, "test");
        var sample = new SoftwareSample("app", identity, [], 42, 10, 1, 1, 1, 1, 5, 0, 0);
        var time = DateTimeOffset.UtcNow;
        var values = new MetricPresentation();
        values.Observe(sample, time, 1);
        var gap = sample with { CpuPercent = null, Unavailable = new Dictionary<StatisticMetric, UnavailableReason> { [StatisticMetric.Cpu] = UnavailableReason.MemberWarmingUp } };
        values.Observe(gap, time.AddSeconds(1), 1);
        check(values[StatisticMetric.Cpu] == 42 && values.IsHolding && gap.CpuPercent is null, "UI holds a complete value without changing raw null");
        values.Observe(gap, time.AddSeconds(1), 1);
        values.Observe(gap, time.AddSeconds(2), 1);
        check(values[StatisticMetric.Cpu] == 42 && values.IsHolding, "UI rerenders do not consume the two-frame warmup grace");
        values.Observe(gap, time.AddSeconds(3), 1);
        check(values[StatisticMetric.Cpu] is null && !values.IsHolding, "Warmup grace expires after two sample cycles");
        values.Observe(sample, time.AddSeconds(4), 1);
        values.Observe(gap with { Unavailable = new Dictionary<StatisticMetric, UnavailableReason> { [StatisticMetric.Cpu] = UnavailableReason.PermissionRequired } }, time.AddSeconds(5), 1);
        check(values[StatisticMetric.Cpu] is null && !values.IsHolding, "Permission failures never display held values");
        values.Observe(gap, time.AddSeconds(6), 1);
        check(values[StatisticMetric.Cpu] is null, "A permission gap invalidates the previous complete value");
        values.Observe(sample, time.AddSeconds(7), 1);
        values.Observe(gap, time.AddSeconds(20), 1);
        check(values[StatisticMetric.Cpu] is null, "Hidden intervals cannot resurrect old warmup values");
        values.Observe(sample, time.AddSeconds(21), 1);
        values.Observe(gap, time, 1);
        check(values[StatisticMetric.Cpu] is null, "Clock rollback clears presentation history");

        if (!AppPaths.IsDiagnostic) return; // This native fixture may only own isolated named objects/logs.
        await Task.Run(() =>
        {
            using var started = new ManualResetEventSlim();
            int callbacks = 0;
            var instance = SingleInstance.Acquire() ?? throw new InvalidOperationException("Diagnostic owner already acquired");
            instance.Listen(() => { started.Set(); Thread.Sleep(80); Interlocked.Increment(ref callbacks); });
            bool secondWasBlocked = false;
            var otherThread = new Thread(() => { using var second = SingleInstance.Acquire(); secondWasBlocked = second is null; });
            otherThread.Start(); otherThread.Join();
            check(secondWasBlocked, "Second diagnostic instance signals the isolated owner");
            check(started.Wait(3000), "Activation callback started");
            instance.Dispose(); instance.Dispose();
            check(callbacks == 1, "Single-instance disposal drains in-flight callbacks and releases ownership once");
            using var reacquired = SingleInstance.Acquire();
            check(reacquired is not null, "The isolated mutex can be acquired again after disposal");
        });
        for (int i = 0; i < 12; i++) ErrorLog.Write("fixture", new string('界', 60 * 1024));
        string log = Path.Combine(AppPaths.DataDirectory, "app-error.log");
        check(new FileInfo(log).Length <= ErrorLog.MaximumBytes && new FileInfo(log + ".1").Length <= ErrorLog.MaximumBytes,
            "Exception log and its single backup remain bounded");
        ErrorLog.Write("fixture", "last-record");
        check(File.ReadAllText(log).Contains("last-record"), "Exception logging appends instead of replacing earlier errors");
    }
}
