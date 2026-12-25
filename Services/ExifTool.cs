using System.Diagnostics;
using System.IO;
using System.Text;

namespace SimplePhoto.Services;

/// <summary>
/// Runs ExifTool to write Title / Description / Keywords. One short ExifTool run per photo.
/// Arguments go through a UTF-8 argument file so names and text with accents work.
/// </summary>
public sealed class ExifTool
{
    readonly string _exePath;

    public ExifTool(string exePath) => _exePath = exePath;

    public bool Exists => File.Exists(_exePath);

    public string ExePath => _exePath;

    /// <summary>Writes the metadata and returns the file that was changed (the photo itself or its .xmp sidecar).</summary>
    public async Task<string> WriteAsync(string photoPath, PhotoKind kind, string title, string description,
        IReadOnlyList<string> keywords, CancellationToken ct,
        IReadOnlyList<string>? people = null, IReadOnlyList<string>? removedPeople = null, string? identifier = null)
    {
        people ??= [];
        removedPeople ??= [];
        // People's names are added as keywords too, so they show up as Tags in Windows and other programs.
        keywords = keywords.Concat(people).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var target = kind is PhotoKind.Sidecar or PhotoKind.Video ? SidecarPathFor(photoPath) : photoPath;

        var args = new List<string> { "-overwrite_original", "-P", "-m" };
        // XMP (read by Lightroom, Windows, Apple Photos, Google Photos, digiKam, ...)
        args.Add($"-XMP-dc:Title={title}");
        args.Add($"-XMP-dc:Description={description}");
        // SimplePhotoCatalog's permanent ID for this photo, so it is recognized even after being moved or renamed.
        if (!string.IsNullOrEmpty(identifier)) args.Add($"-XMP-dc:Identifier={identifier}");
        foreach (var k in keywords)
        {
            // "-=" then "+=" adds the keyword without creating duplicates and keeps existing keywords.
            args.Add($"-XMP-dc:Subject-={k}");
            args.Add($"-XMP-dc:Subject+={k}");
        }
        // Standard "person shown in the image" field, plus taking out names that no longer apply.
        foreach (var gone in removedPeople)
        {
            args.Add($"-XMP-dc:Subject-={gone}");
            args.Add($"-XMP-iptcExt:PersonInImage-={gone}");
        }
        foreach (var name in people)
        {
            args.Add($"-XMP-iptcExt:PersonInImage-={name}");
            args.Add($"-XMP-iptcExt:PersonInImage+={name}");
        }
        // IPTC (older standard, still read by many programs) — only for formats that support it.
        if (kind == PhotoKind.InPlaceWithIptc)
        {
            args.Add("-codedcharacterset=utf8");
            args.Add($"-IPTC:ObjectName={Truncate(title, 64)}");
            args.Add($"-IPTC:Caption-Abstract={Truncate(description, 2000)}");
            foreach (var gone in removedPeople) args.Add($"-IPTC:Keywords-={Truncate(gone, 64)}");
            foreach (var k in keywords)
            {
                var kw = Truncate(k, 64);
                args.Add($"-IPTC:Keywords-={kw}");
                args.Add($"-IPTC:Keywords+={kw}");
            }
        }
        args.Add(target);

        var (exit, stdout, stderr) = await RunAsync(args, TimeSpan.FromSeconds(90), ct);
        bool ok = exit == 0 && (stdout.Contains("1 image files updated") || stdout.Contains("1 image files created"));
        if (!ok)
        {
            var msg = FirstLine(stderr);
            if (msg.Length == 0) msg = FirstLine(stdout);
            throw new InvalidOperationException($"ExifTool could not write metadata: {(msg.Length > 0 ? msg : $"exit code {exit}")}");
        }
        return target;
    }

    public sealed record Identity(string ImageHash, string Identifier);

