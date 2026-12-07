using System.Diagnostics;
using System.Text.Json;
using WinGlance.App.Services;
using WinGlance.Core;

internal static class Batch5Regression
{
    internal static void Run(Action<bool, string> check)
    {
        var timer = Stopwatch.StartNew();
        var backend = new Backend();
        var keys = new OverlayHotkeys(backend);
        var pressed = new List<OverlayHotkeyAction>(); keys.Pressed += pressed.Add;
        check(keys.TryReplace("Ctrl+Alt+G", "Ctrl+Alt+I", () => null, out _), "initial hotkeys register");
        int original = keys.Active[OverlayHotkeyAction.Visibility].Id;
        backend.Fail = "Ctrl+Alt+B";
        check(!keys.TryReplace("Ctrl+Alt+A", "Ctrl+Alt+B", () => throw new Exception("must not persist"), out _) && backend.Held.Count == 2,
            "second hotkey conflict removes staged key and retains both old keys");
        keys.Dispatch(original); check(pressed.SequenceEqual(new[] { OverlayHotkeyAction.Visibility }), "original hotkey functions after conflict");
        backend.Fail = null;
        check(!keys.TryReplace("Ctrl+Alt+A", "Ctrl+Alt+B", () => "disk failure", out _) && backend.Held.Count == 2,
            "settings persistence failure rolls back staged keys");
        check(keys.TryReplace("Ctrl+Alt+I", "Ctrl+Alt+G", () => null, out _), "existing chords can swap without re-registration");
        keys.Dispatch(original); check(pressed.Last() == OverlayHotkeyAction.Interaction, "swapped chord targets correct operation");
        check(!keys.TryReplace("Ctrl+Alt+I", "Ctrl+Alt+I", () => null, out _) && backend.Held.Count == 2, "duplicate chords rejected atomically");
        foreach (var invalid in new[] { "F12", "Ctrl+F12", "G", "Ctrl", "Ctrl+Ctrl+A", "Alt+A+B", "Alt+F25" })
            check(!HotkeyChord.TryParse(invalid, out _, out _), "reject invalid/reserved chord " + invalid);
        check(HotkeyChord.TryParse("Ctrl+Shift+F24", out var chord, out _) && chord!.Value.Key == 135, "function keys and modifiers parse");
        keys.Dispose(); keys.Dispose(); keys.Dispatch(original);
        check(backend.Held.Count == 0 && pressed.Count == 2, "dispose unregisters every key and fences queued delivery");
        check(!keys.TryReplace("Ctrl+G", "", () => null, out _), "disposed hotkeys cannot re-register");
        var native = new NativeHotkeyBackend(0);
        check(AppPaths.IsDiagnostic && native.Register(1, new(2, 71), out _), "diagnostic backend simulates registration without HWND/global keys");
        native.Unregister(1);
        var area = new WorkArea(-1920, -120, 1920, 1080);
        foreach (double dpi in new[] { 96d, 144d, 192d })
        {
            int delta = (int)(8 * dpi / 96);
            check(OverlayPlacement.Snap(area.X + delta, area.Y + delta, 510, 58, area, dpi) == (area.X, area.Y), $"8 DIP edge snapping at {dpi} DPI");
            check(OverlayPlacement.Snap(area.X + delta + 1, area.Y + delta + 1, 510, 58, area, dpi) == (area.X + delta + 1, area.Y + delta + 1), $"outside snapping threshold at {dpi} DPI");
            int right = area.X + area.Width - 510, bottom = area.Y + area.Height - 58;
            check(OverlayPlacement.Snap(right - delta, bottom - delta, 510, 58, area, dpi) == (right, bottom), "right/bottom negative-coordinate snap");
        }
        check(OverlayPlacement.Snap(5000, -5000, 4000, 2000, area, 96) == (area.X, area.Y), "oversized offscreen overlay clamps to current work area");
        var other = new WorkArea(0, 0, 2560, 1400);
        check(OverlayPlacement.Recover(-500, 20, 300, 58, [area, other]) == (-500, 20), "existing nearest-monitor recovery preserved");
        check(DesktopWorkAreas.Get().Count > 0 && DesktopWorkAreas.ForWindow(0) is not null, "native monitor work area query works");

        var now = DateTimeOffset.UtcNow;
        var engines = new Dictionary<string, double> { ["luid_0x1_eng_0_engtype_3D"] = 5, ["luid_0x2_eng_1_engtype_Copy"] = 90 };
        ProcessSample P(int id, double? cpu, string? key = null) => new(new(id, now.AddHours(-1).UtcTicks),
            new(key ?? "app" + id, "App " + id, "test", null, null, SoftwareCategory.Application, "test"), cpu, 1, 2, 3, 4, 5, engines, 0, 0);
        var frame = new MonitorSnapshot(now, 1, new(45, 1, 0, 20, 10, 5, 3, 90, "test") { GpuEngine = "luid_0x1_eng_0_engtype_3D" },
            [P(1, 50), P(2, 20), P(3, 10), P(4, 5), P(5, null), P(6, 4, "partial"), P(7, null, "partial")], new Dictionary<string, Capability>(), false);
        var live = new LiveSnapshotStore(); live.Accept(frame);
        var frozen = live.SystemHistory().Single();
        check(frozen.Metrics.Count == 6 && frozen.Metrics.Values.All(v => v.Contributors.Count <= 3), "live snapshots bounded to six metrics / top three");
        check(frozen.Metrics[StatisticMetric.Cpu].Contributors.Select(c => c.Name).SequenceEqual(new[] { "App 1", "App 2", "App 3" }), "CPU ranks valid complete application groups");
        check(frozen.Metrics[StatisticMetric.Cpu].Quality.HasFlag(AttributionQuality.MissingMembers), "partial application stays unknown and quality marks missing data");
        engines["luid_0x1_eng_0_engtype_3D"] = 80;
        check(frozen.Metrics[StatisticMetric.Gpu].Contributors[0].Value == 10 && frozen.Metrics[StatisticMetric.Gpu].GpuEngine!.Contains("luid_0x1"), "GPU contributors use one engine and freeze input dictionaries");
        live.PresentationEnabled = false;
        for (int i = 1; i < 90; i++) live.Accept(frame with { Timestamp = now.AddSeconds(i) });
        check(live.SystemHistory().Length <= 61 && live.SystemHistory().Last().Metrics.Count == 6, "hidden live history keeps attribution and expires after sixty seconds");
        File.WriteAllText(Path.Combine(AppPaths.DataDirectory, "batch5-native.json"), JsonSerializer.Serialize(new
        { DurationMs = timer.Elapsed.TotalMilliseconds, HotkeysSimulated = true, GlobalRegistrations = 0, DpiCases = new[] { 96, 144, 192 }, NativeMonitors = DesktopWorkAreas.Get() }));
    }
    private sealed class Backend : IHotkeyBackend
    {
        internal Dictionary<int, HotkeyChord> Held = [];
        internal string? Fail;
        public bool Register(int id, HotkeyChord chord, out string? error)
        {
            if (chord.ToString() == Fail || Held.Values.Contains(chord)) { error = "conflict"; return false; }
            Held.Add(id, chord); error = null; return true;
        }
        public void Unregister(int id) => Held.Remove(id);
    }
}
