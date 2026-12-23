using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using SimplePhoto.Services;

namespace SimplePhoto;

/// <summary>Name many faces at once: one box per look-alike group, every face checked, uncheck the ones that don't belong.</summary>
public partial class FaceGroupsWindow : Window
{
    const int FacesPerGroup = 48;
    const int MaxGroups = 25;
    /// <summary>Fetched so that each "Show" choice still has enough groups after filtering.</summary>
    const int FetchGroups = 60;

    readonly IPhotoStore _db;
    readonly ExifTool _exif;
    CancellationTokenSource _cts = new();
    CancellationTokenSource _cropCts = new();
    CancellationTokenSource _previewCts = new();
    List<GroupVm> _all = [];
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
        StatusLine.Text = rematch ? "Using your new names to find more groups..." : "Finding groups of faces...";
        List<PhotoDatabase.FaceGroup> groups;
        List<string> names;
        try
        {
            (groups, names) = await Task.Run(() =>
            {
                if (rematch) _db.MatchPeople();
                return (_db.GetFaceGroups(FacesPerGroup, FetchGroups), _db.GetPeople().Select(p => p.Name).ToList());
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

        _all = groups.Select(g => new GroupVm(g, names)).ToList();
        RefreshButton.IsEnabled = true;
        ClearPreview();
        await ShowFilteredAsync();
    }

    /// <summary>Shows the groups that match the "Show" choice (checks you made are kept when you switch).</summary>
    async Task ShowFilteredAsync()
    {
        int mode = ShowBox.SelectedIndex;
        var vms = _all.Where(g => mode switch { 1 => g.IsGuess, 2 => !g.IsGuess, _ => true }).Take(MaxGroups).ToList();
        GroupsList.ItemsSource = vms;
        string what = mode switch { 1 => "SimplePhotoCatalog's guesses", 2 => "faces with no name", _ => "faces you haven't confirmed" };
        StatusLine.Text = vms.Count == 0
            ? $"No groups of {what} right now. (SimplePhotoCatalog looks for faces when you press Start with \"Recognize faces\" on in Settings, " +
              "and faces that appear only once aren't grouped: name those from the photo itself.)"
            : $"{vms.Count} group{(vms.Count == 1 ? "" : "s")} of {what}. Pictures of the faces are loading; you can start naming right away.";
        _cropCts.Cancel();
        _cropCts = new CancellationTokenSource();
        await LoadCropsAsync(vms, _cropCts.Token);
    }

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
        var no = g.Faces.Where(f => !f.IsChecked).Select(f => f.Face.FaceId).ToList();
        if (yes.Count == 0)
        {
            MessageBox.Show(this, "No faces are checked. Check the faces that are this person.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await SaveAsync(g, () => _db.NameFaces(yes, name, no),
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
        await SaveAsync(g, () => _db.IgnoreFaces(ids), $"✓ {ids.Count} face{(ids.Count == 1 ? "" : "s")} won't be named.");
    }

    async Task SaveAsync(GroupVm g, Action save, string doneText)
    {
        IsEnabled = false;
        try
        {
            await Task.Run(save);
            Changed = true;
            g.MarkDone(doneText);
            if (_selected?.Group == g) PreviewCheck.IsEnabled = false;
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
        public string ToolTip => System.IO.Path.GetFileName(Face.Path) + "\n" + System.IO.Path.GetDirectoryName(Face.Path) + "\nClick to see it larger";
    }

    public sealed class GroupVm : Notify
    {
        public ObservableCollection<FaceVm> Faces { get; }
        public List<string> KnownNames { get; }
        public string Header { get; }
        public bool IsGuess { get; }
        string _name;
        public string Name { get => _name; set => Set(ref _name, value); }
        public string CheckedText => $"{Faces.Count(f => f.IsChecked)} of {Faces.Count} checked";
        bool _done;
        public bool IsDone { get => _done; private set { Set(ref _done, value); Raise(nameof(IsOpen)); } }
        public bool IsOpen => !_done;
        string _doneText = "";
        public string DoneText { get => _doneText; private set => Set(ref _doneText, value); }

        public GroupVm(PhotoDatabase.FaceGroup g, List<string> names)
        {
            KnownNames = names;
            IsGuess = g.PersonId != null;
            _name = g.SuggestedName;
            Faces = new ObservableCollection<FaceVm>(g.Faces.Select(f => new FaceVm { Face = f, Group = this }));
            var more = g.TotalFaces > g.Faces.Count
                ? $" Showing the closest {g.Faces.Count} of {g.TotalFaces}; after saving, click \"Find more groups\" for the rest." : "";
            Header = (g.PersonId != null
                ? $"SimplePhotoCatalog thinks these {g.TotalFaces} faces are {g.SuggestedName}. Uncheck any that aren't, then save to confirm."
                : $"These {g.TotalFaces} faces look like the same person. Who is it?") + more;
        }

        public void Recount() => Raise(nameof(CheckedText));

        public void MarkDone(string text)
        {
            DoneText = text;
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
