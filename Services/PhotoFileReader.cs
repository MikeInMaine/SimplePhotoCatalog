using System.IO;

namespace SimplePhoto.Services;

/// <summary>The file's data didn't arrive in time (slow or stuck network or drive), or the picture took far too long to open.</summary>
public sealed class FileStalledException(string message) : TimeoutException(message);

/// <summary>The file is far bigger than any photo, so it isn't read at all.</summary>
public sealed class FileTooBigException(string message) : IOException(message);

/// <summary>
/// Reads whole photo files without ever getting stuck. Windows can wait for minutes, or forever, on a network folder
/// or a failing drive, and such a wait can't always be interrupted. So the reading happens on the side: when no new
/// data arrives for a while, or the user presses Stop, we stop waiting for it and carry on.
/// </summary>
public static class PhotoFileReader
{
    /// <summary>Give up when no new data has arrived for this long. A slow but steady file is allowed to finish.</summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Bigger picture files are skipped (videos are handled separately and may be any size). Even huge panoramas and RAW
    /// files stay well under this. Reading a multi-gigabyte file would tie up the network, the drive and the memory.
    /// </summary>
    public const long MaxPictureBytes = 500L * 1024 * 1024;

    /// <summary>True when this picture file is too big to be a real photo. False if the size can't be read.</summary>
    public static bool IsTooBig(string path)
    {
        try { return new FileInfo(path).Length > MaxPictureBytes; }
        catch { return false; }
    }

    /// <param name="waiting">Called about once a second, once it's taking noticeably long, with text such as "1.2 of 4.0 MB, 0:12".</param>
    public static Task<byte[]> ReadAsync(string path, CancellationToken ct, Action<string>? waiting = null) =>
        // Share everything: other programs (sync tools, antivirus, viewers) may have the file open.
        ReadAsync(path, () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous),
            StallLimit, ct, waiting);

    public static async Task<byte[]> ReadAsync(string path, Func<Stream> open, TimeSpan stallLimit, CancellationToken ct, Action<string>? waiting = null)
    {
        long received = 0, size = -1;
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = giveUp.Token;
        var read = Task.Factory.StartNew(async () =>
        {
            using var s = open();
            Volatile.Write(ref size, s.Length);
            if (s.Length > MaxPictureBytes)
                throw new FileTooBigException($"This file is {s.Length / 1073741824.0:0.0} GB, which is far too big for a photo, so it was skipped. " +
                    "It may be damaged, or be something else with a photo's file name.");
            using var ms = new MemoryStream((int)s.Length);
            var buffer = new byte[1 << 17];
            int n;
            while ((n = await s.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                ms.Write(buffer, 0, n);
                Interlocked.Add(ref received, n);
            }
            return ms.ToArray();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        var total = System.Diagnostics.Stopwatch.StartNew();
        var sinceData = System.Diagnostics.Stopwatch.StartNew();
        long seen = -1;
        string Amount() => Volatile.Read(ref size) < 0 ? "the file hasn't opened yet"
            : $"{Volatile.Read(ref received) / 1048576.0:0.0} of {Volatile.Read(ref size) / 1048576.0:0.0} MB";
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(1), ct)).ConfigureAwait(false) == read)
                {
                    var bytes = await read.ConfigureAwait(false);
                    if (total.Elapsed.TotalSeconds > 10) Log.Info($"Slow read: {path} took {total.Elapsed.TotalSeconds:0} s for {bytes.Length / 1048576.0:0.0} MB");
                    return bytes;
                }
                long now = Volatile.Read(ref received) + (Volatile.Read(ref size) >= 0 ? 1 : 0);
                if (now != seen) { seen = now; sinceData.Restart(); }
                if (total.Elapsed.TotalSeconds >= 5) waiting?.Invoke($"{Amount()}, {total.Elapsed:m\\:ss}");
                if (sinceData.Elapsed > stallLimit)
                {
                    Log.Info($"Gave up reading {path}: no data for {sinceData.Elapsed.TotalSeconds:0} s ({Amount()} after {total.Elapsed.TotalSeconds:0} s)");
                    throw new FileStalledException(
                        $"The file couldn't be read: no data arrived for {stallLimit.TotalSeconds:0} seconds ({Amount()}). " +
                        "The drive it's on may be slow, asleep or failing, or the network may be stuck. Try opening this photo in File Explorer.");
                }
            }
        }
        catch
        {
            giveUp.Cancel();
            // The read may still be stuck inside Windows; let it end by itself, quietly.
            _ = read.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            throw;
        }
    }
}
