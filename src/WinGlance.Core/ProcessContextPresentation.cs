namespace WinGlance.Core;

public static class ProcessContextPresentation
{
    public static string Describe(ProcessSample process)
    {
        if (process.Context is not { } context) return "";
        var parts = new List<string>();
        if (context.Services.Count > 0)
            parts.Add("服务: " + string.Join("、", context.Services.Select(s => string.IsNullOrWhiteSpace(s.DisplayName) || s.DisplayName == s.Name ? s.Name : $"{s.DisplayName} ({s.Name})")));
        if (context.Parent is { } parent) parts.Add($"宿主: {parent.Name} (PID {parent.Identity.Pid})");
        return string.Join(" · ", parts);
    }
    public static string Describe(SoftwareSample sample, ProcessSample? process = null) => process is not null ? Describe(process) :
        string.Join(" · ", sample.Processes.Select(Describe).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal));
    public static bool Matches(ProcessSample process, string query) => Describe(process).Contains(query, StringComparison.OrdinalIgnoreCase);
    public const string ServiceNotice = "共享宿主的资源为整个进程统计，不能拆分为单项服务的独立用量。";
}
