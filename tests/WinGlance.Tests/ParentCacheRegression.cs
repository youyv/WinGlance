using WinGlance.Core;
using WinGlance.Windows.Identity;

internal static class ParentCacheRegression
{
    internal static void Run(Action<bool, string> check)
    {
        var child = new ProcessIdentity(20, 200);
        var parent = new ProcessIdentity(10, 100);
        var expected = new ParentProcessContext(parent, "parent");
        IReadOnlyDictionary<int, ParentProcessReader.Entry> snapshot = new Dictionary<int, ParentProcessReader.Entry>();
        var live = new HashSet<ProcessIdentity> { child, parent };
        int queries = 0;
        var cache = new ParentProcessReader.Cache((_, _, _) => { queries++; return expected; }, 2);
        check(cache.Read(child, snapshot, 300, live) == expected, "Parent cache returns the initially verified relation");
        check(cache.Read(child, snapshot, 300, live) == expected && queries == 1,
            "Parent cache hit performs no repeated native child/parent query");
        check(cache.Read(child, snapshot, 400, live) == expected && queries == 1,
            "Verified parent relation survives service snapshot refresh without reopening child");
        live.Remove(parent);
        check(cache.Read(child, snapshot, 400, live) is null && queries == 1,
            "Parent exit immediately hides the cached relation using current live identities");
        live.Add(parent with { StartTimeUtcTicks = 350 });
        check(cache.Read(child, snapshot, 500, live) is null && queries == 1,
            "Reused parent PID cannot replace an already verified parent lifetime");
        var replacementChild = child with { StartTimeUtcTicks = 450 };
        var replacementParent = new ProcessIdentity(11, 150);
        live.Remove(child); live.Add(replacementChild); live.Add(replacementParent);
        expected = new(replacementParent, "replacement parent");
        cache.Retain(live);
        check(cache.Count == 0 && cache.Read(child, snapshot, 500, live) is null,
            "Exited child entries are evicted and stale children cannot resolve context");
        check(cache.Read(replacementChild, snapshot, 500, live) == expected && queries == 2,
            "Reused child PID must establish its own parent lifetime");
        int before = queries, count = cache.Count;
        check(cache.Read(new(30, 0), snapshot, 500, null) is null &&
            cache.Read(new(30, -1), snapshot, 500, null) is null && cache.Count == count && queries == before,
            "Unknown and invalid child creation times never enter the parent cache or native query");

        queries = 0;
        var unavailable = new ParentProcessReader.Cache((_, _, _) => { queries++; return null; }, 2);
        check(unavailable.Read(replacementChild, snapshot, 500, live) is null &&
            unavailable.Read(replacementChild, snapshot, 500, live) is null && queries == 1,
            "Unreadable or absent parent is queried once per service snapshot");
        unavailable.Read(replacementChild, snapshot, 600, live);
        check(queries == 2, "Unavailable parent is retried after service snapshot refresh");
        var second = new ProcessIdentity(31, 300); var third = new ProcessIdentity(32, 300);
        live.Add(second); live.Add(third);
        unavailable.Read(second, snapshot, 600, live);
        unavailable.Read(third, snapshot, 600, live);
        check(unavailable.Count == 2, "Parent cache has a hard capacity even when all children remain live");
        unavailable.Retain(new HashSet<ProcessIdentity> { second });
        check(unavailable.Count == 1, "Negative cache entries are also evicted when children exit");
        unavailable.Clear();
        check(unavailable.Count == 0, "Resolver disposal can release every cached parent relation");
    }
}
