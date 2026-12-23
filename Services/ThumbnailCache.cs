using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;

namespace SimplePhoto.Services;

/// <summary>
/// Small thumbnails saved in %LOCALAPPDATA%\SimplePhoto\thumbs, named by the photo's permanent ID,
/// so the list scrolls fast and photos keep their thumbnail when moved.
/// </summary>
public static class ThumbnailCache
{
    public const int Size = 320;
    static readonly string Dir = Path.Combine(AppSettings.DataFolder, "thumbs");
    static readonly SemaphoreSlim MakeGate = new(3);
    static readonly ConcurrentDictionary<string, DateTime> RecentFailures = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, string> LastErrors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Deletes cached thumbnails for these photo uids (or all of them when uids is null).</summary>
    public static void Remove(IEnumerable<string>? uids)
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            if (uids == null) { foreach (var f in Directory.GetFiles(Dir, "*.jpg")) File.Delete(f); FaceCropCache.Clear(); }
            else foreach (var u in uids) { var f = Path.Combine(Dir, u + ".jpg"); if (File.Exists(f)) File.Delete(f); }
        }
        catch (Exception ex) { Log.Error("Could not remove cached thumbnails", ex); }
        RecentFailures.Clear();
        LastErrors.Clear();
    }

    static string FileFor(PhotoRecord r)
    {
        var key = r.Uid.Length > 0 ? r.Uid
            : Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(r.Path.ToLowerInvariant())));
        return Path.Combine(Dir, key + ".jpg");
    }

    /// <summary>
    /// Returns the thumbnail as JPEG bytes, making it first if needed. Blocking: call from a background thread.
    /// (The picture object itself is created on the UI thread by the caller; see ToBitmap.)
    /// </summary>
    public static byte[]? GetBytes(PhotoRecord r, ExifTool? exif) => GetBytes(r, exif, out _);

    public static byte[]? GetBytes(PhotoRecord r, ExifTool? exif, out string? error)
    {
        error = null;
        var file = FileFor(r);
        if (File.Exists(file))
        {
            try
            {
                var cached = File.ReadAllBytes(file);
                if (cached.Length > 100) return cached;
            }
            catch (IOException) { /* being written by another thread; make it again */ }
        }
        // Don't keep retrying a photo that just failed (e.g. while scrolling back and forth).
        if (RecentFailures.TryGetValue(r.Path, out var when) && DateTime.Now - when < TimeSpan.FromMinutes(5))
        {
            error = LastErrors.TryGetValue(r.Path, out var e) ? e : "Couldn't open this photo a moment ago.";
            return null;
        }
        var located = PathFinder.Locate(r.Path);
        if (located == null) { error = "The file isn't at this location anymore: " + r.Path; return null; }

        MakeGate.Wait();
        try
        {
            var prepared = ImageLoader.LoadUprightAsync(located, Size, exif, CancellationToken.None, preferSmallPreview: true)
                .GetAwaiter().GetResult();
            TrySave(file, prepared.Jpeg);
            RecentFailures.TryRemove(r.Path, out _);
            return prepared.Jpeg;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            LastErrors[r.Path] = ex.Message;
            if (RecentFailures.TryAdd(r.Path, DateTime.Now)) Log.Error($"No thumbnail for {r.Path}", ex);
            else RecentFailures[r.Path] = DateTime.Now;
            return null;
        }
        finally
        {
            MakeGate.Release();
        }
    }

    /// <summary>Saves a thumbnail from an image already prepared during processing (cheap, avoids decoding twice).</summary>
    public static void SaveFromPrepared(string uid, byte[] preparedJpeg)
    {
        if (uid.Length == 0) return;
        var file = Path.Combine(Dir, uid + ".jpg");
        if (File.Exists(file)) return;
        try
        {
            TrySave(file, ImagePrep.FromBytes(preparedJpeg, Size).Jpeg);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save thumbnail", ex);
        }
    }

    static void TrySave(string file, byte[] jpeg)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = $"{file}.{Environment.CurrentManagedThreadId}.tmp";
            File.WriteAllBytes(tmp, jpeg);
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error("Could not save thumbnail", ex);
        }
    }

    /// <summary>
    /// Turns JPEG bytes into a picture WPF can show. The pixels are decoded with ImageSharp and handed to WPF
    /// directly, so this does not depend on Windows' picture decoders (which failed on at least one PC).
    /// </summary>
    /// <summary>Why the last ToBitmap call failed (shown in "Copy details").</summary>
    public static string? LastDisplayError { get; private set; }

    public static BitmapSource? ToBitmap(byte[]? jpeg)
    {
        if (jpeg == null || jpeg.Length == 0) return null;
        string first = "";
        try
        {
            using var img = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.Bgra32>(jpeg);
            var pixels = new byte[img.Width * img.Height * 4];
            img.CopyPixelDataTo(pixels);
            var bmp = BitmapSource.Create(img.Width, img.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, img.Width * 4);
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            first = $"ImageSharp: {ex.GetType().Name}: {ex.Message}";
            Log.Error("Could not display a picture (ImageSharp)", ex);
        }
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(jpeg);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            LastDisplayError = $"{first} | Windows: {ex.GetType().Name}: {ex.Message}";
            Log.Error("Could not display a picture (Windows)", ex);
            return null;
        }
    }
}
