using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SimplePhoto.Services;

namespace SimplePhoto;

/// <summary>One row in the results list. The thumbnail loads in the background the first time the row is shown.</summary>
public sealed class ResultItem : INotifyPropertyChanged
{
    readonly ExifTool? _exif;
    public ResultItem(PhotoRecord record, ExifTool? exif = null)
    {
        Record = record;
        _exif = exif;
    }

    public PhotoRecord Record { get; }
    /// <summary>Optional text shown before the location, e.g. "Duplicate set 2 (1 of 3)".</summary>
    public string? Note { get; init; }
    /// <summary>Optional longer explanation shown in the details panel (how this photo differs from the others in its set).</summary>
    public string? Compare { get; init; }
    public string Location => (Note != null ? Note + "  ·  " : "") +
        (string.IsNullOrEmpty(Record.Folder) ? Record.FileName : $"{Record.Folder}/{Record.FileName}");

    BitmapSource? _thumb;
    bool _started;
    public bool NoPreview { get; private set; }
    public bool IsVideo => PhotoScanner.IsVideo(Record.Path);
    /// <summary>True when the photo file isn't where SimplePhotoCatalog saw it (moved, renamed or deleted).</summary>
    public bool Missing { get; private set; }
    /// <summary>Why there is no thumbnail (shown when hovering over the grey box).</summary>
    public string? ErrorText { get; private set; }

    public string PlaceholderText
    {
        get
        {
            var ext = Path.GetExtension(Record.Path).TrimStart('.').ToUpperInvariant();
            if (Missing) return $"{ext}\nfile not\nfound";
            if (IsVideo) return $"{ext} video\nno preview";
            return ext is "HEIC" or "HEIF" or "HIF" or "AVIF" ? $"{ext}\nneeds HEIF\nextension" : $"{ext}\nno preview";
        }
    }

    public BitmapSource? Thumbnail
    {
        get
        {
            if (!_started) { _started = true; _ = LoadAsync(); }
            return _thumb;
        }
    }

    async Task LoadAsync()
    {
        BitmapSource? t = null;
        string? error = null;
        try
        {
            var (bytes, err) = await Task.Run(() => (ThumbnailCache.GetBytes(Record, _exif, out var e), e));
            error = err;
            t = ThumbnailCache.ToBitmap(bytes); // created here, on the UI thread
            if (t == null && error == null && bytes != null) error = "The picture was read but couldn't be displayed (details in log.txt).";
        }
        catch (Exception ex) { Log.Error("Thumbnail failed", ex); error = ex.Message; }
        _thumb = t;
        NoPreview = t == null;
        if (t == null) Missing = await Task.Run(() => PathFinder.Locate(Record.Path) == null);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlaceholderText)));
        ErrorText = t == null ? "No preview: " + (error ?? "unknown reason") : null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ErrorText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NoPreview)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>One face shown under "People" in the details panel.</summary>
public sealed class FaceTile
{
    public required PhotoDatabase.FaceRow Face { get; init; }
    public BitmapSource? Crop { get; set; }
    public byte[]? CropJpeg { get; init; }
    public string Label => Face.PersonName.Length > 0 ? Face.PersonName + (Face.Manual ? "" : "?") : "Who is this?";
    public System.Windows.Media.Brush LabelBrush => Face.PersonName.Length > 0
        ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.Gray;
}

public partial class MainWindow : Window
{
    readonly AppSettings _settings;
    IPhotoStore _db;
    readonly DispatcherTimer _searchTimer;
    CancellationTokenSource? _runCts;

    // ---- Elapsed / remaining time shown during a run ----
    readonly System.Diagnostics.Stopwatch _runClock = new();
    DispatcherTimer? _clockTimer;
    int _clockDone, _clockTotal;
    TimeSpan _firstItemAt; // the first photo is slow (the AI model loads), so the estimate starts after it

