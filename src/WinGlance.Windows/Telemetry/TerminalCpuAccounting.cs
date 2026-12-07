using WinGlance.Core;

namespace WinGlance.Windows.Telemetry;

internal static class TerminalCpuAccounting
{
    internal static MetricAccounting? Measure(long creation, long exit, long kernel, long user,
        long continuousSince, long observedThrough, int processors, (long Start, long Cpu)? baseline, bool previouslyObserved)
    {
        if (creation <= 0 || exit < creation || exit > observedThrough || processors <= 0 ||
            kernel < 0 || user < 0 || kernel > long.MaxValue - user || previouslyObserved && baseline is null) return null;
        long start = baseline?.Start ?? creation;
        long total = kernel + user;
        long prior = baseline?.Cpu ?? 0;
        if (start < creation || start < continuousSince || start >= exit || prior < 0 || prior > total) return null;
        long delta = total - prior;
        double seconds = (exit - start) / (double)TimeSpan.TicksPerSecond;
        double percent = 100d * delta / (exit - start) / processors;
        // Kernel accounting granularity may exceed a very short wall interval. Retain the
        // measured integer delta even when it cannot support a physically meaningful rate.
        double? rate = percent <= 100.000001 ? Math.Min(100, percent) : null;
        return new(rate * seconds, rate.HasValue ? seconds : 0, rate, CpuTicksDelta: delta, IntervalSeconds: seconds,
            StartUtc: new(start, TimeSpan.Zero), EndUtc: new(exit, TimeSpan.Zero));
    }
}
