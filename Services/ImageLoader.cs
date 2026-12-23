using System.IO;

namespace SimplePhoto.Services;

/// <summary>
/// Opens any supported photo as an upright JPEG of a given size. Uses Windows' own image decoders first;
/// for RAW files Windows can't open, it uses the JPEG preview the camera stored inside the file (via ExifTool).
/// </summary>
public static class ImageLoader
{
    static bool IsHeif(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".heic" or ".heif" or ".hif" or ".avif";

    static bool IsRaw(string path) => PhotoScanner.KindOf(path) == PhotoKind.Sidecar && !IsHeif(path);

    public static async Task<ImagePrep.Prepared> LoadUprightAsync(string path, int maxEdge, ExifTool? exif,
        CancellationToken ct, bool preferSmallPreview = false, Action<string>? waiting = null)
    {
        // Videos: a single frame for thumbnails; a grid of frames spread through the video otherwise.
        if (PhotoScanner.IsVideo(path))
        {
            try
            {
                return preferSmallPreview ? await VideoTools.PosterAsync(path, maxEdge, ct) : await VideoTools.SheetAsync(path, maxEdge, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException("This video couldn't be opened. Technical details: " + ex.Message, ex);
            }
        }

        bool tooBig;
        try { tooBig = await Task.Run(() => PhotoFileReader.IsTooBig(path), ct).WaitAsync(PhotoFileReader.StallLimit, ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw new FileStalledException($"Windows got no answer about this file for {PhotoFileReader.StallLimit.TotalSeconds:0} seconds."); }
        if (tooBig)
            return await ImagePrep.FromFileAsync(path, maxEdge, ct); // reports the size and reads nothing

        bool canUsePreview = IsRaw(path) && exif is { Exists: true };

        // For thumbnails of RAW files, the embedded preview is much faster than decoding the RAW.
        if (canUsePreview && preferSmallPreview)
        {
            var fast = await TryPreviewAsync(path, maxEdge, exif!, ct, preferSmall: true);
            if (fast != null) return fast;
        }

        try
        {
            return await ImagePrep.FromFileAsync(path, maxEdge, ct, waiting).ConfigureAwait(false);
        }
        catch (Exception first) when (first is not (OperationCanceledException or FileStalledException or FileTooBigException))
        {
            if (canUsePreview && !preferSmallPreview)
            {
                var viaPreview = await TryPreviewAsync(path, maxEdge, exif!, ct, preferSmall: false);
                if (viaPreview != null) return viaPreview;
            }
            if (IsHeif(path))
                throw new InvalidOperationException(
                    "Windows can't open this HEIC/HEIF photo. Install \"HEIF Image Extensions\" (free) from the Microsoft Store, then run again. " +
                    "Technical details: " + first.Message, first);
            throw new InvalidOperationException("This picture couldn't be opened. Technical details: " + first.Message, first);
        }
    }

    static async Task<ImagePrep.Prepared?> TryPreviewAsync(string path, int maxEdge, ExifTool exif, CancellationToken ct, bool preferSmall)
    {
        try
        {
            var preview = await exif.ExtractPreviewAsync(path, ct, preferSmall);
            if (preview == null) return null;
            var orientation = await exif.GetOrientationAsync(path, ct);
            return await Task.Run(() => ImagePrep.FromBytes(preview, maxEdge, orientation), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error($"Could not use the embedded preview of {path}", ex);
            return null;
        }
    }
}
