using System.IO;

namespace SimplePhoto.Services;

public sealed record WorkItem(string Path, bool NeedsDescription, bool NeedsWrite, bool NeedsFaces = false);

public sealed record RunPlan(string Root, bool PreviewOnly, List<WorkItem> Items, int TotalFound, int AlreadyDone)
{
    /// <summary>Photos recognized as moved/renamed (they kept their description and names).</summary>
    public int Moved { get; init; }
    /// <summary>New files that are exact copies of an already-described photo (description reused, no AI needed).</summary>
    public int Copies { get; init; }
    /// <summary>Fingerprints of new files, saved once they get a database record.</summary>
    public Dictionary<string, ExifTool.Identity> NewIdentities { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Photos SimplePhotoCatalog knew about inside this folder whose files are gone (deleted, or moved out of it).</summary>
    public List<long> MissingIds { get; init; } = new();
    /// <summary>Date taken and location of new files, saved once they get a database record.</summary>
    public Dictionary<string, PhotoDatabase.CaptureRow> NewCapture { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>How many already-known photos got their date taken and location saved during this Start.</summary>
    public int CaptureSaved { get; init; }
    /// <summary>Set when dates and locations couldn't be saved (shown to the user; Start goes on anyway).</summary>
    public string? CaptureProblem { get; init; }

    public int ToDescribe => Items.Count(i => i.NeedsDescription);
    public int WriteOnly => Items.Count(i => !i.NeedsDescription && i.NeedsWrite);
    public int FacesOnly => Items.Count(i => !i.NeedsDescription && !i.NeedsWrite && i.NeedsFaces);
}

public sealed record RunProgress(int Done, int Total, int Errors, string Message);

public sealed record RunResult(int Described, int Written, int Errors, bool Cancelled, string? FatalError)
{
    /// <summary>Every problem of this run (kept in memory too, in case saving it to the library failed).</summary>
    public List<(string Path, string Folder, string Message)> Problems { get; init; } = new();
}

/// <summary>Scans a folder and processes each photo: describe with Claude, save to the database, write metadata.</summary>
public sealed class ProcessingRunner
{
    readonly IPhotoStore _db;
    readonly AppSettings _settings;

    public ProcessingRunner(IPhotoStore db, AppSettings settings)
    {
        _db = db;
        _settings = settings;
    }

    const string NoHash = "-"; // ExifTool couldn't fingerprint this file; don't try again every time

    /// <summary>
    /// Quick fingerprint of a video: SHA-256 of its size plus its first and last 4 MB. Videos are never changed
    /// by SimplePhotoCatalog (descriptions go into a separate .xmp file), so this stays the same when the video is moved.
    /// </summary>
    static string VideoFingerprint(string path)
    {
        const int chunk = 4 * 1024 * 1024;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        sha.AppendData(System.Text.Encoding.ASCII.GetBytes("SimplePhotoVideo1|" + fs.Length + "|"));
        var buf = new byte[chunk];
        int n = fs.ReadAtLeast(buf, (int)Math.Min(chunk, fs.Length), throwOnEndOfStream: false);
        sha.AppendData(buf, 0, n);
        if (fs.Length > chunk)
        {
            fs.Seek(Math.Max(chunk, fs.Length - chunk), SeekOrigin.Begin);
            n = fs.ReadAtLeast(buf, (int)Math.Min(chunk, fs.Length - fs.Position), throwOnEndOfStream: false);
            sha.AppendData(buf, 0, n);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>A real SHA-256 fingerprint: 64 hex characters. Anything else is never used for matching.</summary>
    static bool IsRealHash(string h) => h.Length == 64 && h.All(Uri.IsHexDigit);

    /// <summary>A moved photo keeps its file type, so only match files of the same type.</summary>
    static bool SameType(string a, string b) =>
        string.Equals(System.IO.Path.GetExtension(a).Replace(".jpeg", ".jpg", StringComparison.OrdinalIgnoreCase),
                      System.IO.Path.GetExtension(b).Replace(".jpeg", ".jpg", StringComparison.OrdinalIgnoreCase),
                      StringComparison.OrdinalIgnoreCase);

    /// <summary>The file being read now, for the end of a status line: if one is slow or stuck, its name stays visible.</summary>
    static string Current(string file) => file.Length == 0 ? "" : "  ·  " + file[(file.LastIndexOfAny(['/', '\\']) + 1)..];

    /// <summary>Drives and shares that didn't answer during this check, so each is waited for only once.</summary>
    readonly HashSet<string> _unreachable = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a file is there. Null: its drive or network share doesn't answer, so there's no telling.</summary>
    async Task<bool?> ExistsAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = Path.GetPathRoot(path) ?? "";
        if (_unreachable.Contains(root)) return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (await Task.Run(() => File.Exists(path), ct).WaitAsync(PhotoFileReader.StallLimit, ct)) return true;
            // "Not there" normally comes back at once. After a long wait, see if the whole drive or share is gone.
            if (sw.Elapsed < TimeSpan.FromSeconds(2)
                || await Task.Run(() => Directory.Exists(root), ct).WaitAsync(PhotoFileReader.StallLimit, ct)) return false;
        }
        catch (TimeoutException) { }
        _unreachable.Add(root);
        Log.Info($"{root} doesn't answer (waited {sw.Elapsed.TotalSeconds:0} seconds for {path})");
        return null;
    }

    /// <summary>
    /// Finds the photos and works out what each one needs. Can wait on the network, so never call it on the window's own thread.
    /// </summary>
    /// <param name="onlyFolders">When several folders were picked: only these folders (inside root) are looked at.</param>
    public async Task<RunPlan> PlanAsync(string root, bool previewOnly, IProgress<string> status, CancellationToken ct,
        IReadOnlyList<string>? onlyFolders = null)
    {
        status.Report("Looking for photos...");
        var scanFolders = onlyFolders is { Count: > 0 } ? onlyFolders : [root];
        var files = await Task.Run(() => scanFolders.SelectMany(f => PhotoScanner.FindPhotos(f, ct))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct);
        var fileSet = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        var rows = _db.GetIdentityRows();
        var rowByPath = rows.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var exif = new ExifTool(_settings.ResolveExifToolPath());
        int moved = 0, copies = 0;
        var newIdentities = new Dictionary<string, ExifTool.Identity>(StringComparer.OrdinalIgnoreCase);

        if (exif.Exists)
        {
            // 1) Fingerprint photos that don't have one yet (all photos once after upgrading; afterwards only new ones).
            var newFiles = files.Where(f => !rowByPath.ContainsKey(f)).ToList();
            var known = files.Where(f => rowByPath.TryGetValue(f, out var r) && r.ImageHash.Length == 0).ToList();
            var toFingerprint = newFiles.Concat(known).ToList();
            // Photos are fingerprinted with ExifTool (picture data only); videos with a quick fingerprint of their
            // beginning, end and size, because ExifTool would read the whole (possibly huge) video over the network.
            var videos = toFingerprint.Where(PhotoScanner.IsVideo).ToList();
            var pictures = toFingerprint.Where(f => !PhotoScanner.IsVideo(f)).ToList();
            int doneCount = 0;
            void Report(int before = 0, string file = "") => status.Report((known.Count > 50
                ? $"Fingerprinting photos so they can be recognized if moved (first time only)... {doneCount + before:N0} of {toFingerprint.Count:N0}"
                : $"Checking new photos... {doneCount + before:N0} of {toFingerprint.Count:N0}") + Current(file));
            foreach (var v in videos)
            {
                ct.ThrowIfCancellationRequested();
                Report(0, v);
                string hash;
                try { hash = await Task.Run(() => VideoFingerprint(v), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { Log.Error("Could not fingerprint video " + v, ex); hash = NoHash; }
                if (rowByPath.ContainsKey(v)) _db.SetIdentity(v, hash, "");
                else newIdentities[v] = new ExifTool.Identity(hash, "");
                doneCount++;
            }
            // Fingerprinting reads the whole file, so files far too big to be photos are left out.
            var tooBig = await Task.Run(() => pictures.Where(PhotoFileReader.IsTooBig).ToHashSet(StringComparer.OrdinalIgnoreCase), ct).WaitAsync(ct);
            foreach (var f in tooBig)
            {
                Log.Info("Not fingerprinted (too big to be a photo): " + f);
                if (rowByPath.ContainsKey(f)) _db.SetIdentity(f, NoHash, "");
                else newIdentities[f] = new ExifTool.Identity(NoHash, "");
                doneCount++;
            }
            pictures.RemoveAll(tooBig.Contains);
            const int batch = 50;
            for (int i = 0; i < pictures.Count; i += batch)
            {
                ct.ThrowIfCancellationRequested();
                Report();
                var chunk = pictures.Skip(i).Take(batch).ToList();
                Dictionary<string, ExifTool.Identity> ids;
                string reading = "";
                try
                {
                    ids = await exif.ReadIdentitiesAsync(chunk, ct, TimeSpan.FromMinutes(3), (n, f) => { reading = f; Report(n, f); });
                }
                catch (TimeoutException)
                {
                    // Something in this group is very slow (a huge file, or a slow network): do them one by one,
                    // and skip any single file that still takes too long instead of stopping everything.
                    Log.Info($"Fingerprinting {chunk.Count} files together took too long (it was reading {reading}); doing them one at a time");
                    ids = new(StringComparer.OrdinalIgnoreCase);
                    int oneByOne = 0;
                    foreach (var f in chunk)
                    {
                        ct.ThrowIfCancellationRequested();
                        Report(oneByOne++, f);
                        try
                        {
                            foreach (var kv in await exif.ReadIdentitiesAsync([f], ct, TimeSpan.FromSeconds(60))) ids[kv.Key] = kv.Value;
                        }
                        catch (TimeoutException) { Log.Info("Skipped fingerprint (too slow): " + f); }
                    }
                }
                doneCount += chunk.Count;
                foreach (var f in chunk)
                {
                    var id = ids.TryGetValue(f, out var x) ? x : new ExifTool.Identity("", "");
                    var hash = id.ImageHash.Length > 0 ? id.ImageHash : NoHash;
                    if (rowByPath.ContainsKey(f)) _db.SetIdentity(f, hash, id.Identifier);
                    else newIdentities[f] = id with { ImageHash = hash };
                }
            }

            // 2) Match new files against photos that disappeared from their old place (moved/renamed),
            //    or against photos that still exist (exact copies).
            if (newIdentities.Count > 0)
            {
                rows = _db.GetIdentityRows();
                // Only photos with the same picture can match. Looking for every file in the library could take
                // many minutes over a network, or far longer when part of it is switched off.
                var newHashes = newIdentities.Values.Select(i => i.ImageHash).Where(IsRealHash).ToHashSet();
                var candidates = rows.Where(r => newHashes.Contains(r.ImageHash)).ToList();
                var missing = new List<PhotoDatabase.IdentityRow>();
                var present = new List<PhotoDatabase.IdentityRow>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (i % 10 == 0) status.Report($"Comparing with photos already in the library... {i:N0} of {candidates.Count:N0}");
                    var r = candidates[i];
                    (fileSet.Contains(r.Path) || await ExistsAsync(r.Path, ct) == true ? present : missing).Add(r);
                }
                var missingByUid = missing.Where(r => r.Uid.Length > 0).ToDictionary(r => "SimplePhoto:" + r.Uid, StringComparer.OrdinalIgnoreCase);
                var missingByHash = missing.Where(r => IsRealHash(r.ImageHash)).GroupBy(r => r.ImageHash).ToDictionary(g => g.Key, g => new Queue<PhotoDatabase.IdentityRow>(g));
                var presentByHash = present.Where(r => IsRealHash(r.ImageHash) && r.HasDescription).GroupBy(r => r.ImageHash).ToDictionary(g => g.Key, g => g.First());
                var used = new HashSet<long>();

                foreach (var (path, id) in newIdentities.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    var folder = PhotoScanner.RelativeFolder(root, path);
                    PhotoDatabase.IdentityRow? match = null;
                    // The embedded ID only counts if the picture content is also identical (an ID can be copied
                    // into another file by editing software); the content fingerprint must always match exactly.
                    if (id.Identifier.Length > 0 && missingByUid.TryGetValue(id.Identifier, out var m1) && !used.Contains(m1.Id)
                        && IsRealHash(id.ImageHash) && m1.ImageHash == id.ImageHash && SameType(m1.Path, path)) match = m1;
                    else if (IsRealHash(id.ImageHash) && missingByHash.TryGetValue(id.ImageHash, out var q))
                    {
                        while (q.Count > 0 && match == null) { var c = q.Dequeue(); if (!used.Contains(c.Id) && SameType(c.Path, path)) match = c; }
                    }

                    if (match != null)
                    {
                        used.Add(match.Id);
                        // Metadata written inside the photo travels with it; a sidecar .xmp may have been left behind.
                        bool rewrite = (PhotoScanner.KindOf(path) is PhotoKind.Sidecar or PhotoKind.Video) && !File.Exists(ExifTool.SidecarPathFor(path));
                        _db.MovePhoto(match.Id, path, folder, rewrite);
                        _db.SetIdentity(path, id.ImageHash, id.Identifier);
                        moved++;
                        Log.Info($"Recognized moved photo: {match.Path} -> {path}");
                        continue;
                    }

                    PhotoDatabase.IdentityRow? source = null;
                    if (IsRealHash(id.ImageHash) && presentByHash.TryGetValue(id.ImageHash, out var p2)) source = p2;
                    if (source != null)
                    {
                        // A copy gets its own new ID; the copied ID in its metadata is replaced when written.
                        _db.CopyDescription(source.Id, path, folder, id.ImageHash, id.Identifier);
                        Log.Info($"Exact copy of {source.Path}: {path}");
                        copies++;
                    }
                }
            }
        }

        // 2b) Date taken and location (from inside the files; no AI). Once per photo, so it is kept in the
        //     library even if the file's dates change later. Never stops Start if it fails.
        var newCapture = new Dictionary<string, PhotoDatabase.CaptureRow>(StringComparer.OrdinalIgnoreCase);
        int captureSaved = 0;
        string? captureProblem = null;
        if (exif.Exists)
        {
            try { captureSaved = await ReadCaptureAsync(files, exif, newCapture, status, ct); }
            catch (OperationCanceledException) { throw; }
            catch (ServerUnavailableException) { throw; }
            catch (Exception ex)
            {
                Log.Error("Could not read dates and locations", ex);
                captureProblem = _db is RemotePhotoStore && ex is InvalidOperationException
                    ? "Dates and places couldn't be saved: SimplePhotoCatalog Server on the storage PC is an older version. Install SimplePhotoCatalog Server 0.9.0 or newer there."
                    : "Dates and places couldn't be saved: " + ex.Message;
            }
        }

        // 3) Photos inside this folder that SimplePhotoCatalog knows about but whose files are gone.
        var prefixes = scanFolders.Select(f => f.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar).ToList();
        status.Report("Looking for photos that are gone...");
        var missingIds = new List<long>();
        foreach (var r in _db.GetIdentityRows())
            if (prefixes.Any(p => r.Path.StartsWith(p, StringComparison.OrdinalIgnoreCase)) && !fileSet.Contains(r.Path)
                && await ExistsAsync(r.Path, ct) == false)
                missingIds.Add(r.Id);

        // 4) Decide what each photo still needs.
        var states = _db.GetAllStates();
        bool faces = _settings.RecognizeFaces;
        var items = new List<WorkItem>();
        int done = 0;
        foreach (var f in files)
        {
            states.TryGetValue(f, out var st);
            bool needFaces = faces && (st == null || !st.FacesScanned);
            bool needDescription = st == null || !st.HasDescription;
            bool needWrite = !previewOnly && (st == null || st.Status != nameof(PhotoStatus.Written));
            if (needDescription || needWrite || needFaces)
                items.Add(new WorkItem(f, needDescription, needWrite, needFaces));
            else
                done++;
        }
        return new RunPlan(root, previewOnly, items, files.Count, done)
        {
            Moved = moved,
            Copies = copies,
            NewIdentities = newIdentities,
            MissingIds = missingIds,
            NewCapture = newCapture,
            CaptureSaved = captureSaved,
            CaptureProblem = captureProblem,
        };
    }

    async Task<int> ReadCaptureAsync(List<string> files, ExifTool exif, Dictionary<string, PhotoDatabase.CaptureRow> forNewFiles,
        IProgress<string> status, CancellationToken ct)
    {
        var fileSet = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(_db.GetIdentityRows().Select(r => r.Path), StringComparer.OrdinalIgnoreCase);
        var unread = new HashSet<string>(_db.GetPathsWithoutCapture(), StringComparer.OrdinalIgnoreCase);
        var todo = files.Where(f => !known.Contains(f) || unread.Contains(f)).ToList();
        if (todo.Count == 0) return 0;
        const int batch = 50;
        int saved = 0;
        int done = 0;
        for (int i = 0; i < todo.Count; i += batch)
        {
            ct.ThrowIfCancellationRequested();
            void Report(int before = 0, string file = "") => status.Report((todo.Count > 50
                ? $"Saving the date and place each photo was taken (first time only)... {done + before:N0} of {todo.Count:N0}"
                : $"Reading dates of new photos... {done + before:N0} of {todo.Count:N0}") + Current(file));
            Report();
            var chunk = todo.Skip(i).Take(batch).ToList();
            var readable = await Task.Run(() => chunk.Where(f => PhotoScanner.IsVideo(f) || !PhotoFileReader.IsTooBig(f)).ToList(), ct).WaitAsync(ct);
            Dictionary<string, CaptureInfo> infos;
            string reading = "";
            try { infos = readable.Count == 0 ? new(StringComparer.OrdinalIgnoreCase) : await exif.ReadCaptureAsync(readable, ct, TimeSpan.FromMinutes(3), (n, f) => { reading = f; Report(n, f); }); }
            catch (TimeoutException)
            {
                Log.Info($"Reading dates of {chunk.Count} files together took too long (it was reading {reading}); doing them one at a time");
                infos = new(StringComparer.OrdinalIgnoreCase);
                int oneByOne = 0;
                foreach (var f in readable)
                {
                    ct.ThrowIfCancellationRequested();
                    Report(oneByOne++, f);
                    try { foreach (var kv in await exif.ReadCaptureAsync([f], ct, TimeSpan.FromSeconds(60))) infos[kv.Key] = kv.Value; }
                    catch (TimeoutException) { Log.Info("Skipped date/location (too slow): " + f); }
                }
            }
            var save = new List<PhotoDatabase.CaptureRow>();
            foreach (var f in chunk)
            {
                string fileDate = "";
                try { fileDate = File.GetLastWriteTime(f).ToString("yyyy-MM-ddTHH:mm:ss"); } catch { }
                var info = infos.TryGetValue(f, out var x) ? x : new CaptureInfo("", "", null, null, null);
                var row = new PhotoDatabase.CaptureRow(f, info, fileDate);
                if (known.Contains(f)) save.Add(row); else forNewFiles[f] = row;
            }
            if (save.Count > 0) _db.SaveCapture(save);
            saved += save.Count;
            done += chunk.Count;
        }
        return saved;
    }

    public async Task<RunResult> RunAsync(RunPlan plan, IProgress<RunProgress> progress, CancellationToken userCt)
    {
        var exif = new ExifTool(_settings.ResolveExifToolPath());
        IPhotoDescriber? ai = null;
        if (plan.ToDescribe > 0)
        {
            if (_settings.UseOllama)
            {
                ai = new OllamaDescriber(_settings.OllamaUrl, _settings.OllamaModel);
            }
            else
            {
                var key = _settings.GetApiKey();
                if (key.Length == 0) return new RunResult(0, 0, 0, false, "No Claude API key yet. Open Settings and paste your key, or choose the free local AI.");
                ai = new AiDescriber(key, _settings.Model);
            }
        }
        // A local model works on one photo at a time anyway; sending more just makes them wait.
        int parallel = _settings.UseOllama ? 1 : Math.Clamp(_settings.ParallelPhotos, 1, 8);
        // Smaller images make a local model noticeably faster with little loss in quality.
        int maxEdge = _settings.UseOllama ? 1024 : 1568;
        if (!exif.Exists && !plan.PreviewOnly)
            return new RunResult(0, 0, 0, false, $"ExifTool was not found at {exif.ExePath}. Check Settings.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(userCt);
        var ct = cts.Token;
        int done = 0, described = 0, written = 0, errors = 0, stalledInARow = 0;
        var problems = new System.Collections.Concurrent.ConcurrentQueue<(string, string, string)>();
        string? fatal = null;
        int total = plan.Items.Count;
        progress.Report(new RunProgress(0, total, 0, "Starting..."));

        // If the storage PC (or the shared library) stops answering, don't race through the
        // remaining photos calling them "missing". Wait for it to come back, then carry on.
        string where = PathFinder.IsNetworkPath(plan.Root)
            ? "the storage PC (" + plan.Root.TrimStart('\\').Split('\\')[0] + ")"
            : "the photo folder " + plan.Root;
        var reconnectGate = new object();
        Task<bool>? reconnect = null;

        // Checking can itself get stuck on a network folder, so it has a time limit too.
        bool StorageReachable()
        {
            var check = Task.Run(StorageAnswers);
            return check.Wait(TimeSpan.FromSeconds(20)) && check.Result;
        }

        bool StorageAnswers()
        {
            try { if (!Directory.Exists(plan.Root)) return false; }
            catch { return false; }
            if (_db is RemotePhotoStore remote)
            {
                try { remote.GetInfo(); }
                catch { return false; }
            }
            return true;
        }

        async Task<bool> WaitForStorageAsync(CancellationToken t)
        {
            var limit = TimeSpan.FromMinutes(15);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Log.Info($"Lost connection to {where}. Waiting up to {limit.TotalMinutes} minutes for it to come back.");
            while (sw.Elapsed < limit)
            {
                progress.Report(new RunProgress(Volatile.Read(ref done), total, Volatile.Read(ref errors),
                    $"Lost connection to {where} at {DateTime.Now - sw.Elapsed:t}. Waiting for it to come back ({sw.Elapsed:m\\:ss})... Press Stop to give up."));
                await Task.Delay(TimeSpan.FromSeconds(10), t);
                if (await Task.Run(StorageReachable, t))
                {
                    Log.Info($"Connection to {where} is back after {sw.Elapsed:m\\:ss}. Continuing.");
                    return true;
                }
            }
            Log.Info($"{where} did not come back within {limit.TotalMinutes} minutes. Stopping.");
            return false;
        }

        Task<bool> WaitForStorageSharedAsync(CancellationToken t)
        {
            // Only one wait at a time; other photos being worked on join it.
            lock (reconnectGate)
            {
                if (reconnect == null || reconnect.IsCompleted) reconnect = WaitForStorageAsync(t);
                return reconnect;
            }
        }

        string LostMessage() =>
            $"Lost connection to {where} and it didn't come back within 15 minutes. " +
            $"Everything finished before that is saved. When {where} is back, press Start again; finished photos won't be redone.";

        try
        {
            await Parallel.ForEachAsync(plan.Items,
                new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
                async (item, itemCt) =>
                {
                    var name = Path.GetFileName(item.Path);
                    var folder = PhotoScanner.RelativeFolder(plan.Root, item.Path);
                    var label = folder.Length > 0 ? $"{folder}/{name}" : name;
                    for (int attempt = 0; ; attempt++)
                    try
                    {
                        bool exists;
                        try { exists = await Task.Run(() => File.Exists(item.Path), itemCt).WaitAsync(PhotoFileReader.StallLimit, itemCt); }
                        catch (TimeoutException) { throw new FileStalledException($"Windows got no answer about this file for {PhotoFileReader.StallLimit.TotalSeconds:0} seconds."); }
                        if (!exists) throw new FileNotFoundException("The file no longer exists.");

                        ImagePrep.Prepared? prepared = null;
                        if (item.NeedsDescription || item.NeedsFaces)
                        {
                            progress.Report(new RunProgress(Volatile.Read(ref done), total, Volatile.Read(ref errors), $"Opening {label}..."));
                            prepared = await ImageLoader.LoadUprightAsync(item.Path, 1568, exif, itemCt, waiting: w =>
                                progress.Report(new RunProgress(Volatile.Read(ref done), total, Volatile.Read(ref errors), $"Waiting for {label} ({w})...")));
                            Interlocked.Exchange(ref stalledInARow, 0);
                        }

                        if (item.NeedsDescription)
                        {
                            // Videos keep the full size: each frame in the grid is small already.
                            var forAi = maxEdge < 1568 && prepared!.VideoNote == null
                                ? await Task.Run(() => ImagePrep.FromBytes(prepared!.Jpeg, maxEdge), itemCt) : prepared!;
                            bool first = Volatile.Read(ref described) == 0;
                            progress.Report(new RunProgress(Volatile.Read(ref done), total, Volatile.Read(ref errors),
                                $"The AI is describing {label}..." +
                                (first && _settings.UseOllama ? " (the first photo is slow while the AI starts up)" : "")));
                            var d = await ai!.DescribeAsync(forAi.Jpeg, folder, name,
                                CameraDate(plan, item.Path) ?? prepared!.DateTaken ?? File.GetLastWriteTime(item.Path), itemCt, prepared!.VideoNote);
                            var fi = new FileInfo(item.Path);
                            _db.SaveDescription(item.Path, folder, fi.Length, fi.LastWriteTime, d.Title, d.Description, d.Keywords, _settings.ModelIdForRecord);
                            if (plan.NewIdentities.TryGetValue(item.Path, out var ident))
                                _db.SetIdentity(item.Path, ident.ImageHash, ident.Identifier);
                            if (plan.NewCapture.TryGetValue(item.Path, out var cap))
                            {
                                try { _db.SaveCapture([cap]); }
                                catch (Exception cx) when (cx is not ServerUnavailableException) { Log.Error("Could not save date/location for " + item.Path, cx); }
                            }
                            Interlocked.Increment(ref described);
                        }

                        if (prepared != null)
                        {
                            var uid = _db.Get(item.Path)?.Uid ?? "";
                            if (prepared.VideoNote == null) ThumbnailCache.SaveFromPrepared(uid, prepared.Jpeg);
                            else
                            {
                                // A video's thumbnail is one frame, not the grid the AI saw.
                                try { ThumbnailCache.SaveFromPrepared(uid, (await VideoTools.PosterAsync(item.Path, ThumbnailCache.Size, itemCt)).Jpeg); }
                                catch (Exception tx) when (tx is not OperationCanceledException) { Log.Error("Video thumbnail failed for " + item.Path, tx); }
                            }
                        }

                        bool peopleChanged = false;
                        if (item.NeedsFaces && _db.Get(item.Path) != null)
                        {
                            // Face recognition runs on this PC. A failure here shouldn't lose the description.
                            try
                            {
                                progress.Report(new RunProgress(Volatile.Read(ref done), total, Volatile.Read(ref errors), $"Looking for faces in {label}..."));
                                var found = await Task.Run(() => prepared!.VideoNote != null
                                    ? FaceService.DetectDistinct(prepared.Jpeg) : FaceService.Detect(prepared.Jpeg), itemCt);
                                _db.SaveFaces(item.Path, found);
                                peopleChanged = _db.MatchPeople(item.Path) > 0;
                            }
                            catch (Exception fx) when (fx is not OperationCanceledException)
                            {
                                Log.Error($"Face detection failed for {item.Path}", fx);
                            }
                        }

                        if (item.NeedsWrite || (peopleChanged && !plan.PreviewOnly))
                        {
                            var rec = _db.Get(item.Path);
                            if (rec == null || rec.Description.Length == 0) throw new InvalidOperationException("No saved description to write.");
                            var removed = rec.WrittenPeopleList.Except(rec.PeopleList, StringComparer.OrdinalIgnoreCase).ToList();
                            // Not cancellable on purpose: once a write starts it is allowed to finish,
                            // so a Stop click can never leave a half-written file.
                            // Store SimplePhotoCatalog's permanent ID in the file, unless another program already uses that field.
                            string? identifier = rec.Uid.Length > 0 &&
                                (rec.FileIdentifier.Length == 0 || rec.FileIdentifier.StartsWith("SimplePhoto:", StringComparison.OrdinalIgnoreCase))
                                ? "SimplePhoto:" + rec.Uid : null;
                            var target = await exif.WriteAsync(item.Path, PhotoScanner.KindOf(item.Path),
                                rec.Title, rec.Description, rec.KeywordList, CancellationToken.None, rec.PeopleList, removed, identifier);
                            _db.MarkWritten(item.Path, target, rec.People);
                            if (identifier != null) _db.SetIdentity(item.Path, rec.ImageHash, identifier);
                            Interlocked.Increment(ref written);
                        }

                        var n = Interlocked.Increment(ref done);
                        progress.Report(new RunProgress(n, total, errors, $"{(item.NeedsDescription ? "Described" : item.NeedsWrite ? "Wrote" : "Checked faces in")} {label}"));
                        break;
                    }
                    catch (OperationCanceledException) when (itemCt.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (ServerUnavailableException ex) when (attempt < 3)
                    {
                        Log.Error($"{item.Path}: lost the shared library", ex);
                        if (await WaitForStorageSharedAsync(itemCt)) continue;
                        fatal ??= LostMessage();
                        cts.Cancel();
                        break;
                    }
                    catch (Exception ex) when (ex is FatalRunException or ServerUnavailableException or ServerKeyException)
                    {
                        fatal ??= ex.Message;
                        Log.Error("Run stopped", ex);
                        cts.Cancel();
                        break;
                    }
                    catch (Exception ex) when ((ex is IOException and not FileTooBigException or FileStalledException) && attempt < 3 && !StorageReachable())
                    {
                        // FileNotFound / DirectoryNotFound / "network path was not found" while the
                        // folder itself can't be reached: the connection is gone, not the photo.
                        Log.Error($"{item.Path}: can't reach {where}", ex);
                        if (await WaitForStorageSharedAsync(itemCt)) continue;
                        fatal ??= LostMessage();
                        cts.Cancel();
                        break;
                    }
                    catch (Exception ex)
                    {
                        var msg = FriendlyError(item.Path, ex);
                        Log.Error($"{item.Path}: {msg}", ex);
                        problems.Enqueue((item.Path, folder, msg));
                        try { _db.MarkError(item.Path, folder, msg); }
                        catch (Exception dbEx) { Log.Error($"Could not save the problem for {item.Path} to the library", dbEx); }
                        var e = Interlocked.Increment(ref errors);
                        var n = Interlocked.Increment(ref done);
                        progress.Report(new RunProgress(n, total, e, $"Problem with {name}: {msg}"));
                        // One stuck file can be a bad spot on a drive. Several in a row means something bigger is wrong.
                        if (ex is FileStalledException && Interlocked.Increment(ref stalledInARow) >= 3)
                        {
                            fatal ??= $"3 photos in a row couldn't be read from {where}, although it can still be reached. " +
                                "Its drive may be slow, asleep or failing. Try opening these photos in File Explorer on that PC, " +
                                "and make sure your photos are backed up. Everything finished before this is saved.";
                            cts.Cancel();
                        }
                        break;
                    }
                });
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user or by a fatal error; handled below.
        }

        bool cancelled = userCt.IsCancellationRequested || fatal != null;
        Log.Info($"Run finished: described={described} written={written} errors={errors} cancelled={cancelled} fatal={fatal}");
        foreach (var g in problems.GroupBy(p => p.Item3).OrderByDescending(g => g.Count()).Take(5))
            Log.Info($"Problem x{g.Count()}: {g.Key}");
        return new RunResult(described, written, errors, cancelled, fatal) { Problems = problems.ToList() };
    }

    /// <summary>The date taken read from inside the file during planning (or already in the library).</summary>
    DateTime? CameraDate(RunPlan plan, string path)
    {
        string t = plan.NewCapture.TryGetValue(path, out var c) ? c.Info.TakenAt : "";
        if (t.Length == 0)
        {
            try { var r = _db.Get(path); if (r?.TakenSource == "camera") t = r.TakenAt; } catch { }
        }
        return DateTime.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
    }

    static string FriendlyError(string path, Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Access denied (the file or folder may be read-only or protected).",
        IOException io when io.Message.Contains("being used", StringComparison.OrdinalIgnoreCase) => "The file is open in another program.",
        TimeoutException => ex.Message,
        Anthropic.Exceptions.AnthropicRateLimitException => "Claude's rate limit was reached. Try fewer photos at a time (Settings) and run again.",
        Anthropic.Exceptions.AnthropicOverloadedException => "Claude was busy. This photo will be retried next run.",
        Anthropic.Exceptions.AnthropicBadRequestException => $"Claude could not use this image ({ex.Message}).",
        Anthropic.Exceptions.AnthropicIOException => "Network problem talking to Claude. Check your internet connection.",
        _ => ex.Message,
    };
}
