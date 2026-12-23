using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace SimplePhoto.Services;

/// <summary>
/// Gets still frames out of videos with the bundled ffmpeg (free, runs on this PC). Videos are only read, never changed.
/// </summary>
public static class VideoTools
{
    /// <summary>How many frames the AI sees per video.</summary>
    public const int SheetFrames = 6;

    public static string FfmpegPath =>
        Environment.GetEnvironmentVariable("SIMPLEPHOTO_FFMPEG") is { Length: > 0 } p ? p
        : Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

    public sealed record VideoInfo(TimeSpan Duration, DateTime? Created, int Width, int Height);

    static readonly SemaphoreSlim Gate = new(2); // at most two ffmpeg at a time

    /// <summary>Length, recording date and size of a video.</summary>
    public static async Task<VideoInfo> GetInfoAsync(string path, CancellationToken ct)
    {
        var (_, _, err) = await RunAsync(["-hide_banner", "-i", path], ct, TimeSpan.FromSeconds(60));
        var dur = Regex.Match(err, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        if (!dur.Success)
        {
            var reason = err.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "unknown reason";
            throw new InvalidOperationException("This video couldn't be read: " + reason);
        }
        var duration = TimeSpan.FromHours(int.Parse(dur.Groups[1].Value)) + TimeSpan.FromMinutes(int.Parse(dur.Groups[2].Value))
                       + TimeSpan.FromSeconds(double.Parse(dur.Groups[3].Value, CultureInfo.InvariantCulture));
        DateTime? created = null;
        var ctm = Regex.Match(err, @"creation_time\s*:\s*(\S+)");
        if (ctm.Success && DateTime.TryParse(ctm.Groups[1].Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var c) && c.Year > 1971)
            created = c.ToLocalTime();
        int w = 0, h = 0;
        var size = Regex.Match(err, @"Video:.*?(\d{2,5})x(\d{2,5})");
        if (size.Success) { w = int.Parse(size.Groups[1].Value); h = int.Parse(size.Groups[2].Value); }
        return new VideoInfo(duration, created, w, h);
    }

    /// <summary>One upright frame as JPEG bytes (the longest side at most maxEdge).</summary>
    public static async Task<byte[]> FrameAsync(string path, TimeSpan at, int maxEdge, CancellationToken ct)
    {
        var sec = Math.Max(0, at.TotalSeconds).ToString("0.###", CultureInfo.InvariantCulture);
        var scale = $"scale='min({maxEdge},iw)':'min({maxEdge},ih)':force_original_aspect_ratio=decrease";
        var (exit, bytes, err) = await RunAsync(
            ["-hide_banner", "-loglevel", "error", "-ss", sec, "-i", path, "-frames:v", "1", "-vf", scale,
             "-q:v", "3", "-f", "image2pipe", "-vcodec", "mjpeg", "pipe:1"], ct, TimeSpan.FromMinutes(2));
        if (bytes.Length < 100)
            throw new InvalidOperationException($"Couldn't get a frame from this video (ffmpeg {exit}): {err.Trim()}");
        return bytes;
    }

    /// <summary>A single frame for the thumbnail (about a third of the way in, past any fade-in).</summary>
    public static async Task<ImagePrep.Prepared> PosterAsync(string path, int maxEdge, CancellationToken ct)
    {
        var info = await GetInfoAsync(path, ct);
        var frame = await FrameAsync(path, info.Duration * (info.Duration.TotalSeconds > 3 ? 0.3 : 0.0), maxEdge, ct);
        var p = ImagePrep.FromBytes(frame, maxEdge);
        return p with { DateTaken = info.Created ?? p.DateTaken };
    }

    /// <summary>
    /// A grid of frames spread through the video, in time order (left to right, top to bottom).
    /// This is what the AI describes, so it sees the whole video in one picture.
    /// </summary>
    public static async Task<ImagePrep.Prepared> SheetAsync(string path, int maxEdge, CancellationToken ct)
    {
        var info = await GetInfoAsync(path, ct);
        int n = info.Duration.TotalSeconds < 2 ? 1 : SheetFrames;
        var frames = new List<Image<Rgb24>>();
        try
        {
            for (int i = 0; i < n; i++)
            {
                var at = n == 1 ? TimeSpan.Zero : info.Duration * ((i + 0.5) / n);
                try
                {
                    var bytes = await FrameAsync(path, at, maxEdge / 2, ct);
                    frames.Add(Image.Load<Rgb24>(bytes));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (frames.Count == 0 && i == n - 1) throw;
                    Log.Error($"Skipped a frame of {path} at {at}", ex);
                }
            }
            if (frames.Count == 0) throw new InvalidOperationException("Couldn't get any frames from this video.");

            // Up to 3 frames per row.
            int cols = Math.Min(3, frames.Count);
            int rows = (frames.Count + cols - 1) / cols;
            const int gap = 6;
            double cellW = frames[0].Width, cellH = frames[0].Height;
            double totalW = cols * cellW + (cols - 1) * gap, totalH = rows * cellH + (rows - 1) * gap;
            double scale = Math.Min(1.0, maxEdge / Math.Max(totalW, totalH));
            int cw = Math.Max(1, (int)(cellW * scale)), ch = Math.Max(1, (int)(cellH * scale));
            using var sheet = new Image<Rgb24>(cols * cw + (cols - 1) * gap, rows * ch + (rows - 1) * gap, new Rgb24(255, 255, 255));
            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                f.Mutate(x => x.Resize(new ResizeOptions { Size = new Size(cw, ch), Mode = ResizeMode.Max }));
                int x0 = (i % cols) * (cw + gap) + (cw - f.Width) / 2, y0 = (i / cols) * (ch + gap) + (ch - f.Height) / 2;
                sheet.Mutate(x => x.DrawImage(f, new Point(x0, y0), 1f));
            }
            using var ms = new MemoryStream();
            sheet.SaveAsJpeg(ms, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = 85 });
            var len = info.Duration.TotalHours >= 1 ? info.Duration.ToString(@"h\:mm\:ss") : info.Duration.ToString(@"m\:ss");
            var note = frames.Count == 1
                ? $"This image is a still frame from a short video ({len} long). Describe the video."
                : $"This image is a grid of {frames.Count} still frames taken in time order from one video ({len} long): " +
                  "left to right, then top to bottom. Describe the video as a whole: what happens, who and what is in it, and the setting. " +
                  "Don't mention the grid or the frames; the title should describe the video. Include the keyword \"video\".";
            return new ImagePrep.Prepared(ms.ToArray(), info.Created, note);
        }
        finally
        {
            foreach (var f in frames) f.Dispose();
        }
    }

    /// <summary>Runs ffmpeg; returns exit code, standard output bytes and error text.</summary>
    static async Task<(int Exit, byte[] Out, string Err)> RunAsync(IReadOnlyList<string> args, CancellationToken ct, TimeSpan timeout)
    {
        var exe = FfmpegPath;
        if (!File.Exists(exe)) throw new FileNotFoundException("The video tool (ffmpeg) is missing from SimplePhotoCatalog's folder: " + exe);
        await Gate.WaitAsync(ct);
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            using var outMs = new MemoryStream();
            var outTask = p.StandardOutput.BaseStream.CopyToAsync(outMs, ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("The video tool took too long on this video.");
            }
            await outTask;
            var err = await errTask;
            return (p.ExitCode, outMs.ToArray(), err);
        }
        finally { Gate.Release(); }
    }
}
