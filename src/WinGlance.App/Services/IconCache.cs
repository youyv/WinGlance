using Microsoft.UI.Xaml.Media.Imaging;

namespace WinGlance.App.Services;

internal static class IconCache
{
    private const int Capacity = 256;
    private static readonly int Owner = Environment.CurrentManagedThreadId;
    private static readonly LinkedList<((string Path, int Size) Key, BitmapImage Image)> Recent = [];
    private static readonly Dictionary<(string Path, int Size), LinkedListNode<((string Path, int Size) Key, BitmapImage Image)>> Entries = [];
    internal static BitmapImage? Get(string? path, int logicalSize = 40)
    {
        if (Environment.CurrentManagedThreadId != Owner) throw new InvalidOperationException("Icons belong to the UI thread.");
        if (string.IsNullOrEmpty(path)) return null;
        var key = (path, logicalSize);
        if (Entries.TryGetValue(key, out var found))
        { Recent.Remove(found); Recent.AddFirst(found); return found.Value.Image; }
        try
        {
            var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = logicalSize, UriSource = new Uri(path) };
            Entries[key] = Recent.AddFirst((key, image));
            if (Entries.Count > Capacity)
            { var oldest = Recent.Last!; Entries.Remove(oldest.Value.Key); Recent.RemoveLast(); }
            return image;
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException or System.Runtime.InteropServices.COMException) { return null; }
    }
}
