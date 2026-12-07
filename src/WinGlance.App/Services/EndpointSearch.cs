using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using WinGlance.Core;

namespace WinGlance.App.Services;

internal sealed record EndpointQuery(ushort? Port, IPAddress? Address, string? Transport)
{
    internal static bool TryParse(string text, out EndpointQuery? query)
    {
        query = null;
        text = text.Trim();
        if (text.Length == 0 || text.Length > 256) return false;
        foreach (string prefix in new[] { "port:", "tcp:", "udp:", ":" })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !PortNumber(text[prefix.Length..], out ushort port)) continue;
            query = new(port, null, prefix is "tcp:" ? "TCP" : prefix is "udp:" ? "UDP" : null);
            return true;
        }
        if (text[0] == '[')
        {
            int close = text.IndexOf(']');
            if (close < 0 || !IPAddress.TryParse(text[1..close], out var address) || address.AddressFamily != AddressFamily.InterNetworkV6) return false;
            if (close == text.Length - 1) { query = new(null, address, null); return true; }
            if (text.Length <= close + 2 || text[close + 1] != ':' || !PortNumber(text[(close + 2)..], out ushort port)) return false;
            query = new(port, address, null); return true;
        }
        // A bare decimal is still a process-ID query; IPv4 shorthand is deliberately not accepted.
        if ((text.Contains(':') || text.Count(c => c == '.') == 3) && IPAddress.TryParse(text, out var pure))
        { query = new(null, pure, null); return true; }
        int colon = text.LastIndexOf(':');
        if (colon > 0 && text[..colon].Count(c => c == '.') == 3 &&
            IPAddress.TryParse(text[..colon], out var ipv4) && ipv4.AddressFamily == AddressFamily.InterNetwork &&
            PortNumber(text[(colon + 1)..], out ushort endpointPort))
        { query = new(endpointPort, ipv4, null); return true; }
        return false;
    }
    private static bool PortNumber(string text, out ushort port) => ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port);
    internal bool Matches(EndpointCandidate candidate)
    {
        bool tcp = candidate.Protocol is EndpointProtocol.Tcp4 or EndpointProtocol.Tcp6;
        if (Transport == "TCP" && !tcp || Transport == "UDP" && tcp) return false;
        return Match(candidate.LocalHigh, candidate.LocalLow, candidate.LocalScope, candidate.LocalPort, candidate.IsIPv6) ||
            candidate.HasRemote && Match(candidate.RemoteHigh, candidate.RemoteLow, candidate.RemoteScope, candidate.RemotePort, candidate.IsIPv6);
    }
    private bool Match(ulong high, ulong low, uint scope, ushort port, bool ipv6)
    {
        if (Port is { } expectedPort && port != expectedPort) return false;
        if (Address is null) return true;
        var address = Address.IsIPv4MappedToIPv6 ? Address.MapToIPv4() : Address;
        if (ipv6 && high == 0 && (low >> 32) == 0xffff) { ipv6 = false; low &= uint.MaxValue; }
        bool addressV6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        if (ipv6 != addressV6) return false;
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out _)) return false;
        if (!ipv6) return low == BinaryPrimitives.ReadUInt32BigEndian(bytes);
        return high == BinaryPrimitives.ReadUInt64BigEndian(bytes) && low == BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]) &&
            (address.ScopeId == 0 || address.ScopeId == scope);
    }
}

internal sealed record EndpointSearchResult(DateTimeOffset ObservedAt,
    IReadOnlyDictionary<ProcessIdentity, IReadOnlyList<ProcessConnection>> Matches,
    int UnverifiedProcesses, IReadOnlyList<string> UnavailableTables, bool Limited)
{
    internal string Description => $"端点查询 · {ObservedAt.LocalDateTime:HH:mm:ss} · {Matches.Count} 个进程" +
        (UnverifiedProcesses > 0 ? $" · {UnverifiedProcesses} 个身份未验证" : "") +
        (UnavailableTables.Count > 0 ? " · 部分协议表不可用" : "") + (Limited ? " · 查询达到上限" : "");
}

/// <summary>Debounce and generation fencing also discard a reader that ignores cancellation.</summary>
internal sealed class EndpointSearch : IDisposable
{
    private readonly Func<EndpointQuery, IReadOnlyList<ProcessIdentity>, CancellationToken, Task<EndpointSearchResult>> _read;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private CancellationTokenSource? _pending;
    private long _generation;
    private bool _disposed;
    internal EndpointSearch() : this(IpHelperConnections.SearchAsync, TimeSpan.FromMilliseconds(250)) { }
    internal EndpointSearch(Func<EndpointQuery, IReadOnlyList<ProcessIdentity>, CancellationToken, Task<EndpointSearchResult>> read, TimeSpan debounce)
    { _read = read; _debounce = debounce; }
    internal async Task<EndpointSearchResult?> QueryAsync(EndpointQuery query, IReadOnlyList<ProcessIdentity> identities)
    {
        CancellationTokenSource cancellation;
        long generation;
        lock (_gate)
        {
            if (_disposed) return null;
            _pending?.Cancel();
            _pending = cancellation = new(); generation = ++_generation;
        }
        try
        {
            await Task.Delay(_debounce, cancellation.Token).ConfigureAwait(false);
            var result = await _read(query, identities, cancellation.Token).ConfigureAwait(false);
            lock (_gate) return !_disposed && generation == _generation && !cancellation.IsCancellationRequested ? result : null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
        finally
        {
            lock (_gate) { if (ReferenceEquals(_pending, cancellation)) _pending = null; }
            cancellation.Dispose();
        }
    }
    internal void Cancel() { lock (_gate) { _generation++; _pending?.Cancel(); } }
    public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _generation++; _pending?.Cancel(); } }
}
