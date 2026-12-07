using System.Runtime.InteropServices;
using System.Text;

namespace WinGlance.Windows.Telemetry;

internal sealed class VolumeDevicePaths
{
    private readonly List<(string Device, string Mount)> _mounts = [];
    private long _refreshAfter;

    internal string? Translate(string native)
    {
        if (Environment.TickCount64 >= _refreshAfter)
        {
            _refreshAfter = Environment.TickCount64 + 60000;
            _mounts.Clear();
            var volume = new StringBuilder(1024);
            nint search = FindFirstVolumeW(volume, volume.Capacity);
            if (search != -1)
            {
                try
                {
                    do
                    {
                        string name = volume.ToString();
                        if (!name.StartsWith(@"\\?\", StringComparison.Ordinal)) continue;
                        var device = new StringBuilder(32768);
                        if (QueryDosDeviceW(name[4..].TrimEnd('\\'), device, device.Capacity) == 0) continue;
                        var mounts = new char[32768];
                        if (!GetVolumePathNamesForVolumeNameW(name, mounts, mounts.Length, out _)) continue;
                        var mount = new string(mounts).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                            .OrderBy(path => path.Length).ThenBy(path => path, StringComparer.Ordinal).FirstOrDefault();
                        if (mount is not null) _mounts.Add((device.ToString(), mount));
                    } while (FindNextVolumeW(search, volume, volume.Capacity));
                }
                finally { FindVolumeClose(search); }
            }
        }
        return Match(native, _mounts);
    }

    internal static string? Match(string path, IEnumerable<(string Device, string Mount)> mounts)
    {
        foreach (var (device, mount) in mounts.OrderByDescending(item => item.Device.Length))
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase) && path.Length > device.Length &&
                path[device.Length] == '\\') return mount.TrimEnd('\\') + path[device.Length..];
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindFirstVolumeW(StringBuilder name, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool FindNextVolumeW(nint handle, StringBuilder name, int length);
    [DllImport("kernel32.dll")] private static extern bool FindVolumeClose(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int QueryDosDeviceW(string name, StringBuilder device, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] paths, int length, out int needed);
}
