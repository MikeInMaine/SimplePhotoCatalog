using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SimplePhoto.Services;

namespace SimplePhoto;

/// <summary>
/// Every face that has no confirmed name and isn't marked "don't name". Look-alikes share a box, every face checked, so
/// many can be named at once. Faces that appear only once share boxes too, unchecked, to be named one at a time.
/// </summary>
public partial class FaceGroupsWindow : Window
{
    const int FacesPerGroup = 48;
    /// <summary>Faces that appear only once are shown this many to a box, so the name box stays in view.</summary>
    const int SinglesPerBox = 24;
    // A page is full when it has this many boxes or faces, whichever comes first.
    const int BoxesPerPage = 25;
    const int FacesPerPage = 600;

    readonly IPhotoStore _db;
    readonly ExifTool _exif;
    CancellationTokenSource _cts = new();
    CancellationTokenSource _cropCts = new();
    CancellationTokenSource _previewCts = new();
    List<GroupVm> _all = [];
    List<List<GroupVm>> _pages = [];
    int _page;
    bool _oldServer;
    FaceVm? _selected;

    /// <summary>True if any faces were named or ignored (the main window then updates the photos' names).</summary>
    public bool Changed { get; private set; }

    public FaceGroupsWindow(IPhotoStore db, ExifTool exif)
    {
        InitializeComponent();
        WindowFit.Apply(this);
        _db = db;
        _exif = exif;
        Loaded += async (_, _) => await LoadAsync(rematch: false);
        Closed += (_, _) => { _cts.Cancel(); _cropCts.Cancel(); _previewCts.Cancel(); };
    }

    async Task LoadAsync(bool rematch)
    {
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        RefreshButton.IsEnabled = false;
        GroupsList.ItemsSource = null;
        PrevButton.IsEnabled = NextButton.IsEnabled = false;
        PageText.Text = "";
        StatusLine.Text = (rematch ? "Using your new names to find more faces of the same people..." : "Finding faces...")
            + " With a big library this can take a minute or more.";
        List<PhotoDatabase.FaceGroup> groups;
        List<string> names;
        bool oldServer;
        try
        {
            (groups, names, oldServer) = await Task.Run(() =>
            {
                if (rematch) _db.MatchPeople();
                bool old = false;
                List<PhotoDatabase.FaceGroup> found;
                try { found = _db.GetUnnamedFaces(FacesPerGroup); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("Unknown request"))
                {
                    // A server before 0.12.0 only knows the biggest groups.
                    old = true;
                    found = _db.GetFaceGroups(FacesPerGroup, 60);
                }
                return (found, _db.GetPeople().Select(p => p.Name).ToList(), old);
            });
        }
        catch (Exception ex)
        {
            Log.Error("Could not load face groups", ex);
            StatusLine.Text = "Couldn't load the faces. " + ServerHint(ex);
            RefreshButton.IsEnabled = true;
            return;
        }
        if (ct.IsCancellationRequested) return;

        _oldServer = oldServer;
        var known = new ObservableCollection<string>(names); // shared, so a new name can be picked in every box
        _all = groups.Where(g => g.PersonId != null || g.TotalFaces > 1).Select(g => new GroupVm(g, known))
            .Concat(groups.Where(g => g.PersonId == null && g.TotalFaces == 1).SelectMany(g => g.Faces)
                .Chunk(SinglesPerBox).Select(faces => new GroupVm(faces, known)))
            .ToList();
        RefreshButton.IsEnabled = true;
        ClearPreview();
        await ShowFilteredAsync();
    }

    bool Matches(GroupVm g) => ShowBox.SelectedIndex switch { 1 => g.IsGuess, 2 => !g.IsGuess, 3 => g.IsSingles, _ => true };

    /// <summary>
    /// Splits the boxes that match the "Show" choice into pages (checks you made are kept when you switch). The pages
    /// then stay as they are while you name faces, so going to the next page never skips any.
    /// </summary>
    async Task ShowFilteredAsync()
    {
        _pages = [];
        int faces = 0;
        foreach (var g in _all.Where(g => Matches(g) && g.IsOpen))
        {
            if (_pages.Count == 0 || _pages[^1].Count >= BoxesPerPage || faces + g.Faces.Count > FacesPerPage)
            {
                _pages.Add([]);
                faces = 0;
            }
            _pages[^1].Add(g);
            faces += g.Faces.Count;
        }
        await ShowPageAsync(0);
    }

