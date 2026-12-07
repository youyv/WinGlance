using WinGlance.Core;

namespace WinGlance.Windows.Identity;

internal static class StatisticsIdentity
{
    // Admission tables v1. Keys persist on disk, so membership cannot depend on observation order.
    private static readonly HashSet<string> UnverifiedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "git", "conhost", "cmd", "pwsh", "powershell", "rg", "where", "wsl", "svchost", "dotnet",
        "node", "python", "servicecoordinator", "makepri", "powercfg", "rundll32", "dllhost",
        "msedgewebview2", "wslhost", "taskhostw", "runtimebroker", "java", "pythonw", "csc", "msbuild"
    };
    private static readonly HashSet<string> ServiceGroups = new(StringComparer.Ordinal)
    {
        "AUDIOSRV", "BITS", "CRYPTSVC", "DHCP", "DNSCACHE", "EVENTLOG", "SCHEDULE", "SYSMAIN",
        "WUAUSERV", "WINMGMT", "DPS", "NLASVC", "RPCEPTMAPPER+RPCSS"
    };

    internal static SoftwareIdentity Bind(SoftwareIdentity live, SoftwareIdentity? previous, IReadOnlyList<HostedService>? proven)
    {
        if (previous?.StatisticsKey is not null)
            return live with { StatisticsKey = previous.StatisticsKey, StatisticsDisplayName = previous.StatisticsDisplayName };
        string name = Path.GetFileName(live.ProcessName).ToUpperInvariant();
        if (name.EndsWith(".EXE", StringComparison.Ordinal)) name = name[..^4];
        string key;
        string? display = null;
        if (live.Key.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
        {
            int index = live.Key.IndexOf(':', "package:".Length);
            key = index < 0 ? live.Key : "package:" + live.Key[(index + 1)..];
        }
        else if (live.FilePath is { } path && Path.IsPathFullyQualified(path))
        {
            path = IdentityPolicy.NormalizePath(path);
            if (!IdentityPolicy.IsSharedHost(name)) key = "file:" + path;
            else
            {
                key = "host:" + path;
                if (name == "SVCHOST" && proven is { Count: > 0 } &&
                    proven.All(service => service.Name.Length > 0 && service.Name.All(char.IsAsciiLetterOrDigit)))
                {
                    var services = string.Join("+", proven.Select(service => service.Name.ToUpperInvariant())
                        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                    if (ServiceGroups.Contains(services))
                    {
                        key = "service-host:" + path + ":" + services;
                        display = $"svchost（初始服务组 {services}）";
                    }
                }
            }
        }
        else
        {
            bool known = UnverifiedNames.Contains(name);
            key = "unverified-image:" + (known ? name : "@OTHER");
            display = known ? $"{name.ToLowerInvariant()}（路径未验证）" : "其他未验证路径短命进程";
        }
        return live with { StatisticsKey = key, StatisticsDisplayName = display };
    }
}
