namespace WinGlance.App.Services;

internal static class ErrorLog
{
    private static readonly object Gate = new();
    internal const int MaximumBytes = 512 * 1024;
    public static void Write(string category, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.DataDirectory);
                string path = Path.Combine(AppPaths.DataDirectory, "app-error.log");
                // Bound one record too, so a pathological exception cannot bypass rotation.
                if (message.Length > 64 * 1024) message = message[..(64 * 1024)] + " [truncated]";
                var entry = $"{DateTimeOffset.Now:O} {category}: {message}\n";
                if (File.Exists(path) && new FileInfo(path).Length + System.Text.Encoding.UTF8.GetByteCount(entry) > MaximumBytes)
                    File.Move(path, path + ".1", true);
                File.AppendAllText(path, entry);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
