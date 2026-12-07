using WinGlance.Core;

namespace WinGlance.App.Services;

internal readonly record struct EfficiencyState(uint ControlMask, uint StateMask, uint Priority);
internal interface IEfficiencyProcess
{
    EfficiencyState Read();
    void SetPower(uint control, uint state);
    void SetPriority(uint priority);
}

/// <summary>Restores only state still owned by this application, keyed by exact process lifetime.</summary>
internal sealed class EfficiencyMode
{
    private sealed record Saved(EfficiencyState Original, EfficiencyState Written);
    private readonly Dictionary<ProcessIdentity, Saved> _saved = [];
    internal IReadOnlyList<ProcessIdentity> Identities => _saved.Keys.ToArray();
    internal bool Contains(ProcessIdentity identity) => _saved.ContainsKey(identity);
    internal void Forget(ProcessIdentity identity) => _saved.Remove(identity);

    internal void Enable(ProcessIdentity identity, IEfficiencyProcess process, bool lowerPriority = false)
    {
        var original = process.Read();
        if (_saved.TryGetValue(identity, out var previous))
        {
            if (original != previous.Written) throw Changed();
            return;
        }
        if ((original.ControlMask & original.StateMask & 1) != 0)
            throw new InvalidOperationException("该进程已由系统或其他程序启用 EcoQoS，WinGlance 未接管其状态。");
        var desired = original with { ControlMask = original.ControlMask | 1, StateMask = original.StateMask | 1 };
        process.SetPower(desired.ControlMask, desired.StateMask);
        _saved[identity] = new(original, desired);
        try
        {
            if (lowerPriority && desired.Priority != 0x40)
            {
                process.SetPriority(0x40); // IDLE_PRIORITY_CLASS is optional, never an assumed restore value.
                desired = desired with { Priority = 0x40 };
                _saved[identity] = new(original, desired);
            }
            if (process.Read() != desired) throw Changed();
        }
        catch (Exception failure)
        {
            try { Disable(identity, process); }
            catch (Exception rollback) { throw new InvalidOperationException($"启用未完成：{failure.Message}；还原未完成：{rollback.Message}", failure); }
            throw;
        }
    }

    internal void Disable(ProcessIdentity identity, IEfficiencyProcess process)
    {
        if (!_saved.TryGetValue(identity, out var saved)) throw new InvalidOperationException("没有本次 WinGlance 保存的原始状态，不能替其他程序关闭 EcoQoS。");
        if (process.Read() != saved.Written) throw Changed();
        process.SetPower(saved.Original.ControlMask, saved.Original.StateMask);
        var restoredPower = saved.Written with { ControlMask = saved.Original.ControlMask, StateMask = saved.Original.StateMask };
        _saved[identity] = saved with { Written = restoredPower };
        if (saved.Original.Priority != restoredPower.Priority)
        {
            // Verify again before the second write so a concurrent priority change is not overwritten.
            if (process.Read() != restoredPower) throw Changed();
            process.SetPriority(saved.Original.Priority);
            _saved[identity] = saved with { Written = saved.Original };
        }
        if (process.Read() != saved.Original) throw Changed();
        _saved.Remove(identity);
    }
    private static InvalidOperationException Changed() => new("该进程的节流或优先级已被其他程序修改；为保留新设置，本次操作未继续。请在原设置来源中调整。");
}
