using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WinGlance.Core;

namespace WinGlance.Windows.Identity;

internal static class ParentProcessReader
{
    internal sealed record Entry(int ParentPid, string Name);
    // A verified child's parent lifetime never changes. Snapshot failures may be retried,
    // but a cached relation must never be rebound to a new owner of the parent's PID.
    internal sealed class Cache(
        Func<ProcessIdentity, IReadOnlyDictionary<int, Entry>, long, ParentProcessContext?>? query = null,
        int capacity = 4096)
    {
        private sealed record Cached(ParentProcessContext? Parent, long SnapshotUtcTicks);
        private readonly Dictionary<ProcessIdentity, Cached> _entries = [];
        private readonly Func<ProcessIdentity, IReadOnlyDictionary<int, Entry>, long, ParentProcessContext?> _query = query ?? Resolve;
        internal int Count => _entries.Count;

        internal ParentProcessContext? Read(ProcessIdentity child, IReadOnlyDictionary<int, Entry> snapshot,
            long capturedUtcTicks, IReadOnlySet<ProcessIdentity>? live)
        {
            if (child.StartTimeUtcTicks <= 0 || (live is not null && !live.Contains(child))) return null;
            if (!_entries.TryGetValue(child, out var cached) ||
                (cached.Parent is null && cached.SnapshotUtcTicks != capturedUtcTicks))
            {
                var parent = _query(child, snapshot, capturedUtcTicks);
                cached = new(parent, capturedUtcTicks);
                if (_entries.Count < capacity || _entries.ContainsKey(child)) _entries[child] = cached;
            }
            if (cached.Parent is not { } context) return null;
            // The sampler supplies this frame's creation-time-verified identities. Direct
            // callers without a frame still revalidate only the cached parent, never the child.
            return (live?.Contains(context.Identity) ?? IsLive(context.Identity)) ? context : null;
        }

        internal void Retain(IReadOnlySet<ProcessIdentity> live)
        {
            foreach (var child in _entries.Keys.Where(child => !live.Contains(child)).ToArray()) _entries.Remove(child);
        }
        internal void Clear() => _entries.Clear();
    }

    internal static Dictionary<int, Entry> Read()
    {
        var result = new Dictionary<int, Entry>();
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return result;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), Executable = "" };
        if (!Process32First(snapshot, ref entry)) return result;
        do
        {
            if (entry.Pid is > 0 and <= int.MaxValue && entry.ParentPid <= int.MaxValue)
                result[(int)entry.Pid] = new((int)entry.ParentPid, Path.GetFileNameWithoutExtension(entry.Executable));
        } while (Process32Next(snapshot, ref entry));
        return result;
    }

    internal static ParentProcessContext? Resolve(ProcessIdentity child, IReadOnlyDictionary<int, Entry> entries, long capturedUtcTicks)
    {
        if (child.StartTimeUtcTicks <= 0 || child.StartTimeUtcTicks > capturedUtcTicks ||
            !entries.TryGetValue(child.Pid, out var relation) || relation.ParentPid <= 0 || relation.ParentPid == child.Pid ||
            !entries.TryGetValue(relation.ParentPid, out var parentEntry)) return null;
        using var childHandle = OpenProcess(0x1000, false, child.Pid);
        if (!TryReadLive(childHandle, out long childStart) || childStart != child.StartTimeUtcTicks) return null;
        using var parent = OpenProcess(0x1000, false, relation.ParentPid);
        if (!TryReadLive(parent, out long parentStart) || parentStart > childStart) return null;
        return new(new(relation.ParentPid, parentStart), parentEntry.Name);
    }

    private static bool IsLive(ProcessIdentity identity)
    {
        using var handle = OpenProcess(0x1000, false, identity.Pid);
        return TryReadLive(handle, out long started) && started == identity.StartTimeUtcTicks;
    }

    internal static ProcessIdentity? LiveGeneration(int pid)
    {
        using var handle = OpenProcess(0x1000, false, pid);
        return TryReadLive(handle, out long started) ? new(pid, started) : null;
    }

    private static bool TryReadLive(SafeProcessHandle handle, out long start)
    {
        start = 0;
        if (handle.IsInvalid || !GetProcessTimes(handle, out long creation, out long exit, out _, out _) || creation <= 0 || exit != 0) return false;
        start = DateTime.FromFileTimeUtc(creation).Ticks;
        return true;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ProcessEntry
    {
        public uint Size, Usage, Pid;
        public nuint DefaultHeapId;
        public uint ModuleId, Threads, ParentPid;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
}
