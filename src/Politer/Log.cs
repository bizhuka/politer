using Politer.Core.Diagnostics;

namespace Politer;

/// <summary>Diagnostics log, switched on and off in politer.ini. Never receives the user's text.</summary>
internal static class Log
{
    private static FileLog? _file;

    public static void Configure(AppConfig config)
    {
        var path = Path.Combine(AppPaths.DataFolder, "politer.log");
        if (config.LoggingEnabled) _file = new FileLog(path);

        // Earlier versions always logged here; don't leave that file behind.
        var legacy = Path.Combine(AppPaths.PerUserFolder, "politer.log");
        if (!string.Equals(legacy, path, StringComparison.OrdinalIgnoreCase))
        {
            try { if (File.Exists(legacy)) File.Delete(legacy); } catch { }
        }
    }

    public static void Write(string message)
    {
        System.Diagnostics.Debug.WriteLine(message);
        _file?.Write(message);
    }
}
