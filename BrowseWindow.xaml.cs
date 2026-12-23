using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SimplePhoto.Services;

namespace SimplePhoto;

/// <summary>Browse, sort and filter every photo in the library (on this PC or the shared library).</summary>
public partial class BrowseWindow : Window
{
    const int Limit = 50000;

    readonly IPhotoStore _db;
    readonly ExifTool _exif;
    readonly Action<string> _showInMain;
    readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly DispatcherTimer _resize = new() { Interval = TimeSpan.FromMilliseconds(150) };
    List<BrowseCell> _cells = [];
    List<PersonFilter> _people = [];
    BrowseCell? _selected;
    int _version;
    bool _ready;
    CancellationTokenSource _detailCts = new();

    public BrowseWindow(IPhotoStore db, ExifTool exif, Action<string> showInMain)
    {
        InitializeComponent();
        WindowFit.Apply(this);
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 20);
        Height = Math.Min(Height, area.Height - 20);
        _db = db;
        _exif = exif;
        _showInMain = showInMain;
        _typing.Tick += async (_, _) => { _typing.Stop(); await RunQueryAsync(); };
        _resize.Tick += (_, _) => { _resize.Stop(); BuildRows(); };
        Loaded += async (_, _) =>
        {
            _ready = true;
            await LoadFacetsAsync();
            await RunQueryAsync();
            SearchBox.Focus();
        };
        Closed += (_, _) => _detailCts.Cancel();
    }

    // ---------------- filters ----------------

    async Task LoadFacetsAsync()
    {
        BrowseFacets facets;
        try { facets = await Task.Run(_db.GetBrowseFacets); }
        catch (Exception ex)
        {
            Log.Error("Could not load browse filters", ex);
            CountText.Text = "Couldn't read the library. " + ServerHint(ex);
            return;
        }
        BuildDateTree(facets.Months, facets.Total);
        BuildFolderTree(facets.Folders, facets.Total);
        var ticked = new HashSet<string>(_people.Where(p => p.IsChecked).Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
        _people = facets.People.Select(p => new PersonFilter(p.Value, p.Count) { IsChecked = ticked.Contains(p.Value) }).ToList();
        PeopleList.ItemsSource = _people;
        NoPeopleText.Visibility = _people.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static readonly string[] MonthNames = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.MonthNames;

    void BuildDateTree(List<CountedValue> months, int total)
    {
        string current = (DateTree.SelectedItem as TreeViewItem)?.Tag as string ?? "";
        DateTree.Items.Clear();
        var any = Node($"Any date  ({total:N0})", "");
        DateTree.Items.Add(any);
        foreach (var year in months.Where(m => m.Value != "none").GroupBy(m => m.Value[..4]).OrderByDescending(g => g.Key))
        {
            var y = Node($"{year.Key}  ({year.Sum(m => m.Count):N0})", year.Key);
            foreach (var m in year.OrderBy(m => m.Value))
            {
                int month = int.TryParse(m.Value[5..], out var mm) ? mm : 0;
                y.Items.Add(Node($"{(month is >= 1 and <= 12 ? MonthNames[month - 1] : m.Value)}  ({m.Count:N0})", m.Value));
            }
            DateTree.Items.Add(y);
        }
        var none = months.FirstOrDefault(m => m.Value == "none");
        if (none != null) DateTree.Items.Add(Node($"Unknown date  ({none.Count:N0})", "none"));
        Reselect(DateTree, current);
    }

    sealed class FolderNode
    {
        public required string Path;
        public required string Name;
        public int Count;
        public readonly SortedDictionary<string, FolderNode> Children = new(StringComparer.OrdinalIgnoreCase);
    }

    void BuildFolderTree(List<CountedValue> folders, int total)
    {
        string current = (FolderTree.SelectedItem as TreeViewItem)?.Tag as string ?? "";
        var roots = new SortedDictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders.Where(f => f.Value.Length > 0))
        {
            var path = f.Value;
            // Where each part of the path ends ("\\PC\share" counts as one part).
            int start = path.StartsWith(@"\\", StringComparison.Ordinal) ? path.IndexOf('\\', 2) : -1;
            var cuts = new List<int>();
            for (int i = Math.Max(start, 0) + 1; i < path.Length; i++)
                if (path[i] is '\\' or '/') cuts.Add(i);
            cuts.Add(path.Length);
            var level = roots;
            int prev = 0;
            foreach (var cut in cuts)
            {
                var part = path[..cut];
                if (part.Length == 0 || part.EndsWith(':')) { prev = cut; continue; }
                if (!level.TryGetValue(part, out var node))
                    level[part] = node = new FolderNode { Path = part, Name = path[prev..cut].Trim('\\', '/') };
                node.Count += f.Count;
                level = node.Children;
                prev = cut;
            }
        }
        FolderTree.Items.Clear();
        FolderTree.Items.Add(Node($"Any folder  ({total:N0})", ""));
        foreach (var r in roots.Values) FolderTree.Items.Add(FolderItem(r, null));
        Reselect(FolderTree, current);
    }

    /// <summary>A chain of folders with one subfolder each (like \\PC\Users\Me\Pictures) is shown as one line.</summary>
    static TreeViewItem FolderItem(FolderNode n, string? prefix)
    {
        var name = prefix == null ? n.Name : prefix + "\\" + n.Name;
        if (n.Children.Count == 1 && n.Children.Values.First().Count == n.Count)
            return FolderItem(n.Children.Values.First(), name);
        var item = Node($"{name}  ({n.Count:N0})", n.Path);
        item.ToolTip = n.Path;
        foreach (var c in n.Children.Values) item.Items.Add(FolderItem(c, null));
        return item;
    }

    static TreeViewItem Node(string header, string tag) => new() { Header = header, Tag = tag, Padding = new Thickness(1) };

    static void Reselect(TreeView tree, string tag)
    {
        foreach (var item in All(tree.Items))
            if ((item.Tag as string ?? "") == tag)
            {
                for (var p = item.Parent as TreeViewItem; p != null; p = p.Parent as TreeViewItem) p.IsExpanded = true;
                item.IsSelected = true;
                return;
            }
        if (tree.Items.Count > 0 && tree.Items[0] is TreeViewItem first) first.IsSelected = true;
    }

    static IEnumerable<TreeViewItem> All(ItemCollection items)
    {
        foreach (var o in items)
            if (o is TreeViewItem t)
            {
                yield return t;
                foreach (var c in All(t.Items)) yield return c;
            }
    }

    BrowseQuery CurrentQuery() => new()
    {
        Text = SearchBox.Text ?? "",
        Date = (DateTree.SelectedItem as TreeViewItem)?.Tag as string ?? "",
        Folder = (FolderTree.SelectedItem as TreeViewItem)?.Tag as string ?? "",
        People = _people.Where(p => p.IsChecked).Select(p => p.Name).ToList(),
        FacesWithoutName = NoNameCheck.IsChecked == true,
        Photos = PhotosCheck.IsChecked == true,
        Videos = VideosCheck.IsChecked == true,
        OnlyRaw = RawCheck.IsChecked == true,
        HasLocation = PlaceBox.SelectedIndex switch { 1 => true, 2 => false, _ => null },
        Statuses = new[] { (DescribedCheck, "Described"), (WrittenCheck, "Written"), (ProblemCheck, "Error") }
            .Where(x => x.Item1.IsChecked == true).Select(x => x.Item2).ToList(),
        OnlyDuplicates = DuplicatesCheck.IsChecked == true,
        Sort = (SortBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "taken_desc",
        Limit = Limit,
    };

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (!_ready) return;
        _typing.Stop();
        _typing.Start();
    }

    async void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_ready) await RunQueryAsync();
    }

    async void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_ready) await RunQueryAsync();
    }

    async void ClearFilters_Click(object sender, RoutedEventArgs e)
    {
        _ready = false;
        SearchBox.Text = "";
        Reselect(DateTree, "");
        Reselect(FolderTree, "");
        foreach (var p in _people) p.IsChecked = false;
        NoNameCheck.IsChecked = RawCheck.IsChecked = DescribedCheck.IsChecked = WrittenCheck.IsChecked =
            ProblemCheck.IsChecked = DuplicatesCheck.IsChecked = false;
        PhotosCheck.IsChecked = VideosCheck.IsChecked = true;
        PlaceBox.SelectedIndex = 0;
        _ready = true;
        await RunQueryAsync();
    }

    async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _ready = false;
        await LoadFacetsAsync();
        _ready = true;
        await RunQueryAsync();
    }

    // ---------------- results ----------------

    async Task RunQueryAsync()
    {
        var q = CurrentQuery();
        var version = ++_version;
        CountText.Text = "Looking...";
        BrowseResult result;
        try { result = await Task.Run(() => _db.Browse(q)); }
        catch (Exception ex)
        {
            if (version != _version) return;
            Log.Error("Browse failed", ex);
            CountText.Text = "Couldn't read the library. " + ServerHint(ex);
            return;
        }
        if (version != _version) return;
        _cells = result.Items.Select(i => new BrowseCell(i, _exif)).ToList();
        CountText.Text = result.Total == 0 ? "No photos match"
            : result.Total > result.Items.Count ? $"Showing the first {result.Items.Count:N0} of {result.Total:N0} photos. Use the filters to narrow it down."
            : result.Total == 1 ? "1 photo" : $"{result.Total:N0} photos";
        EmptyText.Text = "No photos match these filters. Try \"Clear all filters\".";
        EmptyText.Visibility = _cells.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _grouping = q.Sort switch { "taken_desc" or "taken_asc" => Grouping.Month, "path" => Grouping.Folder, _ => Grouping.None };
        ApplySize();
        BuildRows();
        TableList.ItemsSource = _cells;
        if (_selected != null)
        {
            var again = _cells.FirstOrDefault(c => c.Data.Id == _selected.Data.Id);
            if (again != null) Select(again, scroll: false);
            else ClearDetails();
        }
    }

    enum Grouping { None, Month, Folder }
    Grouping _grouping;

    void ApplySize()
    {
        foreach (var c in _cells) c.Size = SizeSlider.Value;
    }

    /// <summary>Splits the photos into rows that fit the window, with a heading wherever the month (or folder) changes.</summary>
    void BuildRows()
    {
        double width = GridList.ActualWidth - SystemParameters.VerticalScrollBarWidth - 8;
        int perRow = Math.Max(1, (int)(width / (SizeSlider.Value + 10)));
        var rows = new List<object>();
        string? group = null;
        var row = new List<BrowseCell>();
        foreach (var c in _cells)
        {
            var g = _grouping switch { Grouping.Month => c.MonthText, Grouping.Folder => c.FolderPath, _ => null };
            if (g != group && _grouping != Grouping.None)
            {
                if (row.Count > 0) { rows.Add(new BrowsePhotoRow(row)); row = []; }
                int count = 0;
                for (int i = _cells.IndexOf(c); i < _cells.Count; i++)
                {
                    var gi = _grouping == Grouping.Month ? _cells[i].MonthText : _cells[i].FolderPath;
                    if (gi != g) break;
                    count++;
                }
                rows.Add(new BrowseHeaderRow($"{g}  ·  {count:N0} photo{(count == 1 ? "" : "s")}"));
                group = g;
            }
            row.Add(c);
            if (row.Count == perRow) { rows.Add(new BrowsePhotoRow(row)); row = []; }
        }
        if (row.Count > 0) rows.Add(new BrowsePhotoRow(row));
        GridList.ItemsSource = rows;
    }

    void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        ApplySize();
        _resize.Stop();
        _resize.Start();
    }

    void GridList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_ready || Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1) return;
        _resize.Stop();
        _resize.Start();
    }

    void View_Click(object sender, RoutedEventArgs e)
    {
        bool list = sender == ListButton;
        ListButton.IsChecked = list;
        GridButton.IsChecked = !list;
        TableList.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        GridList.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
        if (list && _selected != null) { TableList.SelectedItem = _selected; TableList.ScrollIntoView(_selected); }
    }

    void Cell_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not BrowseCell c) return;
        Select(c, scroll: false);
        if (e.ClickCount == 2) OpenViewer(c);
    }

    void GridList_KeyDown(object sender, KeyEventArgs e)
    {
        if (_selected == null || _cells.Count == 0) return;
        int i = _cells.IndexOf(_selected);
        int perRow = Math.Max(1, (int)((GridList.ActualWidth - SystemParameters.VerticalScrollBarWidth - 8) / (SizeSlider.Value + 10)));
        int next = e.Key switch
        {
            Key.Right => i + 1, Key.Left => i - 1, Key.Down => i + perRow, Key.Up => i - perRow,
            Key.Home => 0, Key.End => _cells.Count - 1, _ => -999,
        };
        if (e.Key == Key.Enter) { OpenViewer(_selected); e.Handled = true; return; }
        if (next == -999) return;
        Select(_cells[Math.Clamp(next, 0, _cells.Count - 1)], scroll: true);
        e.Handled = true;
    }

    void TableList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TableList.SelectedItem is BrowseCell c && c != _selected) Select(c, scroll: false);
    }

    void TableList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TableList.SelectedItem is BrowseCell c) OpenViewer(c);
    }

    void Select(BrowseCell c, bool scroll)
    {
        if (_selected != null) _selected.IsSelected = false;
        _selected = c;
        c.IsSelected = true;
        if (TableList.SelectedItem != c) TableList.SelectedItem = c;
        if (scroll && GridList.ItemsSource is List<object> rows)
        {
            var row = rows.OfType<BrowsePhotoRow>().FirstOrDefault(r => r.Cells.Contains(c));
            if (row != null) GridList.ScrollIntoView(row);
        }
        _ = ShowDetailsAsync(c);
    }

    // ---------------- details ----------------

    PhotoRecord? _detail;

    void ClearDetails()
    {
        _selected = null;
        _detail = null;
        DetailsPanel.Visibility = Visibility.Collapsed;
        NoSelection.Visibility = Visibility.Visible;
    }

    async Task ShowDetailsAsync(BrowseCell c)
    {
        _detailCts.Cancel();
        _detailCts = new CancellationTokenSource();
        var ct = _detailCts.Token;
        NoSelection.Visibility = Visibility.Collapsed;
        DetailsPanel.Visibility = Visibility.Visible;
        DetailImage.Source = c.Item.Thumbnail;
        DetailTitle.Text = c.Title;
        DetailDescription.Text = "";
        DetailPeople.Text = c.Data.People.Length > 0 ? c.Data.People : "None named";
        DetailTaken.Text = c.TakenText.Length > 0 ? c.TakenText : "Unknown";
        DetailLocation.Text = "";
        DetailMapLine.Visibility = Visibility.Collapsed;
        DetailKeywords.Text = "";
        DetailPath.Text = c.Data.Path;
        DetailStatus.Text = "";
        OpenButton.Content = c.Item.IsVideo ? "Play video" : "Open";

        PhotoRecord? r;
        try { r = await Task.Run(() => _db.Get(c.Data.Path), ct); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Log.Error("Could not read photo details", ex); DetailStatus.Text = "Couldn't read the details. " + ServerHint(ex); return; }
        if (ct.IsCancellationRequested || _selected != c || r == null) return;
        _detail = r;
        DetailTitle.Text = r.Title.Length > 0 ? r.Title : r.FileName;
        DetailDescription.Text = r.Description;
        DetailKeywords.Text = r.Keywords;
        DetailTaken.Text = PhotoInfoText.Taken(r);
        DetailLocation.Text = PhotoInfoText.Location(r);
        DetailMapLine.Visibility = r.Latitude != null ? Visibility.Visible : Visibility.Collapsed;
        DetailStatus.Text = r.Status switch
        {
            "Written" => "Written into the file.",
            "Described" => "Saved in SimplePhotoCatalog, not yet written into the file.",
            "Error" => "Problem: " + r.Error,
            _ => "",
        };

        // A sharper picture than the thumbnail.
        try
        {
            var jpeg = await Task.Run(() =>
            {
                var file = PathFinder.Locate(r.Path);
                return file == null ? null : ImageLoader.LoadUprightAsync(file, 800, _exif, ct, preferSmallPreview: true).GetAwaiter().GetResult().Jpeg;
            }, ct);
            if (!ct.IsCancellationRequested && _selected == c && ThumbnailCache.ToBitmap(jpeg) is { } bmp) DetailImage.Source = bmp;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Could not load preview for " + r.Path, ex); }
    }

    void DetailImage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && _selected != null) OpenViewer(_selected);
    }

    void FullScreen_Click(object sender, RoutedEventArgs e)
    {
        if (_selected != null) OpenViewer(_selected);
    }

    void OpenViewer(BrowseCell c)
    {
        var v = new ViewerWindow(_db, _exif, _cells, _cells.IndexOf(c)) { Owner = this };
        v.ShowDialog();
        if (v.CurrentCell is { } last && last != _selected) Select(last, scroll: true);
    }

    void Map_Click(object sender, RoutedEventArgs e) => PhotoInfoText.OpenMap(_detail);

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var file = PathFinder.Locate(_selected.Data.Path);
        if (file == null) { NotFound(_selected.Data.Path); return; }
        PhotoInfoText.TryStart(new ProcessStartInfo(file) { UseShellExecute = true }, this);
    }

    void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var file = PathFinder.Locate(_selected.Data.Path);
        if (file == null) { NotFound(_selected.Data.Path); return; }
        PhotoInfoText.TryStart(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", file }, UseShellExecute = false }, this);
    }

    void ShowInMain_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _showInMain(_selected.Data.Path);
    }

    void NotFound(string path) =>
        MessageBox.Show(this, "The file isn't at this location anymore:\n" + path + "\n\nIf you moved it, choose its new folder in the main window and press Start.",
            "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);

    static string ServerHint(Exception ex) => ex switch
    {
        ServerUnavailableException or ServerKeyException => ex.Message,
        InvalidOperationException when ex.Message.StartsWith("SimplePhotoCatalog Server", StringComparison.Ordinal) =>
            "SimplePhotoCatalog Server on the storage PC is probably an older version: install SimplePhotoCatalog Server 0.10.0 there.",
        _ => ex.Message,
    };
}

