using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace WinGlance.Statistics;

internal sealed class StatisticsIcons(string directory) : IDisposable
{
    private readonly record struct SourceVersion(string Path, long Length, long Modified);
    private sealed record Copy(string Destination, DateTimeOffset Checked);
    private readonly Dictionary<string, SourceVersion> _latest = new(StringComparer.Ordinal);
    private readonly Dictionary<SourceVersion, Copy> _versions = [];
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _invalid = new(StringComparer.Ordinal);
    private int _rescan;
    internal long Copies { get; private set; }

    internal string? Resolve(string source, DateTimeOffset now)
    {
        string path = Path.GetFullPath(source);
        string parent = Path.GetDirectoryName(path)!;
        if (Interlocked.Exchange(ref _rescan, 0) != 0) { _versions.Clear(); _latest.Clear(); }
        if (!_invalid.TryRemove(path, out _) && _latest.TryGetValue(path, out var version) &&
            _versions.TryGetValue(version, out var cached) && (_watchers.ContainsKey(parent) ||
            now >= cached.Checked && now - cached.Checked < TimeSpan.FromMinutes(10))) return cached.Destination;
        if (IsReparsePath(Path.GetDirectoryName(directory)!) || IsReparsePath(path)) return null;
        Directory.CreateDirectory(directory);
        if (IsReparsePath(directory)) return null;
        Watch(parent);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        string digest = Convert.ToHexString(SHA256.HashData(input));
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path + "|" + digest))) + ".png";
        string destination = Path.Combine(directory, name);
        if (!File.Exists(destination))
        {
            string temporary = Path.Combine(directory, ".copy-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                input.Position = 0;
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                File.Move(temporary, destination);
                Copies++;
            }
            finally { File.Delete(temporary); }
        }
        if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0) return null;
        if (_versions.Count >= 4096) { _versions.Clear(); _latest.Clear(); }
        if (_latest.TryGetValue(path, out var old)) _versions.Remove(old);
        version = new(path, input.Length, File.GetLastWriteTimeUtc(path).Ticks);
        _latest[path] = version;
        _versions[version] = new(destination, now);
        return destination;
    }

    internal static bool IsReparsePath(string path)
    {
        var parts = new Stack<string>();
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current)) parts.Push(current);
        return parts.Any(part => (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0);
    }

    private void Watch(string parent)
    {
        if (_watchers.ContainsKey(parent) || _watchers.Count >= 64) return;
        var watcher = new FileSystemWatcher(parent, "*.png")
        { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime };
        void Invalidate(string path)
        {
            if (_invalid.Count >= 4096) { _invalid.Clear(); Interlocked.Exchange(ref _rescan, 1); }
            _invalid[path] = 0;
        }
        watcher.Created += (_, e) => Invalidate(e.FullPath);
        watcher.Deleted += (_, e) => Invalidate(e.FullPath);
        watcher.Changed += (_, e) => Invalidate(e.FullPath);
        watcher.Renamed += (_, e) => { Invalidate(e.OldFullPath); Invalidate(e.FullPath); };
        watcher.Error += (_, _) => Interlocked.Exchange(ref _rescan, 1);
        _watchers.Add(parent, watcher);
        watcher.EnableRaisingEvents = true;
    }

    internal void ForgetDestination(string destination)
    {
        foreach (var key in _versions.Where(pair => pair.Value.Destination == destination).Select(pair => pair.Key).ToArray())
        { _versions.Remove(key); _latest.Remove(key.Path); }
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers.Values) watcher.Dispose();
    }
}
