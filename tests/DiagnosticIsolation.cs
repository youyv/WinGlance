internal static class DiagnosticIsolation
{
    internal static void Ensure()
    {
        string? path = Environment.GetEnvironmentVariable("WINGLANCE_DIAGNOSTICS_DIR");
        if (string.IsNullOrWhiteSpace(path))
        {
            path = Path.Combine(Path.GetTempPath(), "WinGlance.Tests", Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("WINGLANCE_DIAGNOSTICS_DIR", path);
        }
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("WINGLANCE_DIAGNOSTICS_DIR must be absolute for tests.");
        Directory.CreateDirectory(path);
    }
}
