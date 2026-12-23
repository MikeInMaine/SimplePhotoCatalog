using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SimplePhoto.Services;

/// <summary>
/// Makes a small JPEG copy of a photo (in memory only) to send to Claude.
/// Smaller images upload faster and cost less; 1568 px on the long side is the size Claude
/// works with anyway. The original file is only read, never changed.
/// </summary>
public static class ImagePrep
{

    /// <summary>VideoNote: for videos, tells the AI that the picture is a grid of frames from a video.</summary>
    public sealed record Prepared(byte[] Jpeg, DateTime? DateTaken, string? VideoNote = null);

    /// <summary>How long opening (decoding) one picture may take once its data is here.</summary>
    static readonly TimeSpan DecodeLimit = TimeSpan.FromMinutes(2);

    /// <summary>Reads and opens a photo. Never waits forever: see PhotoFileReader.</summary>
    public static async Task<Prepared> FromFileAsync(string path, int maxEdge, CancellationToken ct, Action<string>? waiting = null)
    {
        byte[] bytes;
        try { bytes = await PhotoFileReader.ReadAsync(path, ct, waiting).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not (OperationCanceledException or FileStalledException or FileTooBigException))
        {
            throw new IOException($"Could not read the file: {ex.GetType().Name}: {ex.Message}", ex);
        }
        try { return await Task.Run(() => FromFileBytes(bytes, maxEdge), ct).WaitAsync(DecodeLimit, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            Log.Info($"Gave up opening {path}: the picture ({bytes.Length:N0} bytes, {Sniff(bytes)}) wasn't decoded within {DecodeLimit.TotalSeconds:0} s");
            throw new InvalidOperationException($"The file was read, but the picture didn't open within {DecodeLimit.TotalMinutes:0} minutes. It may be damaged.");
        }
    }

    static Prepared FromFileBytes(byte[] bytes, int maxEdge)
    {
        if (bytes.Length == 0) throw new IOException("The file is empty (0 bytes). If it's in OneDrive, it may not be downloaded to this PC.");
        try
        {
            return FromBytes(bytes, maxEdge);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{ex.Message} [file is {bytes.Length:N0} bytes, content looks like: {Sniff(bytes)}]", ex);
        }
    }

    /// <summary>What the file really contains, judging by its first bytes (the extension can be wrong).</summary>
    public static string Sniff(byte[] b)
    {
        if (b.Length < 12) return "too small to be a picture";
        string Ascii(int start, int len) => new string(b.Skip(start).Take(len).Select(c => c is >= 32 and < 127 ? (char)c : '.').ToArray());
        if (b[0] == 0xFF && b[1] == 0xD8) return "JPEG";
        if (b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G') return "PNG";
        if (Ascii(0, 4) == "RIFF" && Ascii(8, 4) == "WEBP") return "WebP";
        if (Ascii(4, 4) == "ftyp") return "HEIC/AVIF-style image (brand '" + Ascii(8, 4) + "')";
        if (Ascii(0, 3) == "GIF") return "GIF";
        if ((b[0] == 0x49 && b[1] == 0x49) || (b[0] == 0x4D && b[1] == 0x4D)) return "TIFF/RAW";
        if (Ascii(0, 2) == "BM") return "BMP";
        if (b[0] == (byte)'<') return "text/HTML (not a picture; maybe a failed download)";
        return "unknown (starts with " + Convert.ToHexString(b, 0, 8) + ")";
    }

    /// <param name="fallbackOrientation">Rotation flag to use when the image itself has none
    /// (embedded RAW previews usually don't; the RAW file's own flag is passed in instead).</param>
    public static Prepared FromBytes(byte[] bytes, int maxEdge = 1568, ushort fallbackOrientation = 1)
    {
        // First choice: ImageSharp (JPEG, PNG, WebP, TIFF, BMP, GIF). Windows' decoder is the backup and handles HEIC/RAW.
        Exception? first = null;
        try
        {
            var (jpeg, date) = ImageSharpPrep.Prepare(bytes, maxEdge, fallbackOrientation);
            return new Prepared(jpeg, date);
        }
        catch (Exception ex)
        {
            first = ex; // not a format ImageSharp knows (e.g. HEIC, RAW) or unusual file: try Windows
        }
        try
        {
            return FromBytesWic(bytes, maxEdge, fallbackOrientation);
        }
        catch (Exception wicError)
        {
            throw new InvalidOperationException(
                $"ImageSharp: {first?.GetType().Name}: {first?.Message} | Windows: {wicError.GetType().Name}: {wicError.Message}", wicError);
        }
    }

    static Prepared FromBytesWic(byte[] bytes, int maxEdge, ushort fallbackOrientation)
    {
        // 1) Read size, orientation and date without decoding the whole image.
        int width, height;
        ushort orientation = 1;
        DateTime? dateTaken = null;
        using (var ms = new MemoryStream(bytes, writable: false))
        {
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
            try
            {
                if (frame.Metadata is BitmapMetadata md)
                {
                    if (md.GetQuery("System.Photo.Orientation") is ushort o) orientation = o;
                    if (DateTime.TryParse(md.DateTaken, out var dt)) dateTaken = dt;
                }
            }
            catch
            {
                // Some formats have no readable metadata; that is fine.
            }
        }

        if (orientation <= 1 && fallbackOrientation > 1) orientation = fallbackOrientation;

        // 2) Decode directly at the reduced size (much faster and lighter on memory for big photos).
        var bmp = new BitmapImage();
        using (var ms = new MemoryStream(bytes, writable: false))
        {
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.StreamSource = ms;
            if (Math.Max(width, height) > maxEdge)
            {
                if (width >= height) bmp.DecodePixelWidth = maxEdge;
                else bmp.DecodePixelHeight = maxEdge;
            }
            bmp.EndInit();
        }
        bmp.Freeze();

        // 3) Apply the camera's rotation flag so Claude sees the photo the right way up.
        BitmapSource source = bmp;
        var transform = OrientationTransform(orientation);
        if (transform != null)
        {
            var tb = new TransformedBitmap(bmp, transform);
            tb.Freeze();
            source = tb;
        }

        // 4) Encode as JPEG.
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var outStream = new MemoryStream();
        encoder.Save(outStream);
        return new Prepared(outStream.ToArray(), dateTaken);
    }

    static Transform? OrientationTransform(ushort orientation) => orientation switch
    {
        2 => new ScaleTransform(-1, 1),
        3 => new RotateTransform(180),
        4 => new ScaleTransform(1, -1),
        5 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(270) } },
        6 => new RotateTransform(90),
        7 => new TransformGroup { Children = { new ScaleTransform(-1, 1), new RotateTransform(90) } },
        8 => new RotateTransform(270),
        _ => null,
    };
}
