using WinGlance.Core;

namespace WinGlance.Windows.Telemetry;

internal sealed class ProcessPathCache
{
    private sealed record Entry(string? Path, double RetryAt, int Failures);
    private readonly Dictionary<ProcessIdentity, Entry> _entries = [];
    internal int Count => _entries.Count;
    internal string? Read(ProcessIdentity identity, double nowSeconds, Func<string?> query)
    {
        if (identity.StartTimeUtcTicks <= 0) return query();
        _entries.TryGetValue(identity, out var previous);
        if (previous is not null && (previous.Path is not null || nowSeconds < previous.RetryAt)) return previous.Path;
        string? path = query();
        int failures = path is null ? Math.Min(6, (previous?.Failures ?? 0) + 1) : 0;
        if (_entries.Count < 4096 || previous is not null)
            _entries[identity] = new(path, nowSeconds + Math.Min(30, Math.Pow(2, failures - 1)), failures);
        return path;
    }
    internal void Retain(IReadOnlySet<ProcessIdentity> live)
    {
        foreach (var key in _entries.Keys.Where(key => !live.Contains(key)).ToArray()) _entries.Remove(key);
    }
}