    void StartClock()
    {
        _clockDone = 0; _clockTotal = 0; _firstItemAt = TimeSpan.Zero;
        _runClock.Restart();
        _clockTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateClock(), Dispatcher);
        _clockTimer.Start();
        TimeText.Visibility = Visibility.Visible;
        UpdateClock();
    }

    void ClockProgress(int done, int total)
    {
        if (done >= 1 && _clockDone < 1) _firstItemAt = _runClock.Elapsed;
        _clockDone = done; _clockTotal = total;
        UpdateClock();
    }

    void StopClock()
    {
        _clockTimer?.Stop();
        _runClock.Stop();
        TimeText.Visibility = Visibility.Collapsed;
    }

    static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    void UpdateClock()
    {
        var elapsed = _runClock.Elapsed;
        string left;
        if (_clockTotal == 0) left = "";
        else if (_clockDone >= _clockTotal) left = "  ·  finishing...";
        else if (_clockDone < 2) left = "  ·  estimating time left...";
        else
        {
            var perItem = (elapsed - _firstItemAt) / (_clockDone - 1);
            var remaining = perItem * (_clockTotal - _clockDone);
            left = $"  ·  about {Clock(remaining)} left";
        }
        TimeText.Text = $"Elapsed {Clock(elapsed)}{left}";
        // Still on the first photo after a long time: on a slow PC the local AI can take many minutes.
        if (_clockTotal > 0 && _clockDone == 0 && _settings.UseOllama && elapsed > TimeSpan.FromMinutes(2))
        {
            TimeText.Text = $"Elapsed {Clock(elapsed)}  ·  slow AI? Point here for a tip";
            TimeText.ToolTip = SlowAiTip;
        }
        else TimeText.ToolTip = TimeTip;
    }

    const string TimeTip = "Time since you clicked Start, and an estimate of how long the rest will take.";
    const string SlowAiTip =
        "The first photo is taking a long time. The free AI is probably running slowly (it works best with a graphics card and 16 GB of memory).\n" +
        "It will keep going. If it stays this slow, click Stop, open Settings and choose the smaller model gemma4:e2b.\n" +
        "It is several times faster on small PCs.";

    public bool IsRunning => _runCts != null;
    public IPhotoStore Database => _db;
    Task? _runTask;
    int _searchVersion;
    bool _showingProblems; // true while a special list (problems or duplicates) is shown instead of search results
    Func<Task>? _specialList; // refreshes that special list after a change (e.g. a photo was removed)

    string _libraryLabel = "";

    void UpdateTitle() =>
        Title = $"SimplePhotoCatalog {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)}" +
                (_libraryLabel.Length > 0 ? "  ·  " + _libraryLabel : "");

    /// <summary>Opens the library chosen in Settings: this PC's own database (default) or the shared one on SimplePhotoCatalog Server.</summary>
    IPhotoStore OpenLibrary()
    {
        _libraryLabel = "";
        if (!_settings.UseServer) return new PhotoDatabase(PhotoDatabase.DefaultPath);
        while (true)
        {
            var remote = new RemotePhotoStore(_settings.LibraryServer, _settings.GetServerKey());
            try
            {
                // Nothing is on screen yet at startup, so don't wait long before saying what's wrong.
                var info = new RemotePhotoStore(_settings.LibraryServer, _settings.GetServerKey(), TimeSpan.FromSeconds(10)).GetInfo();
                Log.Info($"Using shared library on SimplePhotoCatalog Server {info.Machine} ({info.Version})");
                _libraryLabel = $"shared library on {info.Machine}";
                return remote;
            }
            catch (Exception ex)
            {
                Log.Error("SimplePhotoCatalog Server not available", ex);
                var answer = MessageBox.Show(
                    $"{ex.Message}\n\nYes: try again.\nNo: use this computer's own library for now. (The shared library isn't changed; " +
                    "to switch back, restart SimplePhotoCatalog when the server is available.)",
                    "SimplePhotoCatalog Server", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.Yes);
                if (answer == MessageBoxResult.Yes) continue;
                _libraryLabel = "this PC's library (server not available)";
                return new PhotoDatabase(PhotoDatabase.DefaultPath);
            }
        }
    }

    /// <summary>Called by Settings when the library choice changed.</summary>
    public async Task SwitchLibraryAsync()
    {
        _browse?.Close();
        SetMissing([]); // those ids belong to the previous library
        _db = OpenLibrary();
        UpdateTitle();
        NoSelectionText.Visibility = Visibility.Visible;
        DetailsPanel.Visibility = Visibility.Collapsed;
        RefreshCounts();
        await RunSearchAsync();
    }

    public MainWindow()
    {
        InitializeComponent();
        _settings = AppSettings.Load();
        FitToScreen();
        _db = OpenLibrary();
        UpdateTitle();

        // If the photo folder seems to be gone (e.g. OneDrive moved the Desktop), look for it in its new place.
        if (_settings.RootFolder.Length > 0 && !PathFinder.IsNetworkPath(_settings.RootFolder) && !Directory.Exists(_settings.RootFolder))
        {
            var moved = PathFinder.LocateFolder(_settings.RootFolder);
            if (moved != null)
            {
                Log.Info($"Photo folder moved: {_settings.RootFolder} -> {moved}");
                _settings.RootFolder = moved;
                _settings.Save();
            }
        }
        ShowFolder();
        PreviewCheck.IsChecked = _settings.PreviewOnly;
        UpdateModeHint();

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); _ = RunSearchAsync(); };

        Loaded += async (_, _) =>
        {
            RefreshCounts();
            await RunSearchAsync();
            if (!_settings.UseOllama && _settings.GetApiKey().Length == 0)
            {
                StatusText.Text = "Welcome! Open Settings to choose the AI (free on this PC, or Claude), then choose your photo folder.";
            }
        };
    }

    ExifTool Exif() => new(_settings.ResolveExifToolPath());

    /// <summary>Opens at the last size if it still fits, otherwise at a size that fits the screen (minus the taskbar).</summary>
    void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        double maxW = area.Width - 24, maxH = area.Height - 24;
        MinWidth = Math.Min(MinWidth, maxW);
        MinHeight = Math.Min(MinHeight, maxH);
        double w = _settings.WindowWidth > 0 ? _settings.WindowWidth : 1150;
        double h = _settings.WindowHeight > 0 ? _settings.WindowHeight : 780;
        Width = Math.Clamp(w, MinWidth, maxW);
        Height = Math.Clamp(h, MinHeight, maxH);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (_settings.WindowMaximized) WindowState = WindowState.Maximized;
    }

    void RememberWindowSize()
    {
        try
        {
            _settings.WindowMaximized = WindowState == WindowState.Maximized;
            var b = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (b.Width > 0 && b.Height > 0) { _settings.WindowWidth = b.Width; _settings.WindowHeight = b.Height; }
            _settings.Save();
        }
        catch (Exception ex) { Log.Error("Could not save window size", ex); }
    }

    // ---------- Folder & settings ----------

    /// <summary>The picked folder(s), for Start. Several folders: only those that still exist.</summary>
    List<string>? ChosenSubfolders()
    {
        if (_settings.SelectedFolders.Count < 2) return null;
        var existing = _settings.SelectedFolders.Where(Directory.Exists).ToList();
        return existing.Count > 0 ? existing : null;
    }

    void ShowFolder()
    {
        if (_settings.SelectedFolders.Count > 1)
        {
            var names = _settings.SelectedFolders.Select(f => Path.GetFileName(f.TrimEnd('\\', '/'))).ToList();
            FolderBox.Text = $"{names.Count} folders: " + string.Join(", ", names);
            FolderBox.ToolTip = "In " + _settings.RootFolder + ":\n" + string.Join("\n", names);
        }
        else
        {
            FolderBox.Text = _settings.RootFolder;
            FolderBox.ToolTip = "The top folder that holds your photos (it can have folders inside it)";
        }
    }

    void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose a photo folder (hold Ctrl to pick several)",
            Multiselect = true,
            InitialDirectory = Directory.Exists(_settings.RootFolder) ? _settings.RootFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dlg.ShowDialog(this) == true)
        {
            // Save mapped drives (Z:\...) as network paths (\\PC\share\...), which every computer understands.
            var picked = dlg.FolderNames.Select(PathFinder.ToNetworkPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (picked.Count == 0) return;
            var parents = picked.Select(p => Path.GetDirectoryName(p.TrimEnd('\\', '/')) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool several = picked.Count > 1 && parents.Count == 1 && parents[0].Length > 0;
            var folder = several ? parents[0] : picked[0];
            if (_db is RemotePhotoStore && !PathFinder.IsNetworkPath(folder))
            {
                var ok = MessageBox.Show(this,
                    $"This folder is on this computer:\n{folder}\n\nYou're using the shared library, so other computers will see these photos' " +
                    "descriptions but won't be able to open the photos.\n\nFor photos on the storage PC, choose them through the network " +
                    "instead (in the folder window: Network, then the storage PC, then the shared folder).\n\nUse this folder anyway?",
                    "SimplePhotoCatalog", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (ok != MessageBoxResult.Yes) return;
            }
            _settings.RootFolder = folder;
            _settings.SelectedFolders = several ? picked : new List<string>();
            _settings.Save();
            ShowFolder();
            if (_runCts == null) SetMissing([]);
            StatusText.Text = several ? $"{picked.Count} folders set. Press Start when you're ready." : "Folder set. Press Start when you're ready.";
        }
    }

    async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var before = (_settings.LibraryServer, _settings.GetServerKey());
        var w = new SettingsWindow(_settings) { Owner = this };
        if (w.ShowDialog() == true)
        {
            StatusText.Text = "Settings saved.";
            if (before != (_settings.LibraryServer, _settings.GetServerKey()))
            {
                if (_runCts != null) StatusText.Text = "Settings saved. The new library is used after the current run (restart SimplePhotoCatalog).";
                else
                {
                    await SwitchLibraryAsync();
                    StatusText.Text = _db is RemotePhotoStore ? "Now using the shared library on SimplePhotoCatalog Server." : "Now using this PC's own library.";
                }
            }
        }
    }

    void PreviewCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return; // during InitializeComponent
        _settings.PreviewOnly = PreviewCheck.IsChecked == true;
        _settings.Save();
        UpdateModeHint();
    }

    void UpdateModeHint()
    {
        bool preview = PreviewCheck.IsChecked == true;
        ModeHint.Text = preview
            ? "Descriptions are saved in SimplePhotoCatalog so you can search and check them. Your photo files are not changed."
            : "Descriptions are also written into your photos (JPEG/PNG/TIFF) or into .xmp files next to RAW and HEIC photos. Photos already described in preview mode are written without asking the AI again.";
        ModeHint.Foreground = preview ? (System.Windows.Media.Brush)FindResource("Muted") : System.Windows.Media.Brushes.DarkOrange;
    }

    // ---------- Run ----------

    async void Start_Click(object sender, RoutedEventArgs e)
    {
        var root = _settings.RootFolder;
        // A network folder can take a while to answer, so don't hold up the window for it.
        StartButton.IsEnabled = false;
        if (!string.IsNullOrWhiteSpace(root)) StatusText.Text = "Opening the photo folder...";
        bool found = !string.IsNullOrWhiteSpace(root) && await Task.Run(() => Directory.Exists(root));
        StartButton.IsEnabled = true;
        if (!found && !string.IsNullOrWhiteSpace(root))
        {
            StatusText.Text = "Can't open the photo folder.";
            MessageBox.Show(this, $"SimplePhotoCatalog can't open this folder:\n\n{root}\n\n" +
                (PathFinder.IsNetworkPath(root)
                    ? "Check that the PC it's on is turned on and connected to the network, then press Start again."
                    : "If it was moved or renamed, choose it again. If it's on an external drive, check that the drive is connected."),
                "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!found)
        {
            MessageBox.Show(this, "Please choose your photo folder first.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool preview = PreviewCheck.IsChecked == true;

        if (!preview && !_settings.BackupConfirmed)
        {
            var answer = MessageBox.Show(this,
                "Preview only is OFF, so SimplePhotoCatalog will now write descriptions into your photo files.\n\n" +
                "Before the first time, please make sure you have a backup of your photos (for example on an external drive or in cloud storage).\n\n" +
                "Do you have a backup and want to continue?",
                "Back up your photos first", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            _settings.BackupConfirmed = true;
            _settings.Save();
        }

        SetRunning(true);
        StatusText.Text = "Looking for photos...";
        StatusText.ToolTip = null;
        SetMissing([]);
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        StartClock();
        var runner = new ProcessingRunner(_db, _settings);
        List<long> missing = [];

        try
        {
            RunPlan plan;
            try
            {
                // In the background: this waits on the network, and the window must keep responding meanwhile.
                var checking = true; // a late message must not cover up what comes next
                var status = new Progress<string>(t => { if (checking) StatusText.Text = t; });
                try
                {
                    plan = await Task.Run(() => runner.PlanAsync(root, preview, status, ct, ChosenSubfolders()), ct).WaitAsync(ct);
                }
                finally { checking = false; }
            }
            catch (OperationCanceledException)
            {
                StatusText.Text = "Stopped.";
                return;
            }

            // Not a problem that needs an answer now: a link next to the counts offers to remove them.
            if (plan.MissingIds.Count > 0 && (!_settings.AskBeforeRun || !await OfferToRemoveMissingAsync(plan.MissingIds)))
                missing = plan.MissingIds;

            string captureNote = plan.CaptureProblem != null ? " " + plan.CaptureProblem
                : plan.CaptureSaved > 0 ? $" Saved the date taken and location of {plan.CaptureSaved:N0} photo{(plan.CaptureSaved == 1 ? "" : "s")}." : "";
            if (plan.CaptureProblem != null)
            {
                void ShowCaptureProblem() =>
                    MessageBox.Show(this, plan.CaptureProblem, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
                // The photos can still be described, so the work goes on behind the message instead of waiting for OK.
                if (_settings.AskBeforeRun) ShowCaptureProblem();
                else _ = Dispatcher.BeginInvoke(ShowCaptureProblem);
            }
            if (plan.Items.Count == 0)
            {
                StatusText.Text = plan.TotalFound == 0
                    ? "No photos found in that folder."
                    : (plan.CaptureSaved > 0 ? $"All {plan.TotalFound:N0} photos were already described." : $"All {plan.TotalFound:N0} photos are already done. Nothing to do.") +
                      (plan.Moved > 0 ? $" ({plan.Moved:N0} moved or renamed photos were recognized and kept their descriptions.)" : "") +
                      captureNote;
                if (plan.CaptureSaved > 0) { RefreshSelectedDetails(); _ = RunSearchAsync(); }
                return;
            }

            if (plan.ToDescribe > 0 && !_settings.UseOllama && _settings.GetApiKey().Length == 0)
            {
                MessageBox.Show(this, "Please open Settings and paste your Claude API key first, or choose the free local AI there.", "SimplePhotoCatalog",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                StatusText.Text = "Waiting for an API key (Settings).";
                return;
            }

            if (plan.ToDescribe > 0 && _settings.UseOllama && !await CheckOllamaReadyAsync())
            {
                StatusText.Text = "Waiting for the free local AI (see Settings).";
                return;
            }

            var summary = $"Found {plan.TotalFound:N0} photos.\n\n" +
                          (plan.Moved > 0 ? $"• {plan.Moved:N0} moved or renamed photos recognized (they kept their descriptions and names)\n" : "") +
                          (plan.Copies > 0 ? $"• {plan.Copies:N0} exact copies of described photos (description reused, no AI needed)\n" : "") +
                          (plan.AlreadyDone > 0 ? $"• {plan.AlreadyDone:N0} already done (skipped)\n" : "") +
                          (plan.ToDescribe > 0 ? $"• {plan.ToDescribe:N0} to describe with {_settings.ModelDisplayName}\n" : "") +
                          (plan.WriteOnly > 0 ? $"• {plan.WriteOnly:N0} already described, ready to write into the files\n" : "") +
                          (plan.FacesOnly > 0 ? $"• {plan.FacesOnly:N0} already described, only checking for faces (free, on this PC)\n" : "") +
                          (preview ? "\nPreview only: no photo files will be changed." : "\nDescriptions WILL be written into your photo files / sidecars.") +
                          (plan.ToDescribe > 0
                              ? _settings.UseOllama
                                  ? "\n\nThe free local AI runs on this PC: it costs nothing, but can take from a few seconds to over a minute per photo depending on your computer. You can press Stop at any time and continue later."
                                  : "\n\nEach described photo is a paid Claude API request. You can press Stop at any time and continue later."
                              : "");
            if (_settings.AskBeforeRun &&
                MessageBox.Show(this, summary + "\n\nContinue?", "Ready to start", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                StatusText.Text = "Cancelled.";
                return;
            }
            Log.Info("Start: " + summary.Replace("\n\n", " ").Replace("\n", " "));
            StatusText.Text = $"Found {plan.TotalFound:N0} photos, {plan.Items.Count:N0} to do. Starting...";
            StatusText.ToolTip = summary; // the details, for anyone who wants them

            Progress.Visibility = Visibility.Visible;
            Progress.Maximum = plan.Items.Count;
            Progress.Value = 0;
            var lastRefresh = DateTime.MinValue;
            var progress = new Progress<RunProgress>(p =>
            {
                Progress.Value = p.Done;
                ClockProgress(p.Done, p.Total);
                StatusText.Text = $"{p.Done:N0} of {p.Total:N0}" + (p.Errors > 0 ? $" ({p.Errors} problems)" : "") + $"  ·  {p.Message}";
                if (DateTime.Now - lastRefresh > TimeSpan.FromSeconds(3))
                {
                    lastRefresh = DateTime.Now;
                    RefreshCounts();
                }
            });

            var runTask = runner.RunAsync(plan, progress, ct);
            _runTask = runTask;
            var result = await runTask;

            if (result.FatalError != null)
            {
                StatusText.Text = "Stopped: " + result.FatalError;
                MessageBox.Show(this, result.FatalError, "SimplePhotoCatalog stopped", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                var what = $"{result.Described:N0} described" + (preview ? "" : $", {result.Written:N0} written to files") +
                           (result.Errors > 0 ? $", {result.Errors:N0} problems" : "");
                StatusText.Text = (result.Cancelled ? "Stopped. " : "Finished! ") + what + ".";
                _lastRunProblems = result.Problems;
                if (result.Problems.Count > 0)
                {
                    // Say right away what went wrong most often, so nobody has to dig for it.
                    var top = result.Problems.GroupBy(p => p.Message).OrderByDescending(g => g.Count()).First();
                    StatusText.Text += $" Most common problem ({top.Count():N0}x): {top.Key}";
                    StatusText.ToolTip = string.Join("\n", result.Problems.GroupBy(p => p.Message).OrderByDescending(g => g.Count())
                        .Take(5).Select(g => $"{g.Count():N0}x  {g.Key}"));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Run failed", ex);
            StatusText.Text = "Something went wrong: " + ex.Message;
            MessageBox.Show(this, $"Something went wrong:\n\n{ex.Message}\n\nDetails: {Log.FilePath}", "SimplePhotoCatalog",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _runTask = null;
            _runCts?.Dispose();
            _runCts = null;
            SetRunning(false);
            SetMissing(missing);
            var took = _runClock.Elapsed;
            StopClock();
            if (took.TotalSeconds >= 5 && !StatusText.Text.Contains("Took ")) StatusText.Text += $"  Took {Clock(took)}.";
            Progress.Visibility = Visibility.Collapsed;
            RefreshCounts();
            await RunSearchAsync();
        }
    }

    /// <summary>Makes sure Ollama is running and the chosen model is installed, with plain instructions if not.</summary>
    async Task<bool> CheckOllamaReadyAsync()
    {
        List<string> installed;
        try
        {
            installed = await OllamaDescriber.ListInstalledModelsAsync(_settings.OllamaUrl);
        }
        catch (Exception ex)
        {
            Log.Error("Ollama not reachable", ex);
            var remoteHost = OllamaDescriber.RemoteHost(_settings.OllamaUrl);
            if (remoteHost.Length > 0)
            {
                MessageBox.Show(this,
                    $"SimplePhotoCatalog can't reach the AI on the other PC ({remoteHost}).\n\n" +
                    "• Make sure that PC is turned on and Ollama is running there (llama icon near the clock).\n" +
                    "• In Ollama's Settings on that PC, \"Expose Ollama to the network\" must be on.\n" +
                    "• Check that the name or address in SimplePhotoCatalog's Settings is right, then click \"Check\" there.",
                    "Can't reach the other PC", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            MessageBox.Show(this,
                "SimplePhotoCatalog can't reach Ollama, the free local AI.\n\n" +
                "• If you haven't installed it yet: open Settings and follow the steps under \"Free on this PC\".\n" +
                "• If it is installed: start \"Ollama\" from the Start menu (a llama icon appears near the clock), then press Start again.",
                "Free local AI not running", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (!OllamaDescriber.IsInstalled(installed, _settings.OllamaModel))
        {
            MessageBox.Show(this,
                $"The AI model \"{_settings.OllamaModel}\" isn't downloaded yet.\n\n" +
                "Open Settings and click \"Download model\" (a one-time download of several GB). When it finishes, press Start again.",
                "Model not downloaded yet", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_runCts == null) return;
        _runCts.Cancel();
        StopButton.IsEnabled = false;
        StatusText.Text = "Stopping after the current photos finish...";
    }

    void SetRunning(bool running)
    {
        StartButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        PreviewCheck.IsEnabled = !running;
    }

    List<(string Path, string Folder, string Message)> _lastRunProblems = new();

    bool _countsBusy, _countsAgain;

    /// <summary>Updates the counts in the background (a shared library may be slow to answer).</summary>
    async void RefreshCounts()
    {
        if (_countsBusy) { _countsAgain = true; return; }
        _countsBusy = true;
        try
        {
            var db = _db;
            var c = await Task.Run(() => db.GetCounts());
            if (db != _db) return; // switched to another library meanwhile, which asked again
            // Problems of the last run that couldn't be saved to the library still count.
            if (c.Errors == 0 && _lastRunProblems.Count > 0) c = (c.Total, c.Written, c.DescribedOnly, _lastRunProblems.Count);
            CountsText.Text = c.Total == 0
                ? "No photos in the database yet"
                : $"{c.Written + c.DescribedOnly:N0} photos searchable  ·  {c.Written:N0} written to files  ·  ";
            ProblemsText.Text = c.Errors == 1 ? "1 problem" : $"{c.Errors:N0} problems";
            ProblemsLink.IsEnabled = c.Errors > 0;
            if (c.Total == 0) ProblemsText.Text = "";
        }
        catch (Exception ex)
        {
            Log.Error("Could not read counts", ex);
        }
        finally
        {
            _countsBusy = false;
            if (_countsAgain) { _countsAgain = false; RefreshCounts(); }
        }
    }

    // ---------- Search & results ----------

    void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _showingProblems = false;
        LeaveSpecialList();
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    async Task RunSearchAsync()
    {
        if (_showingProblems) { if (_specialList != null) await _specialList(); return; }
        var query = SearchBox.Text;
        var version = ++_searchVersion;
        try
        {
            var results = await Task.Run(() => _db.Search(query));
            if (version != _searchVersion) return; // a newer search started meanwhile
            ResultsList.ItemsSource = results.Select(r => new ResultItem(r, Exif())).ToList();
            ListHeader.Text = string.IsNullOrWhiteSpace(query) ? "Recently described" : "Search results";
            ResultCount.Text = results.Count == 500 ? "500+ photos" : results.Count == 1 ? "1 photo" : $"{results.Count:N0} photos";
        }
        catch (Exception ex)
        {
            Log.Error("Search failed", ex);
            ResultCount.Text = "Search failed";
        }
    }

    CancellationTokenSource? _specialCts;

    void LeaveSpecialList()
    {
        _specialList = null;
        _specialCts?.Cancel();
        DuplicatesButton.Content = "Show duplicates";
        SimilarButton.Content = "Show similar";
    }

    /// <summary>Shows a special list (duplicates/similar), or goes back to the normal list if it is already showing.</summary>
    async Task ToggleSpecialAsync(System.Windows.Controls.Button button, Func<Task> show)
    {
        bool wasThis = _specialList == show;
        LeaveSpecialList();
        if (wasThis)
        {
            _showingProblems = false;
            await RunSearchAsync();
            return;
        }
        button.Content = "Back to all photos";
        _showingProblems = true;
        _specialList = show;
        _specialCts = new CancellationTokenSource();
        await show();
    }

    Func<Task>? _showDuplicates, _showSimilar;

    async void ShowDuplicates_Click(object sender, RoutedEventArgs e) =>
        await ToggleSpecialAsync(DuplicatesButton, _showDuplicates ??= ShowDuplicatesAsync);

    async void ShowSimilar_Click(object sender, RoutedEventArgs e) =>
        await ToggleSpecialAsync(SimilarButton, _showSimilar ??= ShowSimilarAsync);

    async Task ShowSimilarAsync()
    {
        var ct = _specialCts?.Token ?? CancellationToken.None;
        var me = _specialList;
        try
        {
            ListHeader.Text = "Looking for similar photos...";
            var exif = Exif();
            var progress = new Progress<string>(t => { if (_specialList == me) ListHeader.Text = t; });
            var sets = await Task.Run(() =>
            {
                var photos = _db.GetAllDescribed();
                var looks = _db.GetLooks();
                var measured = new List<(PhotoRecord, PhotoLook)>();
                int i = 0, toMeasure = 0;
                var lastReport = DateTime.MinValue;
                foreach (var p in photos)
                {
                    ct.ThrowIfCancellationRequested();
                    i++;
                    var file = PathFinder.Locate(p.Path);
                    if (file == null) continue;
                    try
                    {
                        if (looks.TryGetValue(p.Id, out var look) && look.FileStamp == SimilarPhotos.StampOf(file))
                        {
                            measured.Add((p, look));
                            continue;
                        }
                        toMeasure++;
                        if (DateTime.Now - lastReport > TimeSpan.FromMilliseconds(300))
                        {
                            lastReport = DateTime.Now;
                            ((IProgress<string>)progress).Report($"Comparing photos (first time takes a while; it's remembered afterwards)... {i:N0} of {photos.Count:N0}");
                        }
                        var thumb = ThumbnailCache.GetBytes(p, exif, out _);
                        if (thumb == null) continue;
                        look = SimilarPhotos.Measure(p.Id, file, thumb);
                        _db.SaveLook(look);
                        measured.Add((p, look));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log.Error("Could not measure " + p.Path, ex); }
                }
                ((IProgress<string>)progress).Report("Grouping similar photos...");
                return SimilarPhotos.FindSets(measured);
            }, ct);
            if (_specialList != me) return; // user went back meanwhile

            var items = new List<ResultItem>();
            int setNo = 0;
            foreach (var set in sets)
            {
                setNo++;
                int k = 0;
                foreach (var m in set)
                    items.Add(new ResultItem(m.Photo, exif)
                    {
                        Note = $"Similar set {setNo} ({++k} of {set.Count}): {m.Short}",
                        Compare = m.Long,
                    });
            }
            ResultsList.ItemsSource = items;
            ListHeader.Text = sets.Count == 0
                ? "No similar photos found."
                : $"{sets.Count:N0} sets of similar photos. The first photo in each set is the main one (largest, best-quality file); the others say how they differ from it. " +
                  "Select a photo to see the details, open it, show it in its folder, or remove it.";
            ResultCount.Text = items.Count == 1 ? "1 photo" : $"{items.Count:N0} photos";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Error("Finding similar photos failed", ex);
            ListHeader.Text = "Couldn't look for similar photos: " + ex.Message;
        }
    }

    async Task ShowDuplicatesAsync()
    {
        try
        {
            ListHeader.Text = "Looking for duplicates...";
            var (sets, unchecked_) = await Task.Run(() =>
            {
                // Only photos whose files are still there; a set needs at least two of them.
                var present = _db.GetDuplicates().Where(d => PathFinder.Locate(d.Photo.Path) != null).ToList();
                var groups = present.GroupBy(d => d.Hash).Where(g => g.Count() > 1).Select(g => g.Select(d => d.Photo).ToList()).ToList();
                return (groups, _db.CountWithoutFingerprint());
            });
            if (!_showingProblems || _specialList != _showDuplicates) return; // user went back meanwhile
            var items = new List<ResultItem>();
            int setNo = 0;
            foreach (var set in sets)
            {
                setNo++;
                int i = 0;
                foreach (var photo in set)
                    items.Add(new ResultItem(photo, Exif()) { Note = $"Duplicate set {setNo} ({++i} of {set.Count})" });
            }
            ResultsList.ItemsSource = items;
            int extra = items.Count - sets.Count;
            var header = sets.Count == 0
                ? "No duplicates found."
                : $"{sets.Count:N0} sets of identical photos ({extra:N0} extra copies). Select a photo to open it, show it in its folder, or remove it.";
            if (unchecked_ > 0) header += $" {unchecked_:N0} photos haven't been checked yet: click Start once to check them.";
            ListHeader.Text = header;
            ResultCount.Text = items.Count == 1 ? "1 photo" : $"{items.Count:N0} photos";
        }
        catch (Exception ex)
        {
            Log.Error("Finding duplicates failed", ex);
            ListHeader.Text = "Couldn't look for duplicates: " + ex.Message;
        }
    }

    void ShowProblems_Click(object sender, RoutedEventArgs e)
    {
        LeaveSpecialList();
        var problems = _db.GetErrors();
        if (problems.Count == 0 && _lastRunProblems.Count > 0)
            problems = _lastRunProblems.Select(p => new PhotoRecord
            {
                Path = p.Path, Folder = p.Folder, Title = Path.GetFileName(p.Path), Description = "Problem: " + p.Message,
                Error = p.Message, Status = "Error",
            }).ToList();
        _showingProblems = true;
        ResultsList.ItemsSource = problems.Select(r => new ResultItem(r, Exif())).ToList();
        ListHeader.Text = "Photos with problems (they are retried automatically on the next Start). Type in the search box to go back.";
        ResultCount.Text = $"{problems.Count:N0} photos";
    }

    void ResultsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultItem item)
        {
            DetailsPanel.Visibility = Visibility.Collapsed;
            NoSelectionText.Visibility = Visibility.Visible;
            return;
        }
        var r = item.Record;
        NoSelectionText.Visibility = Visibility.Collapsed;
        DetailsPanel.Visibility = Visibility.Visible;
        DetailTitle.Text = r.Title.Length > 0 ? r.Title : r.FileName;
        OpenButton.Content = item.IsVideo ? "Play video" : "Open photo";
        DetailCompare.Text = item.Compare ?? "";
        DetailCompareBox.Visibility = item.Compare != null ? Visibility.Visible : Visibility.Collapsed;
        DetailDescription.Text = r.Description;
        DetailKeywords.Text = r.People.Length > 0 ? $"{r.People}, {r.Keywords}" : r.Keywords;
        DetailPath.Text = r.Path;
        DetailStatus.Text = StatusLine(r);
        ShowCapture(r);
        DetailImage.Source = null;
        DetailImageErrorPanel.Visibility = Visibility.Collapsed;
        _imageDetails = "";
        FacesList.ItemsSource = null;
        PeopleSection.Visibility = _settings.RecognizeFaces ? Visibility.Visible : Visibility.Collapsed;
        PeopleHint.Text = "Looking for faces...";
        _ = LoadDetailsAsync(r.Path);
    }

    string _imageDetails = "";
    PhotoRecord? _mapRecord;

    /// <summary>Date taken and location, as saved in the library (they don't change if the file's dates do).</summary>
    void ShowCapture(PhotoRecord r)
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        if (DateTime.TryParse(r.TakenAt, ci, System.Globalization.DateTimeStyles.None, out var taken))
            DetailTaken.Text = taken.ToString("dddd, MMMM d, yyyy 'at' h:mm tt") +
                (r.TakenSource == "file" ? "\n(The photo has no date inside it; this is the file's date when SimplePhotoCatalog first read it.)" : "");
        else
            DetailTaken.Text = r.Description.Length > 0 && r.TakenSource.Length == 0
                ? "Not read yet. Press Start on this folder to save it (no AI needed, quick)."
                : "Unknown.";
        if (r.Latitude is double lat && r.Longitude is double lon)
        {
            DetailLocation.Text = $"{Math.Abs(lat).ToString("0.00000", ci)}° {(lat >= 0 ? "N" : "S")}, {Math.Abs(lon).ToString("0.00000", ci)}° {(lon >= 0 ? "E" : "W")}" +
                (r.Altitude is double alt && alt != 0 ? $", {alt.ToString("0", ci)} m above sea level" : "");
            DetailMapLine.Visibility = Visibility.Visible;
            _mapRecord = r;
        }
        else
        {
            DetailLocation.Text = r.TakenSource.Length > 0 ? "Not recorded in this photo." : "Not read yet.";
            DetailMapLine.Visibility = Visibility.Collapsed;
            _mapRecord = null;
        }
    }

    /// <summary>Re-reads the selected photo from the library so new information (like its date) shows.</summary>
    async void RefreshSelectedDetails()
    {
        if (ResultsList.SelectedItem is not ResultItem item) return;
        try
        {
            var fresh = await Task.Run(() => _db.Get(item.Record.Path));
            if (fresh != null && ResultsList.SelectedItem == item) ShowCapture(fresh);
        }
        catch (Exception ex) { Log.Error("Could not refresh details", ex); }
    }

    void ShowOnMap_Click(object sender, RoutedEventArgs e)
    {
        if (_mapRecord is not { Latitude: double lat, Longitude: double lon }) return;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        TryStart(new ProcessStartInfo($"https://www.google.com/maps/search/?api=1&query={lat.ToString("0.000000", ci)},{lon.ToString("0.000000", ci)}") { UseShellExecute = true });
    }

    /// <summary>Collects everything useful for diagnosing a picture that won't open, as plain text.</summary>
    static string BuildImageDetails(string path, string reason)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"SimplePhotoCatalog {typeof(MainWindow).Assembly.GetName().Version} on {Environment.OSVersion} ({System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"File: {path}");
        try
        {
            var fi = new FileInfo(path);
            sb.AppendLine(fi.Exists ? $"Size: {fi.Length:N0} bytes, attributes: {fi.Attributes}" : "The file does not exist at this path.");
            if (fi.Exists)
            {
                var head = new byte[16];
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                int n = fs.Read(head, 0, head.Length);
                sb.AppendLine($"Content looks like: {ImagePrep.Sniff(head[..n])}");
            }
        }
        catch (Exception ex) { sb.AppendLine($"Reading the file failed: {ex.GetType().Name}: {ex.Message}"); }
        try
        {
            var dir = Path.GetDirectoryName(path) ?? "";
            sb.AppendLine($"Its folder exists: {Directory.Exists(dir)}; found elsewhere: {PathFinder.Locate(path) ?? "no"}");
            sb.AppendLine($"Windows says the Desktop is: {Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)}");
        }
        catch (Exception ex) { sb.AppendLine($"Folder check failed: {ex.Message}"); }
        sb.AppendLine($"Error: {reason}");
        sb.AppendLine($"Self-test (a tiny picture made inside the app): {SelfTest()}");
        return sb.ToString();
    }

    /// <summary>Checks whether the picture libraries work at all on this PC, independent of the user's files.</summary>
    static string SelfTest()
    {
        try
        {
            using var img = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(64, 48);
            using var ms = new MemoryStream();
            SixLabors.ImageSharp.ImageExtensions.SaveAsJpeg(img, ms);
            var prepared = ImagePrep.FromBytes(ms.ToArray(), 32);
            return $"OK ({prepared.Jpeg.Length} bytes)";
        }
        catch (Exception ex) { return $"FAILED: {ex.GetType().Name}: {ex.Message}"; }
    }

    void CopyImageDetails_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_imageDetails.Length > 0 ? _imageDetails : DetailImageError.Text);
            MessageBox.Show(this, "The details are copied. Paste them (Ctrl+V) into your message to Claude.", "SimplePhotoCatalog",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't copy to the clipboard: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(Log.FilePath)) Log.Info("Log opened by user");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Log.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't open the log. It is here:\n{Log.FilePath}\n\n{ex.Message}", "SimplePhotoCatalog",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Loads the large preview and the faces of the selected photo (finding faces first if needed).</summary>
    async Task LoadDetailsAsync(string path)
    {
        bool faces = _settings.RecognizeFaces;
        var exif = Exif();
        var result = await Task.Run(() =>
        {
            byte[]? jpeg = null;
            string? imageError = null;
            var file = PathFinder.Locate(path);
            if (file == null)
            {
                Log.Info("Photo not found at its saved location: " + path);
                return (Jpeg: (byte[]?)null, Tiles: new List<FaceTile>(), Note: (string?)"Can't look for faces because the photo file wasn't found.",
                        ImageError: (string?)("The photo file isn't at this location anymore:\n" + path +
                            "\n\nIt may have been moved, renamed or deleted. If you moved it, choose the folder it's in now and click Start. " +
                            "SimplePhotoCatalog will recognize it and keep its description."));
            }
            if (file != path) Log.Info($"Photo found at a new location: {path} -> {file}");
            try { jpeg = ImageLoader.LoadUprightAsync(file, 1568, exif, CancellationToken.None).GetAwaiter().GetResult().Jpeg; }
            catch (Exception ex) { Log.Error("Could not open " + path, ex); imageError = $"{ex.Message} ({ex.GetType().Name})"; }
            var tiles = new List<FaceTile>();
            string? note = null;
            if (faces && jpeg != null)
            {
                try
                {
                    var rec = _db.Get(path);
                    if (rec != null && !rec.FacesScanned)
                    {
                        _db.SaveFaces(path, PhotoScanner.IsVideo(path) ? FaceService.DetectDistinct(jpeg) : FaceService.Detect(jpeg));
                        _db.MatchPeople(path);
                    }
                    foreach (var f in _db.GetFaces(path))
                    {
                        if (f.Manual && f.PersonId == null) continue; // user chose to ignore this face
                        var crop = FaceService.Crop(jpeg, f.X, f.Y, f.W, f.H);
                        tiles.Add(new FaceTile { Face = f, CropJpeg = crop });
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("Face detection failed for " + path, ex);
                    note = "Couldn't look for faces in this photo.";
                }
            }
            return (Jpeg: jpeg, Tiles: tiles, Note: note, ImageError: imageError);
        });

        if (ResultsList.SelectedItem is not ResultItem cur || cur.Record.Path != path) return; // selection moved on
        // Pictures are created here on the UI thread from the bytes prepared in the background.
        var preview = ThumbnailCache.ToBitmap(result.Jpeg);
        DetailImage.Source = preview ?? cur.Thumbnail;
        if (preview == null)
        {
            var reason = result.ImageError ?? (result.Jpeg != null
                ? "It was read but couldn't be displayed. Technical details: " + (ThumbnailCache.LastDisplayError ?? "none recorded")
                : "Unknown reason.");
            DetailImageError.Text = (reason.StartsWith("The photo file isn't") ? "" : "Can't show this picture.\n\n") + reason;
            _imageDetails = await Task.Run(() => BuildImageDetails(path, reason));
            DetailImageErrorPanel.Visibility = Visibility.Visible;
        }
        else DetailImageErrorPanel.Visibility = Visibility.Collapsed;
        foreach (var t in result.Tiles) t.Crop = ThumbnailCache.ToBitmap(t.CropJpeg);
        FacesList.ItemsSource = result.Tiles;
        PeopleHint.Text = result.Note ?? (result.Tiles.Count == 0
            ? "No faces found."
            : "Click a face to tell SimplePhotoCatalog who it is. Names with a ? are SimplePhotoCatalog's guesses.");
        if (result.Jpeg == null && faces) PeopleHint.Text = "Can't look for faces because the picture couldn't be opened.";
    }

    async void Face_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not FaceTile tile) return;
        if (ResultsList.SelectedItem is not ResultItem item) return;
        var names = _db.GetPeople().Select(p => p.Name).ToList();
        var dlg = new NameFaceWindow(tile.Crop, tile.Face.PersonName, names) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        switch (dlg.Choice)
        {
            case NameFaceWindow.Result.Named: _db.NameFace(tile.Face.Id, dlg.PersonName); break;
            case NameFaceWindow.Result.Ignore: _db.ClearFace(tile.Face.Id, ignore: true); break;
            case NameFaceWindow.Result.Clear: _db.ClearFace(tile.Face.Id, ignore: false); break;
        }
        await AfterPeopleChangedAsync(dlg.Choice == NameFaceWindow.Result.Named ? dlg.PersonName : null);
        // Refresh the selected photo's record (its People line) and faces.
        var fresh = _db.Get(item.Record.Path);
        if (fresh != null && ResultsList.SelectedItem is ResultItem still && still.Record.Path == fresh.Path)
        {
            DetailStatus.Text = StatusLine(fresh);
            PeopleHint.Text = "Updating...";
            await LoadDetailsAsync(fresh.Path);
        }
    }

    /// <summary>Re-matches all faces after the user named/renamed/removed someone, and tells them what changed.</summary>
    async Task AfterPeopleChangedAsync(string? namedPerson)
    {
        StatusText.Text = "Looking for this person in your other photos...";
        int changed = await Task.Run(() => _db.MatchPeople());
        string msg = "People updated.";
        if (namedPerson != null)
        {
            var p = _db.GetPeople().FirstOrDefault(x => x.Name.Equals(namedPerson, StringComparison.OrdinalIgnoreCase));
            if (p != null)
                msg = $"{p.Name} is now recognized in {p.PhotoCount:N0} photo{(p.PhotoCount == 1 ? "" : "s")}." +
                      (p.ExampleCount < 3 ? " Naming 2 or 3 more faces of them (different photos) makes recognition better." : "");
        }
        if (changed > 0 && PreviewCheck.IsChecked != true)
            msg += " Press Start to write the updated names into your files.";
        StatusText.Text = msg;
        RefreshCounts();
    }

    string StatusLine(PhotoRecord r) => StatusOnly(r) + (r.Uid.Length > 0 ? $"\nSimplePhotoCatalog ID: {r.Uid}" : "");

    static string StatusOnly(PhotoRecord r) => r.Status switch
    {
        "Written" => $"Written into {(r.MetadataTarget.EndsWith(".xmp", StringComparison.OrdinalIgnoreCase) ? "sidecar " + Path.GetFileName(r.MetadataTarget) : "the photo file")}.",
        "Described" => "Saved in SimplePhotoCatalog, not yet written into the file" + (r.WrittenAt.Length > 0 ? " (names changed since the last write)." : "."),
        "Error" => "Problem: " + r.Error,
        _ => "",
    };

    async void Redescribe_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultItem item) return;
        if (_runCts != null) { StatusText.Text = "Please wait until the current run finishes."; return; }
        if (!_settings.UseOllama && _settings.GetApiKey().Length == 0)
        {
            MessageBox.Show(this, "Please set up the AI in Settings first.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_settings.UseOllama && !await CheckOllamaReadyAsync()) return;

        bool preview = PreviewCheck.IsChecked == true;
        var path = item.Record.Path;
        var root = Directory.Exists(_settings.RootFolder) && path.StartsWith(_settings.RootFolder, StringComparison.OrdinalIgnoreCase)
            ? _settings.RootFolder : Path.GetDirectoryName(path)!;
        var plan = new RunPlan(root, preview, [new WorkItem(path, NeedsDescription: true, NeedsWrite: !preview)], 1, 0);

        SetRunning(true);
        RedescribeButton.IsEnabled = false;
        _runCts = new CancellationTokenSource();
        try
        {
            var runTask = new ProcessingRunner(_db, _settings).RunAsync(plan,
                new Progress<RunProgress>(p => StatusText.Text = p.Message), _runCts.Token);
            _runTask = runTask;
            StatusText.Text = $"Describing {item.Record.FileName} again...";
            var result = await runTask;
            StatusText.Text = result.FatalError ?? (result.Errors > 0 ? "That didn't work; see the photo's status for why." : "Done: new description saved.");
        }
        finally
        {
            _runTask = null;
            _runCts.Dispose();
            _runCts = null;
            SetRunning(false);
            RedescribeButton.IsEnabled = true;
        }
        var fresh = _db.Get(path);
        if (fresh != null && ResultsList.SelectedItem is ResultItem still && still.Record.Path == path)
        {
            DetailTitle.Text = fresh.Title;
            DetailDescription.Text = fresh.Description;
            DetailKeywords.Text = fresh.People.Length > 0 ? $"{fresh.People}, {fresh.Keywords}" : fresh.Keywords;
            DetailStatus.Text = StatusLine(fresh);
        }
    }

    BrowseWindow? _browse;

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (_browse != null)
        {
            if (_browse.WindowState == WindowState.Minimized) _browse.WindowState = WindowState.Normal;
            _browse.Activate();
            return;
        }
        _browse = new BrowseWindow(_db, Exif(), ShowFromBrowse) { Owner = this };
        _browse.Closed += (_, _) => _browse = null;
        _browse.Show();
    }

    /// <summary>"Faces, describe again..." in Browse: show that one photo here, where those buttons are.</summary>
    void ShowFromBrowse(string path)
    {
        var rec = _db.Get(path);
        if (rec == null) return;
        LeaveSpecialList();
        _showingProblems = false;
        ++_searchVersion;
        var item = new ResultItem(rec, Exif());
        ResultsList.ItemsSource = new List<ResultItem> { item };
        ListHeader.Text = "Photo from Browse (type in Search to go back to the list)";
        ResultCount.Text = "1 photo";
        ResultsList.SelectedItem = item;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    void People_Click(object sender, RoutedEventArgs e)
    {
        var w = new PeopleWindow(_db) { Owner = this };
        w.ShowDialog();
        if (w.Changed) _ = AfterPeopleChangedAsync(null);
        if (w.SearchFor != null) SearchBox.Text = w.SearchFor;
        if (w.OpenGroups) _ = NameFaceGroupsAsync();
    }

    async Task NameFaceGroupsAsync()
    {
        var w = new FaceGroupsWindow(_db, Exif()) { Owner = this };
        w.ShowDialog();
        if (!w.Changed) return;
        await AfterPeopleChangedAsync(null);
        if (ResultsList.SelectedItem is ResultItem item)
        {
            var fresh = _db.Get(item.Record.Path);
            if (fresh != null) DetailStatus.Text = StatusLine(fresh);
            await LoadDetailsAsync(item.Record.Path);
        }
    }

    void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e) => OpenPhoto_Click(sender, e);

    void OpenPhoto_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultItem item) return;
        var file = PathFinder.Locate(item.Record.Path);
        if (file == null) { ShowNotFound(item.Record.Path); return; }
        TryStart(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultItem item) return;
        var file = PathFinder.Locate(item.Record.Path);
        if (file == null) { ShowNotFound(item.Record.Path); return; }
        TryStart(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", file }, UseShellExecute = false });
    }

    List<long> _missingIds = [];

    /// <summary>Shows (or hides) the "N missing" link next to the counts.</summary>
    void SetMissing(List<long> ids)
    {
        _missingIds = ids;
        MissingText.Text = ids.Count > 0 ? $"  ·  {ids.Count:N0} missing" : "";
    }

    async void ShowMissing_Click(object sender, RoutedEventArgs e)
    {
        if (_missingIds.Count == 0 || _runCts != null) return;
        try
        {
            if (await OfferToRemoveMissingAsync(_missingIds)) SetMissing([]);
        }
        catch (Exception ex)
        {
            Log.Error("Removing missing photos failed", ex);
            MessageBox.Show(this, "Couldn't remove the photos: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Offers to forget photos whose files are gone from the folder. True if they were removed.</summary>
    async Task<bool> OfferToRemoveMissingAsync(List<long> ids)
    {
        var answer = MessageBox.Show(this,
            $"{ids.Count:N0} photo(s) that SimplePhotoCatalog knows about are no longer in this folder. They were deleted, or moved somewhere outside this folder.\n\n" +
            "Remove them from SimplePhotoCatalog's list?\n\n" +
            "• Yes: remove them. Your files are not touched.\n" +
            "• No: keep them. Choose this if you moved them to another folder; pick that folder and click Start to reconnect them.",
            "SimplePhotoCatalog", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return false;
        var uids = _db.GetUids(ids);
        int n = await Task.Run(() => _db.DeletePhotos(ids));
        ThumbnailCache.Remove(uids);
        Log.Info($"Removed {n} missing photos from the database");
        RefreshCounts();
        await RunSearchAsync();
        return true;
    }

    async void RemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not ResultItem item) return;
        var r = item.Record;
        var answer = MessageBox.Show(this,
            $"Remove this photo from SimplePhotoCatalog?\n\n{r.Path}\n\nIts description, faces and names are removed from SimplePhotoCatalog. " +
            "The photo file itself is NOT deleted or changed.\n\nIf the file is still in your photo folder, the next Start will describe it again.",
            "SimplePhotoCatalog", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            var uids = _db.GetUids([r.Id]);
            await Task.Run(() => _db.DeletePhotos([r.Id]));
            ThumbnailCache.Remove(uids);
            Log.Info("Removed from database: " + r.Path);
            NoSelectionText.Visibility = Visibility.Visible;
            DetailsPanel.Visibility = Visibility.Collapsed;
            RefreshCounts();
            await RunSearchAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Remove photo failed", ex);
            MessageBox.Show(this, "Couldn't remove the photo: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Called by Settings after the whole database was cleared.</summary>
    public async Task AfterDatabaseClearedAsync()
    {
        SetMissing([]);
        NoSelectionText.Visibility = Visibility.Visible;
        DetailsPanel.Visibility = Visibility.Collapsed;
        RefreshCounts();
        await RunSearchAsync();
    }

    void ShowNotFound(string path) =>
        MessageBox.Show(this, $"This photo isn't at this location anymore:\n\n{path}\n\nIt may have been moved, renamed or deleted. " +
            "If you moved it, choose the folder it's in now and click Start; SimplePhotoCatalog will recognize it and keep its description.",
            "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);

    void TryStart(ProcessStartInfo psi)
    {
        try { Process.Start(psi); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open it: {ex.Message}", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // ---------- Closing ----------

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_runCts != null && _runTask != null)
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "SimplePhotoCatalog is still working. Stop and close?\n\nNothing is lost: finished photos are saved and the rest continue next time.",
                    "SimplePhotoCatalog", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            _runCts.Cancel();
            StatusText.Text = "Finishing the current photos, then closing...";
            IsEnabled = false;
            try { await _runTask; } catch { /* already logged */ }
            _runCts = null;
            _runTask = null;
            Close();
            return;
        }
        RememberWindowSize();
        base.OnClosing(e);
    }
}
