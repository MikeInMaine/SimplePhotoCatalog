using System.IO;

namespace SimplePhoto.Services;

/// <summary>
/// Finds a photo whose saved location no longer exists. The common case: Windows (OneDrive "backup")
/// moved the Desktop, Pictures or Documents folder, e.g. from C:\Users\me\Desktop to C:\Users\me\OneDrive\Desktop.
/// </summary>
public static class PathFinder
{
    [System.Runtime.InteropServices.DllImport("mpr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int WNetGetConnection(string localName, System.Text.StringBuilder remoteName, ref int length);

    /// <summary>
    /// Turns a mapped network drive path (Z:\Photos) into its network path (\\STORAGEPC\Photos), which is the same
    /// on every computer. Other paths are returned unchanged.
    /// </summary>
    public static string ToNetworkPath(string path)
    {
        try
        {
            if (path.Length >= 2 && path[1] == ':' && OperatingSystem.IsWindows())
            {
                var sb = new System.Text.StringBuilder(1024);
                int len = sb.Capacity;
                if (WNetGetConnection(path[..2], sb, ref len) == 0 && sb.Length > 0)
                    return sb.ToString().TrimEnd('\\') + path[2..];
            }
        }
        catch (Exception ex) { Log.Error("Could not look up network path for " + path, ex); }
        return path;
    }

    public static bool IsNetworkPath(string path) => path.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>The path where the file is now, or null if it can't be found.</summary>
    public static string? Locate(string path) => Locate(path, File.Exists);

    /// <summary>Same as Locate, for a folder.</summary>
    public static string? LocateFolder(string path) => Locate(path, Directory.Exists);

    static string? Locate(string path, Func<string, bool> exists)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (exists(path)) return path;
            foreach (var group in KnownFolderGroups())
            {
                var from = group.FirstOrDefault(p => StartsWithFolder(path, p));
                if (from == null) continue;
                var rest = path.Length > from.Length ? path[from.Length..].TrimStart('\\', '/') : "";
                foreach (var to in group)
                {
                    if (string.Equals(to, from, StringComparison.OrdinalIgnoreCase)) continue;
                    var candidate = rest.Length > 0 ? Path.Combine(to, rest) : to;
                    if (exists(candidate)) return candidate;
                }
            }
        }
        catch (Exception ex) { Log.Error("Looking for a moved file failed: " + path, ex); }
        return null;
    }

    static bool StartsWithFolder(string path, string folder) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == folder.Length || path[folder.Length] is '\\' or '/');

    /// <summary>For Desktop, Pictures and Documents: every place that folder may be (classic and OneDrive).</summary>
    static IEnumerable<List<string>> KnownFolderGroups()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var oneDrives = new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
            .Select(Environment.GetEnvironmentVariable).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToList();
        if (profile.Length > 0) oneDrives.Add(Path.Combine(profile, "OneDrive"));

        foreach (var (special, name) in new[]
        {
            (Environment.SpecialFolder.DesktopDirectory, "Desktop"),
            (Environment.SpecialFolder.MyPictures, "Pictures"),
            (Environment.SpecialFolder.MyDocuments, "Documents"),
        })
        {
            var list = new List<string>();
            void Add(string? p) { if (!string.IsNullOrEmpty(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase)) list.Add(p.TrimEnd('\\', '/')); }
            Add(Environment.GetFolderPath(special)); // where Windows says it is now
            if (profile.Length > 0) Add(Path.Combine(profile, name));
            foreach (var od in oneDrives) Add(Path.Combine(od, name));
            yield return list;
        }
    }
}
