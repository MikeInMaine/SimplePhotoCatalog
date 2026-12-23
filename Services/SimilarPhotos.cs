using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace SimplePhoto.Services;


/// <summary>One photo in a set of similar photos, with a plain-language note on how it differs from the set's main photo.</summary>
public sealed record SimilarMember(PhotoRecord Photo, PhotoLook Look, bool IsMain, string Short, string Long);

public static class SimilarPhotos
{
    /// <summary>Two photos count as similar when at most this many of the 64 "look" bits differ.</summary>
    public const int Threshold = 12;

    /// <summary>Changes when the file changes, so its look is measured again.</summary>
    public static string StampOf(string file)
    {
        var fi = new FileInfo(file);
        return $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>Measures a photo from its thumbnail (already upright) plus the original file's size.</summary>
    public static PhotoLook Measure(long photoId, string file, byte[] thumbnailJpeg)
    {
        using var img = Image.Load<Rgb24>(thumbnailJpeg);
        // Original size in pixels (from the file header only; fast). RAW/HEIC may not be readable: 0 = unknown.
        int w = 0, h = 0;
        try
        {
            var info = Image.Identify(file);
            w = info.Width; h = info.Height;
            // The thumbnail is upright; turn the original's size the same way.
            if ((w > h) != (img.Width > img.Height) && w != h && img.Width != img.Height) (w, h) = (h, w);
        }
        catch { /* unknown size */ }

        // Measure on a fixed size so photos of different sizes are comparable.
        using var small = img.Clone(x => x.Resize(new ResizeOptions { Size = new Size(256, 256), Mode = ResizeMode.Max }));
        double sumL = 0, sumRg = 0, sumYb = 0, sumRg2 = 0, sumYb2 = 0;
        int sw = small.Width, sh = small.Height, n = sw * sh;
        var gray = new double[sw * sh];
        small.ProcessPixelRows(acc =>
        {
            for (int y = 0; y < acc.Height; y++)
            {
                var row = acc.GetRowSpan(y);
                for (int x = 0; x < row.Length; x++)
                {
                    var p = row[x];
                    double l = 0.299 * p.R + 0.587 * p.G + 0.114 * p.B;
                    gray[y * sw + x] = l;
                    sumL += l;
                    double rg = p.R - p.G, yb = 0.5 * (p.R + p.G) - p.B;
                    sumRg += rg; sumYb += yb; sumRg2 += rg * rg; sumYb2 += yb * yb;
                }
            }
        });
        double brightness = sumL / n;
        double mRg = sumRg / n, mYb = sumYb / n;
        double sdRg = Math.Sqrt(Math.Max(0, sumRg2 / n - mRg * mRg)), sdYb = Math.Sqrt(Math.Max(0, sumYb2 / n - mYb * mYb));
        double colorfulness = Math.Sqrt(sdRg * sdRg + sdYb * sdYb) + 0.3 * Math.Sqrt(mRg * mRg + mYb * mYb);

        // Sharpness: how much detail there is (variance of the Laplacian).
        double lapSum = 0, lapSum2 = 0; int lapN = 0;
        for (int y = 1; y < sh - 1; y++)
            for (int x = 1; x < sw - 1; x++)
            {
                double v = 4 * gray[y * sw + x] - gray[y * sw + x - 1] - gray[y * sw + x + 1] - gray[(y - 1) * sw + x] - gray[(y + 1) * sw + x];
                lapSum += v; lapSum2 += v * v; lapN++;
            }
        double sharpness = lapN == 0 ? 0 : lapSum2 / lapN - Math.Pow(lapSum / lapN, 2);

        // "Look" fingerprint (difference hash): 9x8 grey picture, each bit = is this pixel brighter than its right neighbour.
        using var tiny = img.CloneAs<L8>();
        tiny.Mutate(x => x.Resize(9, 8));
        ulong hash = 0; int bit = 0;
        tiny.ProcessPixelRows(acc =>
        {
            for (int y = 0; y < 8; y++)
            {
                var row = acc.GetRowSpan(y);
                for (int x = 0; x < 8; x++, bit++)
                    if (row[x].PackedValue > row[x + 1].PackedValue) hash |= 1UL << bit;
            }
        });

        return new PhotoLook(photoId, hash, w, h, new FileInfo(file).Length, brightness, colorfulness, sharpness, StampOf(file));
    }

    public static int Distance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);

