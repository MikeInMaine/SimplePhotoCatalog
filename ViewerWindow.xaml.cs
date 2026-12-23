using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SimplePhoto.Services;

namespace SimplePhoto;

/// <summary>Full-screen viewer: arrow keys for next/previous, Space for a slideshow, I to hide the info, Esc to close.</summary>
public partial class ViewerWindow : Window
{
    readonly IPhotoStore _db;
    readonly ExifTool _exif;
    readonly List<BrowseCell> _cells;
    readonly int _maxEdge;
    readonly Dictionary<string, BitmapSource> _cache = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> _cacheOrder = new();
    readonly DispatcherTimer _slideshow = new() { Interval = TimeSpan.FromSeconds(4) };
    int _index;
    CancellationTokenSource _cts = new();
    PhotoRecord? _record;

    public BrowseCell? CurrentCell => _index >= 0 && _index < _cells.Count ? _cells[_index] : null;

    public ViewerWindow(IPhotoStore db, ExifTool exif, List<BrowseCell> cells, int index)
    {
        InitializeComponent();
        _db = db;
        _exif = exif;
        _cells = cells;
        _index = Math.Clamp(index, 0, Math.Max(0, cells.Count - 1));
        // Big enough for the screen, without decoding huge originals.
        _maxEdge = (int)Math.Clamp(Math.Max(SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight) * 1.25, 1600, 3200);
        _slideshow.Tick += (_, _) => Move(+1, wrap: true);
        Loaded += (_, _) => { _ = ShowAsync(); Focus(); };
        Closed += (_, _) => { _cts.Cancel(); _slideshow.Stop(); };
    }

    void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Right: case Key.PageDown: StopSlideshow(); Move(+1); break;
            case Key.Left: case Key.PageUp: StopSlideshow(); Move(-1); break;
            case Key.Home: StopSlideshow(); _index = 0; _ = ShowAsync(); break;
            case Key.End: StopSlideshow(); _index = _cells.Count - 1; _ = ShowAsync(); break;
            case Key.Space: ToggleSlideshow(); break;
            case Key.I: ToggleInfo(); break;
            case Key.Enter: if (CurrentCell?.Item.IsVideo == true) Play_Click(this, e); break;
            default: return;
        }
        e.Handled = true;
    }

    void Move(int step, bool wrap = false)
    {
        if (_cells.Count == 0) return;
        int next = _index + step;
        if (wrap) next = (next + _cells.Count) % _cells.Count;
        if (next < 0 || next >= _cells.Count) return;
        _index = next;
        _ = ShowAsync();
    }

    void ToggleSlideshow()
    {
        if (_slideshow.IsEnabled) StopSlideshow();
        else { _slideshow.Start(); UpdateFooter(); }
    }

    void StopSlideshow()
    {
        if (!_slideshow.IsEnabled) return;
        _slideshow.Stop();
        UpdateFooter();
    }

    void ToggleInfo()
    {
        bool show = InfoPanel.Visibility != Visibility.Visible;
        InfoPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InfoColumn.Width = show ? new GridLength(360) : new GridLength(0);
    }

    void UpdateFooter()
    {
        FooterText.Text = $"{_index + 1:N0} of {_cells.Count:N0}   ·   ← → previous / next   ·   Space: " +
            (_slideshow.IsEnabled ? "stop slideshow" : "slideshow") + "   ·   I: hide/show info   ·   Esc: close";
    }

    async Task ShowAsync()
    {
        if (CurrentCell is not { } cell) { Close(); return; }
        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        UpdateFooter();
        bool video = cell.Item.IsVideo;
        PlayButton.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        PictureMessage.Text = "";
        Picture.Source = _cache.TryGetValue(cell.Data.Path, out var cached) ? cached : cell.Item.Thumbnail;
        if (Picture.Source == null) PictureMessage.Text = "Opening...";

        InfoTitle.Text = cell.Title;
        InfoDescription.Text = InfoKeywords.Text = "";
        InfoPeople.Text = cell.Data.People.Length > 0 ? cell.Data.People : "None named";
        InfoTaken.Text = cell.TakenText.Length > 0 ? cell.TakenText : "Unknown";
        InfoLocation.Text = "";
        InfoMapLine.Visibility = Visibility.Collapsed;
        InfoFile.Text = cell.Data.Path;
        _record = null;

        _ = LoadInfoAsync(cell, ct);
        if (cached == null)
        {
            var (bmp, problem) = await LoadAsync(cell, ct);
            if (ct.IsCancellationRequested) return;
            if (bmp != null) { Picture.Source = bmp; PictureMessage.Text = ""; }
            else if (Picture.Source == null || problem != null) PictureMessage.Text = problem ?? "Can't show this picture.";
        }
        // Get the next one ready so the arrow key feels instant.
        if (_index + 1 < _cells.Count && !_cache.ContainsKey(_cells[_index + 1].Data.Path))
            _ = LoadAsync(_cells[_index + 1], ct);
    }

    async Task LoadInfoAsync(BrowseCell cell, CancellationToken ct)
    {
        try
        {
            var r = await Task.Run(() => _db.Get(cell.Data.Path), ct);
            if (ct.IsCancellationRequested || r == null) return;
            _record = r;
            InfoTitle.Text = r.Title.Length > 0 ? r.Title : r.FileName;
            InfoDescription.Text = r.Description;
            InfoKeywords.Text = r.Keywords;
            InfoTaken.Text = PhotoInfoText.Taken(r);
            InfoLocation.Text = PhotoInfoText.Location(r);
            InfoMapLine.Visibility = r.Latitude != null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Error("Viewer could not read details", ex); }
    }

    async Task<(BitmapSource? Bitmap, string? Problem)> LoadAsync(BrowseCell cell, CancellationToken ct)
    {
        try
        {
            string? problem = null;
            var jpeg = await Task.Run(() =>
            {
                var file = PathFinder.Locate(cell.Data.Path);
                if (file == null) { problem = "The file isn't at this location anymore:\n" + cell.Data.Path; return null; }
                return ImageLoader.LoadUprightAsync(file, _maxEdge, _exif, ct, preferSmallPreview: cell.Item.IsVideo).GetAwaiter().GetResult().Jpeg;
            }, ct);
            var bmp = ThumbnailCache.ToBitmap(jpeg);
            if (bmp != null) Remember(cell.Data.Path, bmp);
            return (bmp, problem);
        }
        catch (OperationCanceledException) { return (null, null); }
        catch (Exception ex)
        {
            Log.Error("Viewer could not open " + cell.Data.Path, ex);
            return (null, "Can't open this picture: " + ex.Message);
        }
    }

    void Remember(string path, BitmapSource bmp)
    {
        if (_cache.ContainsKey(path)) return;
        _cache[path] = bmp;
        _cacheOrder.Enqueue(path);
        while (_cacheOrder.Count > 6) _cache.Remove(_cacheOrder.Dequeue());
    }

    void Picture_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Close();
    }

    void Prev_Click(object sender, RoutedEventArgs e) { StopSlideshow(); Move(-1); Focus(); }
    void Next_Click(object sender, RoutedEventArgs e) { StopSlideshow(); Move(+1); Focus(); }
    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Map_Click(object sender, RoutedEventArgs e) => PhotoInfoText.OpenMap(_record);

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentCell is not { } cell) return;
        StopSlideshow();
        var file = PathFinder.Locate(cell.Data.Path);
        if (file == null) { PictureMessage.Text = "The file isn't at this location anymore:\n" + cell.Data.Path; return; }
        PhotoInfoText.TryStart(new ProcessStartInfo(file) { UseShellExecute = true }, this);
    }
}
