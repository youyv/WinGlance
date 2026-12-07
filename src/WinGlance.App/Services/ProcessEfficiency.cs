using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using WinGlance.Core;

namespace WinGlance.App.Services;

public static partial class ProcessActions
{
    private static readonly object EfficiencyGate = new();
    private static readonly EfficiencyMode Efficiency = new();
    private static readonly Dictionary<ProcessIdentity, ProcessSample> EfficiencyTargets = [];
    private static readonly HashSet<ProcessIdentity> DiagnosticTargets = [];
    internal static void AllowDiagnosticEfficiencyTarget(ProcessIdentity identity)
    {
        if (!AppPaths.IsDiagnostic) throw new InvalidOperationException("This fixture requires diagnostic isolation.");
        lock (EfficiencyGate) DiagnosticTargets.Add(identity);
    }
    public static bool CanChangeEfficiency(ProcessSample sample) => sample.Identity.Pid > 4 && sample.Identity.Pid != Environment.ProcessId &&
        sample.Identity.StartTimeUtcTicks > 0 && sample.Software.Category != SoftwareCategory.WindowsSystem &&
        !ProtectedNames.Contains(Path.GetFileNameWithoutExtension(sample.Software.ProcessName));
    public static bool IsEfficiencyEnabled(ProcessIdentity identity) { lock (EfficiencyGate) return Efficiency.Contains(identity); }
    public static void SetEfficiency(ProcessSample sample, bool enabled, bool lowerPriority = false)
    {
        lock (EfficiencyGate)
        {
            if (!CanChangeEfficiency(sample)) throw new InvalidOperationException("不允许调整系统、关键或 WinGlance 自身进程的效能模式。");
            if (AppPaths.IsDiagnostic && !DiagnosticTargets.Contains(sample.Identity))
                throw new InvalidOperationException("诊断模式只允许调整本次测试明确创建的隔离进程。");
            using var handle = OpenProcess(0x1000 | 0x0200, false, sample.Identity.Pid);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法调整效能模式；权限不足或进程已退出（不会自动提权）。");
            if (!GetProcessTimes(handle, out long created, out long exited, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (exited != 0 || created <= 0 || DateTime.FromFileTimeUtc(created).Ticks != sample.Identity.StartTimeUtcTicks)
                throw new InvalidOperationException("进程已退出或 PID 已被复用，请刷新后重试。");
            if (!IsProcessCritical(handle, out bool critical)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (critical) throw new InvalidOperationException("该进程被 Windows 标记为关键进程，不能调整效能模式。");
            var process = new NativeEfficiencyProcess(handle);
            try
            {
                if (enabled) Efficiency.Enable(sample.Identity, process, lowerPriority);
                else Efficiency.Disable(sample.Identity, process);
            }
            finally
            {
                if (Efficiency.Contains(sample.Identity)) EfficiencyTargets[sample.Identity] = sample;
                else EfficiencyTargets.Remove(sample.Identity);
            }
        }
    }
    public static void PruneEfficiencyTargets()
    {
        lock (EfficiencyGate)
        {
            foreach (var identity in Efficiency.Identities)
            {
                using var handle = OpenProcess(0x1000, false, identity.Pid);
                bool gone = handle.IsInvalid ? Marshal.GetLastWin32Error() is 87 or 1168 :
                    GetProcessTimes(handle, out long created, out long exited, out _, out _) &&
                    (exited != 0 || created <= 0 || DateTime.FromFileTimeUtc(created).Ticks != identity.StartTimeUtcTicks);
                if (!gone) continue;
                Efficiency.Forget(identity); EfficiencyTargets.Remove(identity); DiagnosticTargets.Remove(identity);
            }
        }
    }
    public static void RestoreEfficiencyTargets(Action<string> report)
    {
        PruneEfficiencyTargets();
        ProcessSample[] targets;
        lock (EfficiencyGate) targets = EfficiencyTargets.Values.ToArray();
        foreach (var target in targets)
            try { SetEfficiency(target, false); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
            { report($"PID {target.Identity.Pid} 效能模式还原：{error.Message}"); }
    }
    internal static EfficiencyState ReadEfficiencyForTest(ProcessSample sample)
    {
        if (!AppPaths.IsDiagnostic || !DiagnosticTargets.Contains(sample.Identity)) throw new InvalidOperationException("Unowned diagnostic target.");
        using var handle = OpenProcess(0x1000, false, sample.Identity.Pid);
        if (handle.IsInvalid || !GetProcessTimes(handle, out long created, out _, out _, out _) || DateTime.FromFileTimeUtc(created).Ticks != sample.Identity.StartTimeUtcTicks)
            throw new InvalidOperationException("Stale diagnostic target.");
        return new NativeEfficiencyProcess(handle).Read();
    }
    private sealed class NativeEfficiencyProcess(SafeProcessHandle handle) : IEfficiencyProcess
    {
        public EfficiencyState Read()
        {
            var power = new PowerThrottlingState { Version = 1 };
            if (!GetProcessInformation(handle, 4, ref power, (uint)Marshal.SizeOf<PowerThrottlingState>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取 EcoQoS 状态；当前系统或进程可能不支持此操作。");
            uint priority = GetPriorityClass(handle);
            if (priority == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (power.Version != 1) throw new NotSupportedException("不支持的进程节流状态版本。");
            return new(power.ControlMask, power.StateMask, priority);
        }
        public void SetPower(uint control, uint state)
        {
            var power = new PowerThrottlingState { Version = 1, ControlMask = control, StateMask = state };
            if (!SetProcessInformation(handle, 4, ref power, (uint)Marshal.SizeOf<PowerThrottlingState>())) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        public void SetPriority(uint priority) { if (!SetPriorityClass(handle, priority)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessInformation(SafeProcessHandle process, int information, ref PowerThrottlingState state, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetProcessInformation(SafeProcessHandle process, int information, ref PowerThrottlingState state, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetPriorityClass(SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetPriorityClass(SafeProcessHandle process, uint priority);
}
