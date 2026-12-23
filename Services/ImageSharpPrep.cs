using System.Globalization;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace SimplePhoto.Services;

/// <summary>
/// Opens common formats (JPEG, PNG, WebP, TIFF, BMP, GIF) with ImageSharp, a fully managed decoder.
/// This avoids Windows imaging (WIC) threading quirks; WIC is only used as a backup and for HEIC/RAW.
/// </summary>
public static class ImageSharpPrep
{
    /// <summary>Returns an upright JPEG no larger than maxEdge, plus the date taken if known. Throws if it can't decode.</summary>
    public static (byte[] Jpeg, DateTime? DateTaken) Prepare(byte[] bytes, int maxEdge, ushort fallbackOrientation = 1)
    {
        // TargetSize lets the JPEG decoder decode at reduced size directly (fast, low memory).
        // Only when the image is bigger than needed (TargetSize would otherwise also enlarge small images).
        var info = Image.Identify(bytes);
        var options = Math.Max(info.Width, info.Height) > maxEdge
            ? new DecoderOptions { TargetSize = new Size(maxEdge, maxEdge) }
            : new DecoderOptions();
        using var img = Image.Load<Rgba32>(options, bytes);

        DateTime? dateTaken = null;
        var exif = img.Metadata.ExifProfile;
        if (exif != null)
        {
            if (exif.TryGetValue(ExifTag.DateTimeOriginal, out var dto) && TryParseExifDate(dto.Value, out var d1)) dateTaken = d1;
            else if (exif.TryGetValue(ExifTag.DateTime, out var dt) && TryParseExifDate(dt.Value, out var d2)) dateTaken = d2;
        }

        // Embedded RAW previews usually have no rotation flag of their own; use the RAW file's flag then.
        if (fallbackOrientation > 1)
        {
            bool hasOwn = exif != null && exif.TryGetValue(ExifTag.Orientation, out var own) && own.Value > 1;
            if (!hasOwn)
            {
                img.Metadata.ExifProfile ??= new ExifProfile();
                img.Metadata.ExifProfile.SetValue(ExifTag.Orientation, fallbackOrientation);
            }
        }

        img.Mutate(x =>
        {
            x.AutoOrient();
            if (Math.Max(img.Width, img.Height) > maxEdge)
                x.Resize(new ResizeOptions { Size = new Size(maxEdge, maxEdge), Mode = ResizeMode.Max });
            x.BackgroundColor(Color.White); // transparent PNGs get a white background instead of black
        });

        img.Metadata.ExifProfile = null; // nothing personal (like GPS) travels with the copy
        img.Metadata.XmpProfile = null;
        img.Metadata.IptcProfile = null;
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms, new JpegEncoder { Quality = 85 });
        return (ms.ToArray(), dateTaken);
    }

    static bool TryParseExifDate(string? s, out DateTime d) =>
        DateTime.TryParseExact((s ?? "").Trim().TrimEnd('\0'), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
}