    async Task ShowPageAsync(int page)
    {
        _cropCts.Cancel();
        _cropCts = new CancellationTokenSource();
        _page = page;
        var vms = page < _pages.Count ? _pages[page] : [];
        // Let go of the pictures on other pages: thousands of them would fill the memory. They are kept on disk.
        var shown = vms.ToHashSet();
        foreach (var f in _all.Where(g => !shown.Contains(g)).SelectMany(g => g.Faces)) f.Unload();
        ClearPreview();
        GroupsList.ItemsSource = vms;
        GroupsScroll.ScrollToTop();
        PrevButton.IsEnabled = page > 0;
        NextButton.IsEnabled = page < _pages.Count - 1;
        PageText.Text = _pages.Count == 0 ? "" : $"Page {page + 1:N0} of {_pages.Count:N0}";
        UpdateStatus();
        await LoadCropsAsync(vms, _cropCts.Token);
    }

    void UpdateStatus()
    {
        int left = _all.Where(Matches).Sum(g => g.FacesLeft);
        int once = _all.Where(g => g.IsSingles && Matches(g)).Sum(g => g.FacesLeft);
        string what = ShowBox.SelectedIndex switch
        {
            1 => "guessed by SimplePhotoCatalog, waiting for you to confirm",
            2 => "with no name",
            3 => $"that appear{(left == 1 ? "s" : "")} only once",
            _ => "you haven't confirmed or skipped",
        };
        var text = _pages.Count == 0
            ? "No faces to show here. (SimplePhotoCatalog looks for faces when you press Start with \"Recognize faces\" on in Settings.)"
            : $"{left:N0} face{(left == 1 ? "" : "s")} {what}" +
              (once > 0 && ShowBox.SelectedIndex != 3 ? $", including {once:N0} that appear{(once == 1 ? "s" : "")} only once (at the end)" : "") + ".";
        if (_oldServer)
            text += " Some faces are left out, including all that appear only once: to see them, install SimplePhotoCatalog Server 0.12.0 on the storage PC.";
        StatusLine.Text = text;
    }

    async void Prev_Click(object sender, RoutedEventArgs e) => await ShowPageAsync(Math.Max(0, _page - 1));

    async void Next_Click(object sender, RoutedEventArgs e) => await ShowPageAsync(Math.Min(_pages.Count - 1, _page + 1));

