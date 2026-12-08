namespace TuneBar.Core.Utilities;

internal static class UserDataPaths
{
    internal static string DatabaseDirectory => ResolveDatabaseDirectory(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    internal static string ResolveDatabaseDirectory(string root)
    {
        var current = Path.Combine(root, "TuneBar", "database");
        var legacy = Path.Combine(root, "TaskbarLyrics", "database");
        // Existing installs share this directory with the previous version.
        return Directory.Exists(legacy) ? legacy : current;
    }
}
