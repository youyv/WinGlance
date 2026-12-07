using WinGlance.Core;

namespace WinGlance.App.Services;

/// <summary>UI-only grace values. Raw samples and accounting are never modified.</summary>
internal sealed class MetricPresentation
{
    private readonly Dictionary<StatisticMetric, (double Value, DateTimeOffset Time, long Frame)> _complete = [];
    private readonly Dictionary<StatisticMetric, double?> _values = [];
    private DateTimeOffset _time;
    private long _frame;
    public bool IsHolding { get; private set; }
    internal const string WarmingTooltip = "新子进程正在建立采样基线，暂显示最近完整值";
    public double? this[StatisticMetric metric] => _values.GetValueOrDefault(metric);

    public void Observe(SoftwareSample sample, DateTimeOffset time, double interval)
    {
        if (time < _time) _complete.Clear();
        if (time != _time) _frame++;
        _time = time;
        IsHolding = false;
        foreach (var metric in Enum.GetValues<StatisticMetric>())
        {
            var value = ProcessMetricAvailability.Value(sample, metric);
            if (value is { } valid && double.IsFinite(valid) && valid >= 0)
                _complete[metric] = (valid, time, _frame);
            else if (sample.Unavailable.GetValueOrDefault(metric) == UnavailableReason.MemberWarmingUp &&
                _complete.TryGetValue(metric, out var last) && _frame - last.Frame <= 2 &&
                double.IsFinite(interval) && interval > 0 && (time - last.Time).TotalSeconds <= 2 * interval + 0.000001)
            { value = last.Value; IsHolding = true; }
            else
            {
                value = null;
                // A permission/error gap must not later resurrect a stale pre-error value.
                if (sample.Unavailable.GetValueOrDefault(metric) != UnavailableReason.MemberWarmingUp) _complete.Remove(metric);
            }
            _values[metric] = value;
        }
    }
}
