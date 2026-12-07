using System.Diagnostics;
using WinGlance.App.Services;
using WinGlance.Core;
using WinGlance.Windows.Identity;

internal static class EfficiencyRegression
{
    internal static void Run(Action<bool, string> check)
    {
        var controller = new EfficiencyMode();
        var identity = new ProcessIdentity(100, 1000);
        var original = new EfficiencyState(4, 4, 0x4000); // Preserve existing timer policy and below-normal priority.
        var process = new FakeProcess(original);
        controller.Enable(identity, process, true);
        check(process.Value == new EfficiencyState(5, 5, 0x40) && controller.Contains(identity), "EcoQoS preserves unrelated masks and saves original priority");
        controller.Enable(identity, process, true);
        controller.Disable(identity, process);
        check(process.Value == original && !controller.Contains(identity), "Repeated enable does not replace the original restoration snapshot");
        controller.Enable(identity, process);
        process.Value = process.Value with { Priority = 0x8000 };
        bool refused = false;
        try { controller.Disable(identity, process); } catch (InvalidOperationException) { refused = true; }
        check(refused && process.Value.Priority == 0x8000 && process.Value.ControlMask == 5, "External priority changes prevent blind restoration");
        process.Value = new(5, 5, original.Priority);
        controller.Disable(identity, process);
        controller.Enable(identity, process);
        process.Value = process.Value with { StateMask = 1 };
        refused = false;
        try { controller.Disable(identity, process); } catch (InvalidOperationException) { refused = true; }
        check(refused && process.Value.StateMask == 1, "External throttling changes are not overwritten");
        controller.Forget(identity);
        check(!controller.Contains(identity) && !controller.Contains(identity with { StartTimeUtcTicks = 2000 }), "Exit cleanup and PID reuse cannot share saved state");
        process = new FakeProcess(original) { FailPriorityOnce = true };
        refused = false;
        try { controller.Enable(identity, process, true); } catch (InvalidOperationException) { refused = true; }
        check(refused && process.Value == original && !controller.Contains(identity), "Partial enable failure rolls back to the exact pre-change state");
        process = new FakeProcess(new(1, 1, 0x20));
        refused = false;
        try { controller.Enable(identity, process); } catch (InvalidOperationException) { refused = true; }
        check(refused && !controller.Contains(identity), "Existing externally managed EcoQoS is not taken over");
        process = new FakeProcess(original);
        controller.Enable(identity, process, true);
        process.FailPriorityOnce = true;
        refused = false;
        try { controller.Disable(identity, process); } catch (InvalidOperationException) { refused = true; }
        check(refused && controller.Contains(identity) && process.Value.ControlMask == original.ControlMask, "Partial disable retains a retryable exact restoration snapshot");
        controller.Disable(identity, process);
        check(process.Value == original && !controller.Contains(identity), "Retry completes a partial priority restoration");
        var software = new SoftwareIdentity("process:1:100:1000", "Host", "svchost", null, null, SoftwareCategory.WindowsSystem, "fixture");
        var host = new ProcessSample(identity, software, 1, 1, 1, 1, 1, 1, new Dictionary<string, double>(), 0, 0)
        { Context = new([new("Dnscache", "DNS Client")], new(new(50, 500), "PowerToys")) };
        var without = SoftwareAggregator.Aggregate([host with { Context = null }]).Single();
        var withContext = SoftwareAggregator.Aggregate([host]).Single();
        check(withContext.Key == without.Key && withContext.CpuPercent == without.CpuPercent &&
            ProcessContextPresentation.Matches(host, "Dnscache") && ProcessContextPresentation.Matches(host, "PowerToys"),
            "Service and parent search metadata never changes aggregation or historical ownership");
    }

