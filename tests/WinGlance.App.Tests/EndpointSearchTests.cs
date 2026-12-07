using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using WinGlance.App.Services;
using WinGlance.Core;

internal static class EndpointSearchTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        EndpointQuery Parse(string text) { check(EndpointQuery.TryParse(text, out var query), "endpoint syntax parses: " + text); return query!; }
        foreach (string text in new[] { ":8080", "port:3000", "TCP:443", "udp:5353", "127.0.0.1:5387", "[::1]:8080", "::1", "fe80::1%12", "192.168.1.5" }) Parse(text);
        foreach (string text in new[] { "8080", "PowerToys", "C:\\Apps\\x.exe", ":-1", "port:65536", "[::1]:x", "127.1", "udp:" })
            check(!EndpointQuery.TryParse(text, out _), "ordinary text or invalid endpoint is not misclassified: " + text);
        var tcp = new EndpointCandidate(0, 0x7f000001, 0, 0x01020304, 0, 0, 42, 5, 8080, 443, EndpointProtocol.Tcp4);
        check(Parse("tcp:443").Matches(tcp) && Parse("127.0.0.1:8080").Matches(tcp) && !Parse("127.0.0.1:443").Matches(tcp),
            "address and port must match the same TCP endpoint");
        var udp = tcp with { Protocol = EndpointProtocol.Udp4 };
        check(!Parse(":443").Matches(udp) && Parse("udp:8080").Matches(udp) && !Parse("tcp:8080").Matches(udp), "UDP never fabricates remote matches");
        var scoped = tcp with { LocalHigh = 0xfe80000000000000, LocalLow = 1, LocalScope = 12, Protocol = EndpointProtocol.Udp6 };
        check(Parse("fe80::1%12").Matches(scoped) && !Parse("fe80::1%13").Matches(scoped) && Parse("fe80::1").Matches(scoped),
            "IPv6 explicitly supplied scope IDs are preserved");
        check(Parse("::ffff:127.0.0.1").Matches(tcp), "IPv4-mapped IPv6 queries normalize consistently");
        int reads = 0;
        using (var search = new EndpointSearch((_, _, _) => { reads++; return Task.FromResult(Empty()); }, TimeSpan.FromMilliseconds(50)))
        {
            var pending = search.QueryAsync(Parse(":1000"), []); search.Cancel();
            check(await pending is null && reads == 0, "cancelled debounce does not call native tables");
        }
        var first = new TaskCompletionSource<EndpointSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<EndpointSearchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var search = new EndpointSearch((query, _, _) => { Interlocked.Increment(ref reads); return query.Port == 1 ? first.Task : second.Task; }, TimeSpan.Zero))
        {
            var old = search.QueryAsync(Parse(":1"), []);
            var current = search.QueryAsync(Parse(":2"), []);
            first.SetResult(Empty()); second.SetResult(Empty());
            check(await old is null && await current is not null, "superseded results are discarded even if the reader ignores cancellation");
            search.Dispose();
            check(await search.QueryAsync(Parse(":3"), []) is null, "disposed search cannot publish a later result");
        }
        if (OperatingSystem.IsWindows()) await Native(check);
    }
    private static EndpointSearchResult Empty() => new(DateTimeOffset.UtcNow, new Dictionary<ProcessIdentity, IReadOnlyList<ProcessConnection>>(), 0, [], false);
    private static async Task Native(Action<bool, string> check)
    {
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks);
        using var tcp4 = new TcpListener(IPAddress.Loopback, 0); tcp4.Start();
        using var client4 = new TcpClient(AddressFamily.InterNetwork);
        await client4.ConnectAsync((IPEndPoint)tcp4.LocalEndpoint);
        using var accepted4 = await tcp4.AcceptTcpClientAsync();
        using var udp4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var measurements = new List<object>();
        async Task<EndpointSearchResult> Search(string text, IReadOnlyList<ProcessIdentity>? targets = null)
        {
            if (!EndpointQuery.TryParse(text, out var query)) throw new InvalidOperationException(text);
            var timer = Stopwatch.StartNew();
            var result = await IpHelperConnections.SearchAsync(query!, targets ?? [identity], CancellationToken.None);
            measurements.Add(new { Query = text, Milliseconds = timer.Elapsed.TotalMilliseconds, Hits = result.Matches.Count, result.UnverifiedProcesses, result.Limited, result.UnavailableTables });
            return result;
        }
        var tcp = await Search(tcp4.LocalEndpoint.ToString()!);
        check(tcp.Matches.TryGetValue(identity, out var tcpRows) && tcpRows.Any(c => c.State == "监听") && tcpRows.Any(c => c.RemoteEndpoint == tcp4.LocalEndpoint.ToString()),
            "instant search finds both native TCP4 listener and remote endpoint");
        string udpPort = ((IPEndPoint)udp4.Client.LocalEndPoint!).Port.ToString();
        var udp = await Search("udp:" + udpPort);
        check(udp.Matches[identity].All(c => c.Protocol == "UDP4" && c.RemoteEndpoint is null), "instant UDP4 search returns local bindings only");
        var identities = Enumerable.Range(0, 600).Select(i => new ProcessIdentity(1000000 + i, 123)).Append(identity).ToArray();
        check((await Search("udp:" + udpPort, identities)).Matches.ContainsKey(identity), "global endpoint search is not limited to the first 512 displayed processes");
        check((await Search("udp:" + udpPort, [identity with { StartTimeUtcTicks = identity.StartTimeUtcTicks + 1 }])).Matches.Count == 0,
            "native endpoint search rejects PID reuse with a mismatched creation time");
        if (Socket.OSSupportsIPv6)
        {
            using var tcp6 = new TcpListener(IPAddress.IPv6Loopback, 0); tcp6.Start();
            using var client6 = new TcpClient(AddressFamily.InterNetworkV6);
            await client6.ConnectAsync((IPEndPoint)tcp6.LocalEndpoint);
            using var accepted6 = await tcp6.AcceptTcpClientAsync();
            using var udp6 = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            var v6 = await Search(tcp6.LocalEndpoint.ToString()!);
            check(v6.Matches[identity].Any(c => c.Protocol == "TCP6" && c.State == "监听"), "instant search finds bracketed IPv6 TCP listener");
            v6 = await Search(udp6.Client.LocalEndPoint!.ToString()!);
            check(v6.Matches[identity].Any(c => c.Protocol == "UDP6" && c.RemoteEndpoint is null), "instant search finds real IPv6 UDP binding");
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        bool wasCancelled = false;
        EndpointQuery.TryParse(":1", out var cancelledQuery);
        try { await IpHelperConnections.SearchAsync(cancelledQuery!, [identity], cancelled.Token); }
        catch (OperationCanceledException) { wasCancelled = true; }
        check(wasCancelled, "cancelled native endpoint search returns without enumeration");
        if (AppPaths.IsDiagnostic)
            await File.WriteAllTextAsync(Path.Combine(AppPaths.DataDirectory, "batch4-native.json"), System.Text.Json.JsonSerializer.Serialize(new
            { Target = identity, Queries = measurements, Scope = "Owned loopback sockets; sequential cold native table queries, no debounce included." }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
