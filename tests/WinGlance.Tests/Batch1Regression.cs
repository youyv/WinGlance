using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using WinGlance.Core;
using WinGlance.Windows.Identity;

internal static class Batch1Regression
{
    internal static void Run(Action<bool, string> check)
    {
        var software = new SoftwareIdentity("app", "App", "app", null, null, SoftwareCategory.Application, "fixture");
        ProcessSample Make(int pid, double? cpu) => new(new(pid, pid), software, cpu, 10, 1, 1, 1, 1, new Dictionary<string, double>(), 0, 0);
        var good = Make(1, 12);
        check(ProcessMetricAvailability.Create(null, true, true, false, true, MetricState.Ready, MetricState.Ready, false)[StatisticMetric.Cpu]
            == UnavailableReason.Error, "A returning CPU counter is not mislabelled as a first-observation child");
        var warming = Make(2, null) with { Unavailable = new Dictionary<StatisticMetric, UnavailableReason> { [StatisticMetric.Cpu] = UnavailableReason.WarmingUp } };
        var group = SoftwareAggregator.Aggregate([good, warming]).Single();
        check(group.CpuPercent is null && group.Unavailable[StatisticMetric.Cpu] == UnavailableReason.MemberWarmingUp,
            "Child warmup annotates strict null without changing raw aggregation");
        check(SoftwareAggregator.Aggregate([warming]).Single().Unavailable[StatisticMetric.Cpu] == UnavailableReason.WarmingUp,
            "All-warming group is not member warmup");
        foreach (var reason in new[] { UnavailableReason.PermissionRequired, UnavailableReason.Unsupported, UnavailableReason.Error })
        {
            var failed = warming with { Identity = new(3, 3), Unavailable = new Dictionary<StatisticMetric, UnavailableReason> { [StatisticMetric.Cpu] = reason } };
            check(SoftwareAggregator.Aggregate([good, warming, failed]).Single().Unavailable[StatisticMetric.Cpu] == reason,
                "Unavailable member blocks warmup stabilization: " + reason);
        }
        check(SoftwareAggregator.Aggregate([good, Make(3, null)]).Single().Unavailable[StatisticMetric.Cpu] == UnavailableReason.Error,
            "Unannotated missing observations are never guessed to be warming");
        check(IdentityPolicy.GroupKey(123, 0, "unknown", null, 1) != IdentityPolicy.GroupKey(456, 0, "unknown", null, 1),
            "Unknown creation times still isolate unrelated fallback identities");
        if (!OperatingSystem.IsWindows()) return;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Microsoft Corporation", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var impostor = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(impostor);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        check(chain.Build(impostor) && !AuthenticodeVerifier.IsMicrosoftChain(chain.ChainContext),
            "A valid custom chain named Microsoft Corporation cannot pass Microsoft-root policy");
    }
}