    /// <summary>
    /// Reads a fingerprint of the picture itself (a hash of the image data only, so it does not change when
    /// metadata is written) plus any XMP Identifier, for many files at once. Files ExifTool can't read are left out.
    /// </summary>
    public async Task<Dictionary<string, Identity>> ReadIdentitiesAsync(IReadOnlyList<string> paths, CancellationToken ct, TimeSpan? timeout = null,
        Action<int, string>? onFile = null)
    {
        var result = new Dictionary<string, Identity>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return result;
        var args = new List<string> { "-api", "ImageHashType=SHA256", "-ImageDataHash", "-XMP-dc:Identifier", "-json", "-q", "-q", "-progress" };
        args.AddRange(paths);
        var (_, stdout, _) = await RunAsync(args, timeout ?? TimeSpan.FromMinutes(10), ct, onFile);
        // ExifTool may write paths with forward slashes on Windows, so compare normalized paths.
        static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');
        var byNorm = paths.GroupBy(Norm, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var json = stdout.Trim();
        int start = json.IndexOf('[');
        if (start < 0) return result;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json[start..]);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("SourceFile", out var sf)) continue;
                if (!byNorm.TryGetValue(Norm(sf.GetString() ?? ""), out var original)) continue;
                var hash = el.TryGetProperty("ImageDataHash", out var h) ? h.ToString() : "";
                var id = el.TryGetProperty("Identifier", out var i) ? i.ToString() : "";
                result[original] = new Identity(hash, id);
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            Log.Error("Could not read ExifTool fingerprint output", ex);
        }
        return result;
    }

    /// <summary>Reads date taken and GPS position for many files in one ExifTool run (reads only the file headers).</summary>
    public async Task<Dictionary<string, CaptureInfo>> ReadCaptureAsync(IReadOnlyList<string> paths, CancellationToken ct, TimeSpan? timeout = null,
        Action<int, string>? onFile = null)
    {
        var result = new Dictionary<string, CaptureInfo>(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return result;
        // -n: plain numbers (signed degrees). QuickTimeUTC: video dates are stored in UTC; show them in local time.
        var args = new List<string> { "-api", "QuickTimeUTC", "-n", "-json", "-q", "-q", "-progress",
            "-DateTimeOriginal", "-CreateDate", "-MediaCreateDate", "-ContentCreateDate",
            "-Composite:GPSLatitude", "-Composite:GPSLongitude", "-Composite:GPSAltitude" };
        args.AddRange(paths);
        var (_, stdout, _) = await RunAsync(args, timeout ?? TimeSpan.FromMinutes(3), ct, onFile);
        static string Norm(string p) => p.Replace('\\', '/').TrimEnd('/');
        var byNorm = paths.GroupBy(Norm, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var json = stdout.Trim();
        int start = json.IndexOf('[');
        if (start < 0) return result;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json[start..]);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("SourceFile", out var sf)) continue;
                if (!byNorm.TryGetValue(Norm(sf.GetString() ?? ""), out var original)) continue;
                string taken = "";
                foreach (var tag in new[] { "DateTimeOriginal", "CreateDate", "ContentCreateDate", "MediaCreateDate" })
                    if (el.TryGetProperty(tag, out var d) && ParseExifDate(d.ToString()) is { } dt) { taken = dt.ToString("yyyy-MM-ddTHH:mm:ss"); break; }
                double? lat = Num(el, "GPSLatitude"), lon = Num(el, "GPSLongitude"), alt = Num(el, "GPSAltitude");
                // 0,0 is what some cameras write when they have no position.
                if (lat is null || lon is null || (Math.Abs(lat.Value) < 1e-6 && Math.Abs(lon.Value) < 1e-6)
                    || Math.Abs(lat.Value) > 90 || Math.Abs(lon.Value) > 180) { lat = lon = alt = null; }
                result[original] = new CaptureInfo(taken, taken.Length > 0 ? "camera" : "", lat, lon, alt);
            }
        }
        catch (System.Text.Json.JsonException ex)
        {
            Log.Error("Could not read ExifTool date/location output", ex);
        }
        return result;
    }

    static double? Num(System.Text.Json.JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == System.Text.Json.JsonValueKind.Number) return v.GetDouble();
        return double.TryParse(v.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>"2017:09:29 14:22:10" (maybe with fractions or a time zone after it) to a date. Empty/zero dates give null.</summary>
    public static DateTime? ParseExifDate(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length < 19 || s.StartsWith("0000", StringComparison.Ordinal)) return null;
        return DateTime.TryParseExact(s[..19], "yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var dt) && dt.Year >= 1826 ? dt : null;
    }

    /// <summary>
    /// Gets an embedded JPEG preview from a RAW file (used when Windows cannot decode the RAW itself).
    /// preferSmall: try the medium-size preview first (enough for thumbnails, much faster).
    /// </summary>
    public async Task<byte[]?> ExtractPreviewAsync(string photoPath, CancellationToken ct, bool preferSmall = false)
    {
        string[] tags = preferSmall
            ? ["-PreviewImage", "-JpgFromRaw", "-OtherImage", "-ThumbnailImage"]
            : ["-JpgFromRaw", "-PreviewImage", "-OtherImage", "-ThumbnailImage"];
        foreach (var tag in tags)
        {
            var bytes = await RunBinaryAsync(["-b", tag, photoPath], TimeSpan.FromSeconds(60), ct);
            if (bytes is { Length: > 1000 }) return bytes;
        }
        return null;
    }

    /// <summary>The photo's EXIF rotation flag (1 = upright) as stored in the file.</summary>
    public async Task<ushort> GetOrientationAsync(string photoPath, CancellationToken ct)
    {
        var (_, stdout, _) = await RunAsync(["-n", "-s3", "-Orientation", photoPath], TimeSpan.FromSeconds(30), ct);
        return ushort.TryParse(stdout.Trim(), out var o) && o is >= 1 and <= 8 ? o : (ushort)1;
    }

    public async Task<string> GetVersionAsync(CancellationToken ct = default)
    {
        var (exit, stdout, _) = await RunAsync(["-ver"], TimeSpan.FromSeconds(30), ct);
        return exit == 0 ? stdout.Trim() : "";
    }

    /// <summary>
    /// Sidecar name: "IMG_0001.xmp" (the convention used by Lightroom, Bridge and Capture One).
    /// If a different photo with the same base name also needs a sidecar (e.g. IMG_0001.CR2 and
    /// IMG_0001.HEIC), the full name is used instead ("IMG_0001.HEIC.xmp") so they do not collide.
    /// </summary>
    public static string SidecarPathFor(string photoPath)
    {
        // Videos always use the full name ("clip.MOV.xmp"): phones save "IMG_1.HEIC" + "IMG_1.MOV" pairs (Live Photos).
        if (PhotoScanner.IsVideo(photoPath)) return photoPath + ".xmp";
        var dir = Path.GetDirectoryName(photoPath)!;
        var baseName = Path.GetFileNameWithoutExtension(photoPath);
        var ext = Path.GetExtension(photoPath);
        bool clash = Directory.EnumerateFiles(dir, baseName + ".*")
            .Any(f => !string.Equals(Path.GetExtension(f), ext, StringComparison.OrdinalIgnoreCase)
                      && PhotoScanner.KindOf(f) == PhotoKind.Sidecar
                      && Path.GetFileNameWithoutExtension(f).Equals(baseName, StringComparison.OrdinalIgnoreCase));
        if (clash)
        {
            // The first one alphabetically keeps the plain name, others use the full name.
            var first = Directory.EnumerateFiles(dir, baseName + ".*")
                .Where(f => PhotoScanner.KindOf(f) == PhotoKind.Sidecar
                            && Path.GetFileNameWithoutExtension(f).Equals(baseName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .First();
            if (!string.Equals(first, photoPath, StringComparison.OrdinalIgnoreCase))
                return photoPath + ".xmp";
        }
        return Path.Combine(dir, baseName + ".xmp");
    }

    static string Truncate(string s, int maxBytes)
    {
        // IPTC limits are in bytes (UTF-8).
        if (Encoding.UTF8.GetByteCount(s) <= maxBytes) return s;
        var sb = new StringBuilder();
        foreach (var rune in s.EnumerateRunes())
        {
            if (Encoding.UTF8.GetByteCount(sb.ToString() + rune) > maxBytes) break;
            sb.Append(rune);
        }
        return sb.ToString();
    }

    static string FirstLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    ProcessStartInfo StartInfo(string argFile) => new()
    {
        FileName = _exePath,
        // -charset filename=utf8 makes ExifTool read Unicode file names from the argument file correctly on Windows.
        ArgumentList = { "-charset", "filename=utf8", "-@", argFile },
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        WorkingDirectory = Path.GetDirectoryName(_exePath) ?? "",
    };

    static string WriteArgFile(IEnumerable<string> args)
    {
        var path = Path.Combine(Path.GetTempPath(), $"simplephoto-{Guid.NewGuid():N}.args");
        File.WriteAllText(path, string.Join("\n", args) + "\n", new UTF8Encoding(false));
        return path;
    }

    /// <summary>With "-progress", ExifTool writes "======== C:/photos/a.jpg [3/42]" as it begins each file.</summary>
    static readonly System.Text.RegularExpressions.Regex ProgressLine = new(@"^=+ (.+) \[(\d+)/\d+\]\s*$");

    static async Task<string> ReadErrorsAsync(StreamReader reader, Action<int, string>? onFile, CancellationToken ct)
    {
        var other = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            var m = ProgressLine.Match(line);
            if (m.Success) onFile?.Invoke(int.Parse(m.Groups[2].Value) - 1, m.Groups[1].Value);
            else other.Append(line).Append('\n');
        }
        return other.ToString();
    }

    /// <param name="onFile">Called as each file begins: how many came before it, and its path. Not on the UI thread.</param>
    async Task<(int Exit, string Stdout, string Stderr)> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct,
        Action<int, string>? onFile = null)
    {
        if (!Exists) throw new FatalRunException($"ExifTool was not found at {_exePath}. Check Settings.");
        var argFile = WriteArgFile(args);
        try
        {
            using var p = new Process { StartInfo = StartInfo(argFile) };
            p.Start();
            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = ReadErrorsAsync(p.StandardError, onFile, ct);
            await WaitAsync(p, timeout, ct);
            return (p.ExitCode, await outTask, await errTask);
        }
        finally
        {
            TryDelete(argFile);
        }
    }

    async Task<byte[]?> RunBinaryAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        if (!Exists) throw new FatalRunException($"ExifTool was not found at {_exePath}. Check Settings.");
        var argFile = WriteArgFile(args);
        try
        {
            using var p = new Process { StartInfo = StartInfo(argFile) };
            p.StartInfo.StandardOutputEncoding = null;
            p.Start();
            using var ms = new MemoryStream();
            var copyTask = p.StandardOutput.BaseStream.CopyToAsync(ms, ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            await WaitAsync(p, timeout, ct);
            await copyTask;
            await errTask;
            return p.ExitCode == 0 ? ms.ToArray() : null;
        }
        finally
        {
            TryDelete(argFile);
        }
    }

    static async Task WaitAsync(Process p, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already exited */ }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("ExifTool took too long and was stopped.");
        }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* temp file, ignore */ }
    }
}