// ---------------- view models ----------------

public abstract class BrowseNotify : INotifyPropertyChanged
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

public sealed class BrowseCell : BrowseNotify
{
    public BrowseItem Data { get; }
    public ResultItem Item { get; }

    public BrowseCell(BrowseItem data, ExifTool exif)
    {
        Data = data;
        Item = new ResultItem(new PhotoRecord
        {
            Id = data.Id, Path = data.Path, Uid = data.Uid, Title = data.Title, People = data.People, TakenAt = data.TakenAt,
        }, exif);
        Taken = DateTime.TryParse(data.TakenAt, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t : null;
    }

    public DateTime? Taken { get; }
    public string Title => Data.Title.Length > 0 ? Data.Title : Path.GetFileName(Data.Path);
    public string TakenText => Taken?.ToString("MMM d, yyyy  h:mm tt") ?? "";
    public string MonthText => Taken?.ToString("MMMM yyyy") ?? "Unknown date";
    public string FolderPath => Path.GetDirectoryName(Data.Path) ?? "";
    public string FolderName => Path.GetFileName(FolderPath);
    public string SizeText => Data.FileSize <= 0 ? "" : Data.FileSize >= 1 << 20 ? $"{Data.FileSize / 1048576.0:0.0} MB" : $"{Data.FileSize / 1024:N0} KB";
    public string ToolTip => Title + (TakenText.Length > 0 ? "\n" + TakenText : "") + (Data.People.Length > 0 ? "\n" + Data.People : "") + "\n" + Data.Path;

    double _size = 160;
    public double Size { get => _size; set { Set(ref _size, value); Raise(nameof(ImageHeight)); Raise(nameof(ShowTitle)); } }
    public double ImageHeight => Math.Round(_size * 0.75);
    public bool ShowTitle => _size >= 120;

    bool _selected;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }
}

