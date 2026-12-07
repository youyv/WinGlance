using System.Runtime.InteropServices;

namespace WinGlance.App.Services;

internal sealed class OverlayPlacementHook : IDisposable
{
    private readonly nint _window;
    private readonly SubclassProc _callback;
    private readonly Action _changed;
    private bool _disposed;
    public bool Dragging { get; private set; }
    public OverlayPlacementHook(nint window, Action changed)
    {
        _window = window; _changed = changed; _callback = WndProc;
        if (!SetWindowSubclass(window, _callback, 53, 0)) throw new InvalidOperationException("无法观察悬浮条位置变化。");
    }
    private nint WndProc(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        if (!_disposed)
        {
            if (message == 0x0231) Dragging = true;
            if (message == 0x0232) { Dragging = false; _changed(); }
            if (message is 0x02E0 or 0x007E or 0x001A) _changed();
        }
        return DefSubclassProc(hwnd, message, w, l);
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        RemoveWindowSubclass(_window, _callback, 53);
    }
    private delegate nint SubclassProc(nint hwnd, uint msg, nuint w, nint l, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint w, nint l);
}