    /// <summary>Groups photos that look alike. Each set is ordered: main photo (largest) first.</summary>
    public static List<List<SimilarMember>> FindSets(IReadOnlyList<(PhotoRecord Photo, PhotoLook Look)> photos)
    {
        int n = photos.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        var pairs = new System.Collections.Concurrent.ConcurrentBag<(int, int)>();
        Parallel.For(0, n, i =>
        {
            var hi = photos[i].Look.Hash;
            for (int j = i + 1; j < n; j++)
                if (Distance(hi, photos[j].Look.Hash) <= Threshold) pairs.Add((i, j));
        });
        foreach (var (i, j) in pairs) { int a = Find(i), b = Find(j); if (a != b) parent[b] = a; }

        var sets = new List<List<SimilarMember>>();
        foreach (var g in Enumerable.Range(0, n).GroupBy(Find).Where(g => g.Count() > 1))
        {
            var members = g.Select(i => photos[i])
                .OrderByDescending(p => p.Look.Pixels).ThenByDescending(p => p.Look.Colorfulness >= 6).ThenByDescending(p => p.Look.FileSize).ToList();
            var main = members[0];
            var list = new List<SimilarMember>();
            foreach (var m in members)
            {
                bool isMain = ReferenceEquals(m.Photo, main.Photo);
                var (s, l) = isMain ? MainNote(m) : Compare(m, main);
                list.Add(new SimilarMember(m.Photo, m.Look, isMain, s, l));
            }
            sets.Add(list);
        }
        return sets.OrderByDescending(s => s.Count).ThenBy(s => s[0].Photo.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string Size(PhotoLook l) => l.Width > 0 ? $"{l.Width:N0}×{l.Height:N0}" : "size unknown";

    static string Bytes(long b) => b >= 1_000_000 ? $"{b / 1_000_000.0:0.0} MB" : $"{Math.Max(1, b / 1000):N0} KB";

    static string Type(PhotoRecord p) => Path.GetExtension(p.Path).TrimStart('.').ToUpperInvariant();

    static (string, string) MainNote((PhotoRecord Photo, PhotoLook Look) m) =>
        ("main photo (largest file)",
         $"This is the main photo of this set (the largest, best-quality file): {Size(m.Look)} pixels, {Bytes(m.Look.FileSize)}, {Type(m.Photo)}.\n" +
         "The other photos in the set are compared with this one.");

    /// <summary>How "other" differs from the set's main photo, as a short note and a full explanation.</summary>
    static (string Short, string Long) Compare((PhotoRecord Photo, PhotoLook Look) o, (PhotoRecord Photo, PhotoLook Look) m)
    {
        var shortParts = new List<string>();
        var lines = new List<string>();
        int dist = Distance(o.Look.Hash, m.Look.Hash);
        bool exact = o.Photo.ImageHash.Length == 64 && o.Photo.ImageHash == m.Photo.ImageHash;

        if (exact) { shortParts.Add("exact copy"); lines.Add("Exactly the same picture (an exact duplicate)."); }
        else if (dist <= 2) lines.Add("Looks practically identical.");
        else if (dist <= 6) lines.Add("Looks nearly identical.");
        else lines.Add("Looks similar (for example the same scene, taken moments apart, or edited).");

        // Size and shape
        if (o.Look.Width > 0 && m.Look.Width > 0 && !exact)
        {
            double ar(PhotoLook l) => (double)l.Width / l.Height;
            bool cropped = Math.Abs(ar(o.Look) - ar(m.Look)) > 0.03;
            if (o.Look.Pixels < m.Look.Pixels * 0.9)
            {
                shortParts.Add("smaller");
                lines.Add($"Smaller: {Size(o.Look)} pixels instead of {Size(m.Look)} ({100.0 * o.Look.Pixels / m.Look.Pixels:0}% as many pixels).");
            }
            else if (o.Look.Pixels > m.Look.Pixels * 1.1) lines.Add($"Larger: {Size(o.Look)} pixels instead of {Size(m.Look)}.");
            else lines.Add($"Same size: {Size(o.Look)} pixels.");
            if (cropped) { shortParts.Add("cropped differently"); lines.Add("A different shape, so it was probably cropped."); }
        }
        else if (!exact) lines.Add($"Size: {Size(o.Look)} (main photo: {Size(m.Look)}).");

        if (!exact)
        {
            double db = o.Look.Brightness - m.Look.Brightness;
            if (db > 8) { shortParts.Add("brighter"); lines.Add("Brighter."); }
            else if (db < -8) { shortParts.Add("darker"); lines.Add("Darker."); }

            if (o.Look.Colorfulness < 6 && m.Look.Colorfulness >= 15) { shortParts.Add("black and white"); lines.Add("Black and white (the main photo is in color)."); }
            else if (o.Look.Colorfulness > m.Look.Colorfulness * 1.25 + 3) { shortParts.Add("more colorful"); lines.Add("More colorful (stronger colors)."); }
            else if (o.Look.Colorfulness < m.Look.Colorfulness * 0.8 - 3) { shortParts.Add("less colorful"); lines.Add("Less colorful (paler colors)."); }

            if (m.Look.Sharpness > 0)
            {
                double r = o.Look.Sharpness / m.Look.Sharpness;
                if (r < 0.6) { shortParts.Add("blurrier"); lines.Add("Less sharp (blurrier or lower quality)."); }
                else if (r > 1.6) { shortParts.Add("sharper"); lines.Add("Sharper (more fine detail)."); }
            }
        }

        if (!string.Equals(Type(o.Photo), Type(m.Photo), StringComparison.OrdinalIgnoreCase))
        {
            shortParts.Add($"{Type(o.Photo)} file");
            lines.Add($"Different file type: {Type(o.Photo)} instead of {Type(m.Photo)}.");
        }
        lines.Add($"File size: {Bytes(o.Look.FileSize)} (main photo: {Bytes(m.Look.FileSize)}).");
        if (!string.Equals(o.Photo.Folder, m.Photo.Folder, StringComparison.OrdinalIgnoreCase))
            lines.Add($"In a different folder: {(o.Photo.Folder.Length > 0 ? o.Photo.Folder : "(top level)")}.");

        if (shortParts.Count == 0) shortParts.Add(dist <= 6 ? "nearly identical" : "similar");
        return (string.Join(", ", shortParts), "Compared with the main photo of this set (" + m.Photo.FileName + "):\n• " + string.Join("\n• ", lines));
    }
}