    async void ShowBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _all.Count == 0 && GroupsList.ItemsSource == null) return;
        await ShowFilteredAsync();
    }

    /// <summary>Cuts each face out of its photo (once; then it is kept in the face picture cache).</summary>
    async Task LoadCropsAsync(List<GroupVm> groups, CancellationToken ct)
    {
        // Photos in the order they appear, so the top of the window fills in first.
        var byPhoto = groups.SelectMany(g => g.Faces).Where(f => f.Crop == null && f.Placeholder == FaceVm.Loading).GroupBy(f => f.Face.Path, StringComparer.OrdinalIgnoreCase).ToList();
        using var gate = new SemaphoreSlim(3);
        var tasks = byPhoto.Select(async photo =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var crops = await Task.Run(() => MakeCrops(photo.Key, photo.ToList(), ct), ct);
                if (ct.IsCancellationRequested) return; // another page is shown now
                foreach (var (vm, jpeg, problem) in crops)
                {
                    if (jpeg != null) vm.Crop = ThumbnailCache.ToBitmap(jpeg);
                    vm.Placeholder = vm.Crop == null ? problem ?? "Can't show this face" : "";
                }
            }
            catch (OperationCanceledException) { }
            finally { gate.Release(); }
        }).ToList();
        try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
    }

    List<(FaceVm Vm, byte[]? Jpeg, string? Problem)> MakeCrops(string path, List<FaceVm> faces, CancellationToken ct)
    {
        var result = new List<(FaceVm, byte[]?, string?)>();
        var missing = new List<FaceVm>();
        foreach (var f in faces)
        {
            var cached = FaceCropCache.Get(f.Face);
            if (cached != null) result.Add((f, cached, null));
            else missing.Add(f);
        }
        if (missing.Count == 0) return result;
        ct.ThrowIfCancellationRequested();
        var file = PathFinder.Locate(path);
        if (file == null)
        {
            foreach (var f in missing) result.Add((f, null, "Photo file not found"));
            return result;
        }
        try
        {
            var jpeg = ImageLoader.LoadUprightAsync(file, 1568, _exif, ct).GetAwaiter().GetResult().Jpeg;
            foreach (var f in missing)
            {
                var crop = FaceService.Crop(jpeg, f.Face.X, f.Face.Y, f.Face.W, f.Face.H, 200);
                FaceCropCache.Save(f.Face, crop);
                result.Add((f, crop, null));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Error("Could not cut faces out of " + path, ex);
            foreach (var f in missing) result.Add((f, null, "Can't open this photo"));
        }
        return result;
    }

    static string ServerHint(Exception ex) => ex switch
    {
        ServerUnavailableException or ServerKeyException => ex.Message,
        InvalidOperationException when ex.Message.StartsWith("SimplePhotoCatalog Server", StringComparison.Ordinal) =>
            "Your SimplePhotoCatalog Server is probably an older version: install the new SimplePhotoCatalog Server on the storage PC. (" + ex.Message + ")",
        _ => ex.Message,
    };

    void Face_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FaceVm f) _ = ShowPreviewAsync(f);
    }

    void ClearPreview()
    {
        _previewCts.Cancel();
        if (_selected != null) _selected.IsSelected = false;
        _selected = null;
        PreviewFace.Source = null;
        PreviewPhoto.Source = null;
        PreviewMark.Visibility = Visibility.Collapsed;
        PreviewHint.Visibility = Visibility.Visible;
        PreviewHint.Text = "Click a face to see it larger here, with the whole photo it comes from.";
        PreviewFile.Text = "";
        PreviewCheck.DataContext = null;
        PreviewCheck.IsEnabled = PreviewOpen.IsEnabled = false;
    }

    /// <summary>Shows the face bigger, and the whole photo with the face marked, in the panel on the right.</summary>
    async Task ShowPreviewAsync(FaceVm f)
    {
        _previewCts.Cancel();
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;
        if (_selected != null) _selected.IsSelected = false;
        _selected = f;
        f.IsSelected = true;
        PreviewFace.Source = f.Crop;
        PreviewPhoto.Source = null;
        PreviewMark.Visibility = Visibility.Collapsed;
        PreviewHint.Visibility = Visibility.Visible;
        PreviewHint.Text = "Opening the photo...";
        PreviewFile.Text = System.IO.Path.GetFileName(f.Face.Path) + "\n" + System.IO.Path.GetDirectoryName(f.Face.Path);
        PreviewCheck.DataContext = f;
        PreviewCheck.IsEnabled = !f.Group.IsDone;
        PreviewOpen.IsEnabled = true;

        byte[]? jpeg = null;
        string? problem = null;
        try
        {
            jpeg = await Task.Run(() =>
            {
                var file = PathFinder.Locate(f.Face.Path);
                if (file == null) { problem = "The photo file wasn't found at its saved location."; return null; }
                return ImageLoader.LoadUprightAsync(file, 1568, _exif, ct).GetAwaiter().GetResult().Jpeg;
            }, ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Log.Error("Could not open " + f.Face.Path, ex);
            problem = "Couldn't open the photo: " + ex.Message;
        }
        if (ct.IsCancellationRequested || _selected != f) return;

        var bmp = ThumbnailCache.ToBitmap(jpeg);
        if (bmp == null)
        {
            PreviewHint.Text = problem ?? "Couldn't show this photo.";
            return;
        }
        // Bigger face picture than the small one in the group, cut from the same photo.
        try { PreviewFace.Source = ThumbnailCache.ToBitmap(await Task.Run(() => FaceService.Crop(jpeg!, f.Face.X, f.Face.Y, f.Face.W, f.Face.H, 400))) ?? f.Crop; }
        catch (Exception ex) { Log.Error("Could not cut out the face", ex); }
        if (_selected != f) return;
        double w = bmp.PixelWidth, h = bmp.PixelHeight;
        PreviewPhoto.Source = bmp;
        PreviewPhotoGrid.Width = w;
        PreviewPhotoGrid.Height = h;
        // Same area as the face picture (a little bigger than the face itself).
        double cx = (f.Face.X + f.Face.W / 2) * w, cy = (f.Face.Y + f.Face.H / 2) * h;
        double side = Math.Max(f.Face.W * w, f.Face.H * h) * 1.3;
        PreviewMark.StrokeThickness = Math.Max(3, Math.Max(w, h) / 150);
        PreviewMark.Margin = new Thickness(Math.Max(0, cx - side / 2), Math.Max(0, cy - side / 2), 0, 0);
        PreviewMark.Width = Math.Min(side, w);
        PreviewMark.Height = Math.Min(side, h);
        PreviewMark.Visibility = Visibility.Visible;
        PreviewHint.Visibility = Visibility.Collapsed;
    }

    void PreviewOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var file = PathFinder.Locate(_selected.Face.Path);
        if (file == null)
        {
            MessageBox.Show(this, "The photo file wasn't found:\n" + _selected.Face.Path, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't open the photo: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    void CheckAll_Click(object sender, RoutedEventArgs e) => SetAll(sender, true);
    void UncheckAll_Click(object sender, RoutedEventArgs e) => SetAll(sender, false);

    static void SetAll(object sender, bool value)
    {
        if ((sender as FrameworkElement)?.Tag is not GroupVm g) return;
        foreach (var f in g.Faces) f.IsChecked = value;
    }

    async void SaveName_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GroupVm g) return;
        var name = (g.Name ?? "").Trim().Replace(",", " ");
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Please type a name first.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (name.Length > 60) name = name[..60];
        var yes = g.Faces.Where(f => f.IsChecked).Select(f => f.Face.FaceId).ToList();
        // Unchecked faces that appear only once are just faces you haven't got to yet, not "not this person".
        var no = g.IsSingles ? [] : g.Faces.Where(f => !f.IsChecked).Select(f => f.Face.FaceId).ToList();
        if (yes.Count == 0)
        {
            MessageBox.Show(this, "No faces are checked. Check the faces that are this person.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await SaveAsync(g, yes, name, () => _db.NameFaces(yes, name, no),
            $"✓ Saved {yes.Count} face{(yes.Count == 1 ? "" : "s")} as {name}." +
            (no.Count > 0 ? $" The {no.Count} unchecked face{(no.Count == 1 ? " won't be guessed as them" : "s won't be guessed as them")}." : ""));
    }

    async void Ignore_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not GroupVm g) return;
        var ids = g.Faces.Where(f => f.IsChecked).Select(f => f.Face.FaceId).ToList();
        if (ids.Count == 0)
        {
            MessageBox.Show(this, "No faces are checked.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await SaveAsync(g, ids, null, () => _db.IgnoreFaces(ids), $"✓ {ids.Count} face{(ids.Count == 1 ? "" : "s")} won't be named.");
    }

    async Task SaveAsync(GroupVm g, List<long> decided, string? name, Action save, string doneText)
    {
        IsEnabled = false;
        try
        {
            await Task.Run(save);
            Changed = true;
            if (name != null) g.AddKnownName(name);
            g.MarkSaved(decided, doneText);
            if (_selected?.Group == g)
            {
                if (g.IsDone) PreviewCheck.IsEnabled = false;
                else if (!g.Faces.Contains(_selected)) ClearPreview();
            }
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Log.Error("Could not save face names", ex);
            MessageBox.Show(this, "Couldn't save. " + ServerHint(ex), "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsEnabled = true; }
    }

    async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync(rematch: Changed);

    void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ---------------- view models ----------------

    public abstract class Notify : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
        protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class FaceVm : Notify
    {
        public required PhotoDatabase.GroupFace Face { get; init; }
        public required GroupVm Group { get; init; }
        bool _checked = true;
        public bool IsChecked { get => _checked; set { Set(ref _checked, value); Group.Recount(); } }
        BitmapSource? _crop;
        public BitmapSource? Crop { get => _crop; set => Set(ref _crop, value); }
        public const string Loading = "Loading...";
        string _placeholder = Loading;
        bool _selectedFace;
        public bool IsSelected { get => _selectedFace; set => Set(ref _selectedFace, value); }
        public string Placeholder { get => _placeholder; set => Set(ref _placeholder, value); }
        public void Unload() { Crop = null; Placeholder = Loading; }
        public string ToolTip => System.IO.Path.GetFileName(Face.Path) + "\n" + System.IO.Path.GetDirectoryName(Face.Path) + "\nClick to see it larger";
    }

    public sealed class GroupVm : Notify
    {
        public ObservableCollection<FaceVm> Faces { get; }
        public ObservableCollection<string> KnownNames { get; }
        string _header = "";
        public string Header { get => _header; private set => Set(ref _header, value); }
        public bool IsGuess { get; }
        /// <summary>A box of different people who each appear only once.</summary>
        public bool IsSingles { get; }
        /// <summary>How many of these faces you haven't decided yet.</summary>
        public int FacesLeft { get; private set; }
        string _name;
        public string Name { get => _name; set => Set(ref _name, value); }
        public string CheckedText => $"{Faces.Count(f => f.IsChecked)} of {Faces.Count} checked";
        bool _done;
        public bool IsDone { get => _done; private set { Set(ref _done, value); Raise(nameof(IsOpen)); } }
        public bool IsOpen => !_done;
        string _doneText = "";
        public string DoneText { get => _doneText; private set { Set(ref _doneText, value); Raise(nameof(HasDoneText)); } }
        public bool HasDoneText => _doneText.Length > 0;

        public GroupVm(PhotoDatabase.GroupFace[] singles, ObservableCollection<string> names)
        {
            KnownNames = names;
            IsSingles = true;
            FacesLeft = singles.Length;
            _name = "";
            Faces = new ObservableCollection<FaceVm>(singles.Select(f => new FaceVm { Face = f, Group = this, IsChecked = false }));
            SetSinglesHeader();
        }

        void SetSinglesHeader() => Header = (Faces.Count == 1
            ? "This face appears only once: it didn't match any other face."
            : $"These {Faces.Count} faces each appear only once: they didn't match any other face.")
            + " Check a face, type who it is, then save. For strangers, check them and click \"Don't name checked faces\".";

        public GroupVm(PhotoDatabase.FaceGroup g, ObservableCollection<string> names)
        {
            FacesLeft = g.TotalFaces;
            KnownNames = names;
            IsGuess = g.PersonId != null;
            _name = g.SuggestedName;
            Faces = new ObservableCollection<FaceVm>(g.Faces.Select(f => new FaceVm { Face = f, Group = this }));
            var more = g.TotalFaces > g.Faces.Count
                ? $" Showing the closest {g.Faces.Count} of {g.TotalFaces}; after saving, click \"Look again\" for the rest." : "";
            Header = (g.PersonId != null
                ? g.TotalFaces == 1
                    ? $"SimplePhotoCatalog thinks this face is {g.SuggestedName}. If it is, save to confirm."
                    : $"SimplePhotoCatalog thinks these {g.TotalFaces} faces are {g.SuggestedName}. Uncheck any that aren't, then save to confirm."
                : $"These {g.TotalFaces} faces look like the same person. Who is it?") + more;
        }

        public void Recount() => Raise(nameof(CheckedText));

        public void AddKnownName(string name)
        {
            if (KnownNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
            int at = 0;
            while (at < KnownNames.Count && StringComparer.OrdinalIgnoreCase.Compare(KnownNames[at], name) < 0) at++;
            KnownNames.Insert(at, name);
        }

        /// <summary>
        /// These faces are named or skipped. A look-alike box is then finished. In a box of faces that appear
        /// only once the others stay, because they are other people.
        /// </summary>
        public void MarkSaved(List<long> decided, string text)
        {
            FacesLeft -= decided.Count;
            DoneText = text;
            if (IsSingles)
            {
                var ids = decided.ToHashSet();
                foreach (var f in Faces.Where(f => ids.Contains(f.Face.FaceId)).ToList()) Faces.Remove(f);
                Name = "";
                Recount();
                if (Faces.Count > 0) { SetSinglesHeader(); return; }
                Header = "Faces that appear only once";
            }
            IsDone = true;
        }
    }
}

/// <summary>Small face pictures kept in %LOCALAPPDATA%\SimplePhoto\thumbs\faces so groups open fast the next time.</summary>
public static class FaceCropCache
{
    static readonly string Dir = Path.Combine(AppSettings.DataFolder, "thumbs", "faces");

    static string FileFor(PhotoDatabase.GroupFace f)
    {
        var key = (f.Uid.Length > 0 ? f.Uid : f.Path.ToLowerInvariant()) + $"|{f.X:F4}|{f.Y:F4}|{f.W:F4}|{f.H:F4}";
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Dir, hash + ".jpg");
    }

    public static byte[]? Get(PhotoDatabase.GroupFace f)
    {
        try { var file = FileFor(f); return File.Exists(file) ? File.ReadAllBytes(file) : null; }
        catch { return null; }
    }

    public static void Save(PhotoDatabase.GroupFace f, byte[] jpeg)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllBytes(FileFor(f), jpeg); }
        catch (Exception ex) { Log.Error("Could not save a face picture", ex); }
    }

    public static void Clear()
    {
        try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); }
        catch (Exception ex) { Log.Error("Could not remove face pictures", ex); }
    }
}
