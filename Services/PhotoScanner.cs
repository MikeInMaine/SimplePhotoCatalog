using System.IO;

namespace SimplePhoto.Services;

public enum PhotoKind
{
    NotSupported,
    /// <summary>JPEG / TIFF: XMP + IPTC written into the file.</summary>
    InPlaceWithIptc,
    /// <summary>PNG / WebP: XMP written into the file.</summary>
    InPlaceXmpOnly,
    /// <summary>RAW and HEIC: original never touched, metadata goes into a .xmp sidecar file next to it.</summary>
    Sidecar,
    /// <summary>Videos: never touched; metadata goes into "clip.mp4.xmp" next to it.</summary>
    Video,
}

public static class PhotoScanner
{
    static readonly HashSet<string> IptcExt = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".jpe", ".tif", ".tiff" };
    static readonly HashSet<string> XmpOnlyExt = new(StringComparer.OrdinalIgnoreCase) { ".png", ".webp" };
    static readonly HashSet<string> SidecarExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".hif", ".avif",
        ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".orf", ".rw2", ".raf",
        ".pef", ".srw", ".x3f", ".3fr", ".iiq", ".rwl", ".erf", ".mrw", ".kdc", ".dcr",
    };

    static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".wmv", ".mts", ".m2ts", ".3gp", ".webm", ".mpg", ".mpeg", ".vob",
    };

    public static bool IsVideo(string path) => VideoExt.Contains(Path.GetExtension(path));

    public static PhotoKind KindOf(string path)
    {
        var ext = Path.GetExtension(path);
        if (VideoExt.Contains(ext)) return PhotoKind.Video;
        if (IptcExt.Contains(ext)) return PhotoKind.InPlaceWithIptc;
        if (XmpOnlyExt.Contains(ext)) return PhotoKind.InPlaceXmpOnly;
        if (SidecarExt.Contains(ext)) return PhotoKind.Sidecar;
        return PhotoKind.NotSupported;
    }

    /// <summary>All supported photos under the root folder, skipping hidden folders and unreadable folders.</summary>
    public static List<string> FindPhotos(string root, CancellationToken ct)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            // Not System: Windows sets that on ordinary folders with a customized icon or view. Its own system folders are hidden too.
            AttributesToSkip = FileAttributes.Hidden,
            ReturnSpecialDirectories = false,
        };
        var result = new List<string>();
        foreach (var f in Directory.EnumerateFiles(root, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(f);
            if (name.StartsWith("._") || name.StartsWith(".")) continue; // macOS leftovers
            if (KindOf(f) != PhotoKind.NotSupported) result.Add(f);
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>Folder relative to the root, with forward slashes, e.g. "2019/07 Maine".</summary>
    public static string RelativeFolder(string root, string photoPath)
    {
        var rel = Path.GetRelativePath(root, Path.GetDirectoryName(photoPath) ?? root);
        return rel == "." ? "" : rel.Replace('\\', '/');
    }
}