public sealed class BrowseHeaderRow(string text)
{
    public string Text { get; } = text;
}

public sealed class BrowsePhotoRow(List<BrowseCell> cells)
{
    public List<BrowseCell> Cells { get; } = cells;
}

public sealed class PersonFilter(string name, int count) : BrowseNotify
{
    public string Name { get; } = name;
    public string Label { get; } = $"{name}  ({count:N0})";
    bool _checked;
    public bool IsChecked { get => _checked; set => Set(ref _checked, value); }
}

/// <summary>Date and place shown the same way everywhere.</summary>
public static class PhotoInfoText
{
    static readonly System.Globalization.CultureInfo Ci = System.Globalization.CultureInfo.InvariantCulture;

    public static string Taken(PhotoRecord r) =>
        DateTime.TryParse(r.TakenAt, Ci, System.Globalization.DateTimeStyles.None, out var t)
            ? t.ToString("dddd, MMMM d, yyyy 'at' h:mm tt") + (r.TakenSource == "file" ? " (file date)" : "")
            : "Unknown";

    public static string Location(PhotoRecord r) =>
        r.Latitude is double lat && r.Longitude is double lon
            ? $"{Math.Abs(lat).ToString("0.0000", Ci)}° {(lat >= 0 ? "N" : "S")}, {Math.Abs(lon).ToString("0.0000", Ci)}° {(lon >= 0 ? "E" : "W")}"
            : "Not recorded";

    public static void OpenMap(PhotoRecord? r)
    {
        if (r is not { Latitude: double lat, Longitude: double lon }) return;
        TryStart(new ProcessStartInfo($"https://www.google.com/maps/search/?api=1&query={lat.ToString("0.000000", Ci)},{lon.ToString("0.000000", Ci)}")
            { UseShellExecute = true }, null);
    }

    public static void TryStart(ProcessStartInfo psi, Window? owner)
    {
        try { Process.Start(psi); }
        catch (Exception ex)
        {
            Log.Error("Could not start " + psi.FileName, ex);
            if (owner != null) MessageBox.Show(owner, "Couldn't open it: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
