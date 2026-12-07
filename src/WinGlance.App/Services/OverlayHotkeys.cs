using System.Runtime.InteropServices;
using System.Text.Json;

namespace WinGlance.App.Services;

internal enum OverlayHotkeyAction { Visibility, Interaction }
internal readonly record struct HotkeyChord(uint Modifiers, uint Key)
{
    internal const uint NoRepeat = 0x4000;
    public static bool TryParse(string? text, out HotkeyChord? chord, out string? error)
    {
        chord = null; error = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0, key = 0;
        foreach (var part in parts)
        {
            uint flag = part.ToUpperInvariant() switch { "CTRL" or "CONTROL" => 2, "ALT" => 1, "SHIFT" => 4, "WIN" => 8, _ => 0 };
            if (flag != 0)
            {
                if ((modifiers & flag) != 0) { error = "修饰键重复。"; return false; }
                modifiers |= flag; continue;
            }
            uint candidate = part.Length == 1 && char.IsAsciiLetterOrDigit(part[0]) ? char.ToUpperInvariant(part[0]) :
                part.StartsWith("F", StringComparison.OrdinalIgnoreCase) && int.TryParse(part.AsSpan(1), out int f) && f is >= 1 and <= 24 ? (uint)(111 + f) : 0;
            if (key != 0 || candidate == 0 || candidate == 123) { error = "使用字母、数字或 F1–F24（F12 为系统保留）。"; return false; }
            key = candidate;
        }
        if (modifiers == 0 || key == 0) { error = "请至少使用一个修饰键，例如 Ctrl+Alt+G；留空可禁用。"; return false; }
        chord = new(modifiers, key); return true;
    }
    public override string ToString() => string.Join('+', new[]
    {
        (Modifiers & 2) != 0 ? "Ctrl" : null, (Modifiers & 1) != 0 ? "Alt" : null,
        (Modifiers & 4) != 0 ? "Shift" : null, (Modifiers & 8) != 0 ? "Win" : null,
        Key is >= 112 and <= 135 ? "F" + (Key - 111) : ((char)Key).ToString()
    }.Where(s => s is not null));
}

internal interface IHotkeyBackend
{
    bool Register(int id, HotkeyChord chord, out string? error);
    void Unregister(int id);
}

// All calls run on the tray HWND's UI thread. Existing registrations remain held
// through staging AND persistence, so both conflicts and file errors roll back without a gap.
internal sealed class OverlayHotkeys(IHotkeyBackend backend) : IDisposable
{
    private Dictionary<OverlayHotkeyAction, (int Id, HotkeyChord Chord)> _active = [];
    private int _nextId = 0x5300;
    private bool _disposed;
    public event Action<OverlayHotkeyAction>? Pressed;
    internal IReadOnlyDictionary<OverlayHotkeyAction, (int Id, HotkeyChord Chord)> Active => _active;
    public bool TryReplace(string? visibility, string? interaction, Func<string?> persist, out string? error)
    {
        error = null;
        if (_disposed) { error = "热键服务已关闭。"; return false; }
        if (!HotkeyChord.TryParse(visibility, out var show, out error) || !HotkeyChord.TryParse(interaction, out var interact, out error)) return false;
        if (show is not null && show == interact) { error = "两项操作不能使用同一热键。"; return false; }
        var desired = new Dictionary<OverlayHotkeyAction, (int Id, HotkeyChord Chord)>();
        var staged = new List<int>();
        bool committed = false;
        try
        {
            foreach (var (action, chord) in new[] { (OverlayHotkeyAction.Visibility, show), (OverlayHotkeyAction.Interaction, interact) })
            {
                if (chord is not { } value) continue;
                var existing = _active.Values.FirstOrDefault(r => r.Chord == value);
                if (existing.Id != 0) { desired[action] = existing; continue; }
                int id = AllocateId();
                if (!backend.Register(id, value, out error)) return false;
                staged.Add(id); desired[action] = (id, value);
            }
            error = persist();
            if (error is not null) return false;
            foreach (var old in _active.Values.Where(old => !desired.Values.Any(next => next.Id == old.Id))) backend.Unregister(old.Id);
            _active = desired; committed = true;
            return true;
        }
        finally { if (!committed) foreach (int id in staged) backend.Unregister(id); }
    }
    private int AllocateId()
    {
        do { if (++_nextId > 0xBFFF) _nextId = 0x5300; } while (_active.Values.Any(v => v.Id == _nextId));
        return _nextId;
    }
    public void Dispatch(int id)
    {
        if (_disposed) return;
        foreach (var entry in _active) if (entry.Value.Id == id) { Pressed?.Invoke(entry.Key); return; }
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        foreach (var entry in _active.Values) backend.Unregister(entry.Id);
        _active.Clear();
    }
}

internal sealed class NativeHotkeyBackend(nint window) : IHotkeyBackend
{
    private readonly Dictionary<int, HotkeyChord> _simulated = [];
    public bool Register(int id, HotkeyChord chord, out string? error)
    {
        if (AppPaths.IsDiagnostic)
        {
            if (AppPaths.InjectFault("hotkey") || _simulated.Values.Contains(chord)) { error = "诊断：模拟热键冲突。"; return false; }
            _simulated.Add(id, chord); Record(); error = null; return true;
        }
        bool success = RegisterHotKey(window, id, chord.Modifiers | HotkeyChord.NoRepeat, chord.Key);
        error = success ? null : $"无法注册 {chord}，可能已被其他应用占用（错误 {Marshal.GetLastWin32Error()}）；原热键已保留。";
        return success;
    }
    public void Unregister(int id)
    {
        if (AppPaths.IsDiagnostic) { _simulated.Remove(id); Record(); }
        else UnregisterHotKey(window, id);
    }
    private void Record()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.WriteAllText(Path.Combine(AppPaths.DataDirectory, "hotkeys.json"), JsonSerializer.Serialize(new
            { ProcessId = Environment.ProcessId, Window = window.ToInt64(), Simulated = true, Registrations = _simulated.Select(p => new { Id = p.Key, Chord = p.Value.ToString(), Modifiers = p.Value.Modifiers | HotkeyChord.NoRepeat }).ToArray() }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
