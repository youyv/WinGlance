namespace WinGlance.Core;

public enum UnavailableReason { None, WarmingUp, MemberWarmingUp, PermissionRequired, Unsupported, Error }

public static class ProcessMetricAvailability
{
    public static IReadOnlyDictionary<StatisticMetric, UnavailableReason> Create(double? cpu, bool cpuReadable,
        bool verified, bool cpuBaseline, bool observed, MetricState traffic, MetricState gpu, bool gpuInvalid,
        MetricState memory = MetricState.Ready, MetricState gpuMemory = MetricState.Ready)
    {
        var result = new Dictionary<StatisticMetric, UnavailableReason>();
        if (cpu is null) result[StatisticMetric.Cpu] = !verified || !cpuReadable ? UnavailableReason.PermissionRequired :
            !cpuBaseline && !observed ? UnavailableReason.WarmingUp : UnavailableReason.Error;
        var trafficReason = !verified ? UnavailableReason.PermissionRequired : traffic != MetricState.Ready
            ? FromState(traffic) : !observed ? UnavailableReason.WarmingUp : UnavailableReason.None;
        foreach (var metric in new[] { StatisticMetric.Download, StatisticMetric.Upload, StatisticMetric.DiskRead, StatisticMetric.DiskWrite })
            if (trafficReason != UnavailableReason.None) result[metric] = trafficReason;
        if (gpuInvalid || gpu != MetricState.Ready) result[StatisticMetric.Gpu] = gpuInvalid ? UnavailableReason.Error : FromState(gpu);
        if (memory != MetricState.Ready) result[StatisticMetric.Memory] = FromState(memory);
        if (gpuMemory != MetricState.Ready)
        {
            result[StatisticMetric.DedicatedGpuMemory] = FromState(gpuMemory);
            result[StatisticMetric.SharedGpuMemory] = FromState(gpuMemory);
        }
        return result;
    }

    public static UnavailableReason FromState(MetricState state) => state switch
    {
        MetricState.Ready => UnavailableReason.None,
        MetricState.WarmingUp => UnavailableReason.WarmingUp,
        MetricState.PermissionRequired => UnavailableReason.PermissionRequired,
        MetricState.Unsupported => UnavailableReason.Unsupported,
        _ => UnavailableReason.Error
    };

    public static double? Value(ProcessSample p, StatisticMetric metric) => metric switch
    {
        StatisticMetric.Cpu => p.CpuPercent, StatisticMetric.Memory => p.PrivateWorkingSetBytes,
        StatisticMetric.Download => p.DownloadBytesPerSecond, StatisticMetric.Upload => p.UploadBytesPerSecond,
        StatisticMetric.DiskRead => p.DiskReadBytesPerSecond, StatisticMetric.DiskWrite => p.DiskWriteBytesPerSecond,
        StatisticMetric.DedicatedGpuMemory => p.DedicatedGpuBytes, StatisticMetric.SharedGpuMemory => p.SharedGpuBytes,
        StatisticMetric.Gpu => p.GpuState == MetricState.Ready && p.GpuEngines.Values.All(v => double.IsFinite(v) && v >= -0.000001)
            ? (p.GpuEngines.Count == 0 ? 0 : p.GpuEngines.Values.Max()) : null,
        _ => null
    };

    public static double? Value(SoftwareSample s, StatisticMetric metric) => metric switch
    {
        StatisticMetric.Cpu => s.CpuPercent, StatisticMetric.Memory => s.PrivateWorkingSetBytes,
        StatisticMetric.Download => s.DownloadBytesPerSecond, StatisticMetric.Upload => s.UploadBytesPerSecond,
        StatisticMetric.DiskRead => s.DiskReadBytesPerSecond, StatisticMetric.DiskWrite => s.DiskWriteBytesPerSecond,
        StatisticMetric.Gpu => s.GpuPercent, StatisticMetric.DedicatedGpuMemory => s.DedicatedGpuBytes,
        StatisticMetric.SharedGpuMemory => s.SharedGpuBytes, _ => null
    };
}
