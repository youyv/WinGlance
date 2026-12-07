using Microsoft.Win32.SafeHandles;
using WinGlance.Core;

namespace WinGlance.App.Services;

internal static partial class IpHelperConnections
{
    internal static Task<EndpointSearchResult> SearchAsync(EndpointQuery query, IReadOnlyList<ProcessIdentity> identities, CancellationToken token) =>
        Task.Run(() => Search(query, identities, token), token);
    private static EndpointSearchResult Search(EndpointQuery query, IReadOnlyList<ProcessIdentity> identities, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long started = DiagnosticTrace.Start(), allocated = DiagnosticTrace.Allocated();
        var handles = new Dictionary<int, SafeProcessHandle>();
        var matches = new Dictionary<int, List<EndpointCandidate>>();
        var rejected = new HashSet<int>();
        var unavailable = new List<string>();
        bool limited = identities.Count > 32768;
        var targets = new Dictionary<int, ProcessIdentity>();
        foreach (var group in identities.Take(32768).Distinct().GroupBy(i => i.Pid))
        {
            token.ThrowIfCancellationRequested();
            if (group.Key <= 0 || group.Count() != 1 || group.First().StartTimeUtcTicks <= 0) rejected.Add(group.Key);
            else targets.Add(group.Key, group.First());
        }
        var budget = new EndpointWorkBudget();
        try
        {
            Read(GetExtendedTcpTable, "TCP4", EndpointProtocol.Tcp4);
            Read(GetExtendedTcpTable, "TCP6", EndpointProtocol.Tcp6);
            Read(GetExtendedUdpTable, "UDP4", EndpointProtocol.Udp4);
            Read(GetExtendedUdpTable, "UDP6", EndpointProtocol.Udp6);
            var result = new Dictionary<ProcessIdentity, IReadOnlyList<ProcessConnection>>();
            foreach (var (pid, candidates) in matches)
            {
                token.ThrowIfCancellationRequested();
                if (WaitForSingleObject(handles[pid], 0) != 258) { rejected.Add(pid); continue; }
                var identity = targets[pid];
                result[identity] = candidates.Order().Select(c => Materialize(c, identity)).ToArray();
            }
            return new(DateTimeOffset.Now, result, rejected.Count, unavailable, limited);
        }
        finally
        {
            foreach (var handle in handles.Values) handle.Dispose();
            DiagnosticTrace.End("app.endpointSearch", started, allocated, targets.Count);
        }
        void Read(NativeTable table, string label, EndpointProtocol protocol)
        {
            var status = ReadNativeTable(protocol, table, targets.ContainsKey, candidate =>
            {
                if (!query.Matches(candidate) || rejected.Contains(candidate.Pid)) return;
                if (!handles.ContainsKey(candidate.Pid))
                {
                    if (handles.Count >= 4096) { limited = true; return; }
                    var handle = OpenVerifiedProcess(targets[candidate.Pid]);
                    if (handle is null) { rejected.Add(candidate.Pid); return; }
                    handles[candidate.Pid] = handle; matches[candidate.Pid] = [];
                }
                var list = matches[candidate.Pid];
                // Bound row subtitles independently per process, so one busy PID cannot hide another application's hit.
                if (list.Count < 3 && !list.Contains(candidate)) list.Add(candidate);
            }, budget, token);
            if (status != EndpointTableStatus.Ready) unavailable.Add(label);
        }
    }
}