    internal static void Native(Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!AppPaths.IsDiagnostic) throw new InvalidOperationException("Native EcoQoS regression requires WINGLANCE_DIAGNOSTICS_DIR.");
        var executable = Environment.ProcessPath!;
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, WindowStyle = ProcessWindowStyle.Hidden };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(EfficiencyRegression).Assembly.Location);
        info.ArgumentList.Add("--eco-target");
        using var child = Process.Start(info)!;
        ProcessSample? sample = null;
        try
        {
            check(child.StandardOutput.ReadLine() == "ready", "Owned EcoQoS fixture starts with below-normal priority");
            var identity = new ProcessIdentity(child.Id, child.StartTime.ToUniversalTime().Ticks);
            var software = new SoftwareIdentity("eco-fixture", "Eco fixture", "fixture", executable, null, SoftwareCategory.Application, "isolated fixture");
            sample = new(identity, software, 0, 0, 0, 0, 0, 0, new Dictionary<string, double>(), 0, 0);
            ProcessActions.AllowDiagnosticEfficiencyTarget(identity);
            var original = ProcessActions.ReadEfficiencyForTest(sample);
            check(original.Priority == 0x4000, "Native fixture has a non-normal original priority");
            bool Refuses(ProcessSample target)
            {
                try { ProcessActions.SetEfficiency(target, true); return false; }
                catch (InvalidOperationException) { return true; }
            }
            check(Refuses(sample with { Software = software with { Category = SoftwareCategory.WindowsSystem } }) &&
                Refuses(sample with { Software = software with { ProcessName = "lsass" } }) &&
                Refuses(sample with { Identity = identity with { Pid = Environment.ProcessId } }), "EcoQoS refuses system, protected names and itself");
            var stale = identity with { StartTimeUtcTicks = identity.StartTimeUtcTicks + 1 };
            ProcessActions.AllowDiagnosticEfficiencyTarget(stale);
            check(Refuses(sample with { Identity = stale }), "EcoQoS verifies start time on its writable process handle");
            var measured = Stopwatch.StartNew();
            ProcessActions.SetEfficiency(sample, true, lowerPriority: true);
            double enableMilliseconds = measured.Elapsed.TotalMilliseconds;
            var enabled = ProcessActions.ReadEfficiencyForTest(sample);
            check((enabled.ControlMask & enabled.StateMask & 1) != 0 && enabled.Priority == 0x40, "Native EcoQoS and optional idle priority apply to the owned child");
            measured.Restart();
            ProcessActions.SetEfficiency(sample, false);
            double restoreMilliseconds = measured.Elapsed.TotalMilliseconds;
            var restored = ProcessActions.ReadEfficiencyForTest(sample);
            check(restored == original, "Native disable restores exact masks and below-normal priority");

            var parents = ParentProcessReader.Read();
            var context = ParentProcessReader.Resolve(identity, parents, DateTime.UtcNow.Ticks);
            check(context?.Identity.Pid == Environment.ProcessId && context.Identity.StartTimeUtcTicks <= identity.StartTimeUtcTicks, "Parent hints verify the real parent lifetime");
            check(ParentProcessReader.Resolve(stale, parents, DateTime.UtcNow.Ticks) is null, "Stale child identity cannot inherit a parent hint");
            check(ParentProcessReader.Resolve(identity, parents, identity.StartTimeUtcTicks - 1) is null, "Parent snapshots predating a child are not reused");
            File.WriteAllText(Path.Combine(AppPaths.DataDirectory, "batch3-native.json"), System.Text.Json.JsonSerializer.Serialize(new
            { TimestampUtc = DateTimeOffset.UtcNow, Target = identity, Original = original, Enabled = enabled, Restored = restored,
                EnableMilliseconds = enableMilliseconds, RestoreMilliseconds = restoreMilliseconds, Parent = context,
                Scope = "One controlled child, cold native enable/restore latency; no business process was modified." }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            ProcessActions.SetEfficiency(sample, true);
        }
        finally
        {
            // The helper cooperates via stdin; it is never a user's application.
            child.StandardInput.Close();
            check(child.WaitForExit(5000), "Owned EcoQoS fixture exits cooperatively");
            ProcessActions.PruneEfficiencyTargets();
            if (sample is not null) check(!ProcessActions.IsEfficiencyEnabled(sample.Identity), "Exited process restoration records are pruned");
        }
        var services = ServiceProcessReader.Read();
        check(services.Count > 0 && services.Values.SelectMany(s => s).All(s => s.Name.Length > 0 && s.DisplayName.Length > 0),
            "SCM service snapshots preserve internal and display names per PID");
        Console.WriteLine("ECOQOS/PARENT/SERVICE PASS: owned native target, exact restoration and identity fences.");
    }
    private sealed class FakeProcess(EfficiencyState initial) : IEfficiencyProcess
    {
        internal EfficiencyState Value = initial;
        internal bool FailPriorityOnce;
        public EfficiencyState Read() => Value;
        public void SetPower(uint control, uint state) => Value = Value with { ControlMask = control, StateMask = state };
        public void SetPriority(uint priority)
        {
            if (FailPriorityOnce) { FailPriorityOnce = false; throw new InvalidOperationException("fixture access denied"); }
            Value = Value with { Priority = priority };
        }
    }
}
