using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Navigation;
using Anthropic;
using Microsoft.Win32;
using SimplePhoto.Services;

namespace SimplePhoto;

public partial class SettingsWindow : Window
{
    readonly AppSettings _settings;

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        WindowFit.Apply(this);
        _settings = settings;

        KeyStatus.Text = settings.GetApiKey().Length > 0
            ? "A key is saved. Leave this box empty to keep it, or paste a new key to replace it."
            : "No key saved yet.";
        ModelCombo.ItemsSource = AppSettings.Models.Select(m => new { m.Id, m.Label }).ToList();
        ModelCombo.SelectedValue = settings.Model;
        ParallelCombo.ItemsSource = Enumerable.Range(1, 8).ToList();
        ParallelCombo.SelectedItem = settings.ParallelPhotos;
        ExifBox.Text = settings.ExifToolPath;
        FacesCheck.IsChecked = settings.RecognizeFaces;
        AskBeforeRunCheck.IsChecked = settings.AskBeforeRun;
        DataFolderText.Text = AppSettings.DataFolder;

        OllamaModelCombo.ItemsSource = SuggestedOllamaModels.ToList();
        OllamaModelCombo.Text = settings.OllamaModel;
        var remote = OllamaDescriber.RemoteHost(settings.OllamaUrl);
        RemoteHostBox.Text = remote;
        if (remote.Length > 0) OllamaRemoteRadio.IsChecked = true; else OllamaHereRadio.IsChecked = true;
        if (settings.UseOllama) OllamaRadio.IsChecked = true; else ClaudeRadio.IsChecked = true;
        ServerBox.Text = settings.LibraryServer;
        ServerKeyBox.Text = settings.GetServerKey();
        if (settings.UseServer) LibraryServerRadio.IsChecked = true; else LibraryLocalRadio.IsChecked = true;
        Loaded += async (_, _) => { if (settings.UseOllama) await RefreshOllamaStatusAsync(quiet: true); };
    }

    // Vision models that work well for photo descriptions (see README). The user can also type any other name.
    static readonly string[] SuggestedOllamaModels = ["gemma4", "gemma4:e2b", "qwen3.5:4b", "qwen3-vl:8b"];

    /// <summary>The Ollama address chosen in this window (not saved yet).</summary>
    string OllamaUrlText => OllamaRemoteRadio.IsChecked == true && RemoteHostBox.Text.Trim().Length > 0
        ? OllamaDescriber.NormalizeUrl(RemoteHostBox.Text.Trim())
        : OllamaDescriber.DefaultUrl;

    void OllamaWhere_Changed(object sender, RoutedEventArgs e)
    {
        if (RemotePanel == null || LocalSetupText == null) return; // during InitializeComponent
        bool remote = OllamaRemoteRadio.IsChecked == true;
        RemotePanel.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        LocalSetupText.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
    }

    string OllamaModelText => string.IsNullOrWhiteSpace(OllamaModelCombo.Text) ? OllamaDescriber.DefaultModel : OllamaModelCombo.Text.Trim();

    void Library_Changed(object sender, RoutedEventArgs e)
    {
        if (ServerPanel == null) return; // during InitializeComponent
        bool server = LibraryServerRadio.IsChecked == true;
        ServerPanel.IsEnabled = server;
        ServerPanel.Opacity = server ? 1 : 0.5;
    }

    async void CheckServer_Click(object sender, RoutedEventArgs e)
    {
        var address = ServerBox.Text.Trim();
        var key = ServerKeyBox.Text.Trim();
        if (address.Length == 0 || key.Length == 0) { ServerStatus.Text = "Type the server PC's name and the access key first."; return; }
        ServerStatus.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        ServerStatus.Text = "Checking...";
        try
        {
            var info = await Task.Run(() => new RemotePhotoStore(address, key, TimeSpan.FromSeconds(8)).GetInfo());
            var mine = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            bool sameVersion = Version.TryParse(info.Version, out var theirs) && theirs.Major == mine?.Major && theirs.Minor == mine?.Minor;
            ServerStatus.Text = $"✓ Connected to SimplePhotoCatalog Server on {info.Machine} ({info.Photos:N0} photos in the shared library)." +
                                (sameVersion ? "" : $"\nNote: the server is version {info.Version}; this app is {mine?.ToString(3)}. Please use the same version on both.");
            ServerStatus.Foreground = sameVersion ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.DarkOrange;
        }
        catch (Exception ex)
        {
            ServerStatus.Text = "✗ " + ex.Message +
                (ex is ServerUnavailableException ? " Also check that SimplePhotoCatalog Server is running there and the name is right (you can also try its address, like 192.168.1.20)." : "");
            ServerStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
    }

    void Provider_Changed(object sender, RoutedEventArgs e)
    {
        if (OllamaPanel == null || ClaudePanel == null) return; // during InitializeComponent
        bool ollama = OllamaRadio.IsChecked == true;
        OllamaPanel.IsEnabled = ollama;
        OllamaPanel.Opacity = ollama ? 1 : 0.5;
        ClaudePanel.IsEnabled = !ollama;
        ClaudePanel.Opacity = ollama ? 0.5 : 1;
    }

    async void CheckOllama_Click(object sender, RoutedEventArgs e) => await RefreshOllamaStatusAsync(quiet: false);

    async Task RefreshOllamaStatusAsync(bool quiet)
    {
        OllamaStatus.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        OllamaStatus.Text = "Checking...";
        try
        {
            var installed = await OllamaDescriber.ListInstalledModelsAsync(OllamaUrlText);
            var model = OllamaModelText;
            if (OllamaDescriber.IsInstalled(installed, model))
            {
                OllamaStatus.Text = $"✓ Ollama is running and \"{model}\" is ready.";
                OllamaStatus.Foreground = System.Windows.Media.Brushes.Green;
            }
            else
            {
                OllamaStatus.Text = $"Ollama is running, but \"{model}\" isn't downloaded yet. Click \"Download model\"." +
                                    (installed.Count > 0 ? $"  (Installed: {string.Join(", ", installed)})" : "");
                if (!quiet) OllamaStatus.Foreground = System.Windows.Media.Brushes.DarkOrange;
            }
        }
        catch (Exception)
        {
            OllamaStatus.Text = NotReachableText();
            if (!quiet) OllamaStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
    }

    string NotReachableText()
    {
        var host = OllamaDescriber.RemoteHost(OllamaUrlText);
        return host.Length > 0
            ? $"✗ Can't reach Ollama on {host}. Check that the PC is on, Ollama is running there, \"Expose Ollama to the network\" is on in its Settings, " +
              "and the name is right (you can also try its address, like 192.168.1.20). Then click Check again."
            : "✗ Ollama isn't running or isn't installed. Install it from ollama.com/download/windows, " +
              "or start \"Ollama\" from the Start menu, then click Check again.";
    }

    async void PullModel_Click(object sender, RoutedEventArgs e)
    {
        var model = OllamaModelText;
        PullButton.IsEnabled = false;
        OllamaStatus.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        OllamaStatus.Text = $"Starting download of {model}...";
        try
        {
            var progress = new Progress<string>(t => OllamaStatus.Text = t);
            await OllamaDescriber.PullAsync(OllamaUrlText, model, progress, CancellationToken.None);
            await RefreshOllamaStatusAsync(quiet: false);
        }
        catch (System.Net.Http.HttpRequestException)
        {
            OllamaStatus.Text = NotReachableText();
            OllamaStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
        catch (Exception ex)
        {
            OllamaStatus.Text = "✗ Download failed: " + ex.Message;
            OllamaStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
        finally
        {
            PullButton.IsEnabled = true;
        }
    }

    string CurrentKey() => KeyBox.Password.Trim().Length > 0 ? KeyBox.Password.Trim() : _settings.GetApiKey();

    async void TestKey_Click(object sender, RoutedEventArgs e)
    {
        var key = CurrentKey();
        if (key.Length == 0) { KeyStatus.Text = "Paste a key first."; return; }
        TestButton.IsEnabled = false;
        KeyStatus.Text = "Checking...";
        try
        {
            // Looking up the model is free and confirms both the key and the model.
            var client = new AnthropicClient { ApiKey = key, MaxRetries = 1, Timeout = TimeSpan.FromSeconds(30) };
            var model = (string)(ModelCombo.SelectedValue ?? _settings.Model);
            await client.Models.Retrieve(model);
            KeyStatus.Text = "✓ The key works.";
            KeyStatus.Foreground = System.Windows.Media.Brushes.Green;
        }
        catch (Anthropic.Exceptions.AnthropicUnauthorizedException)
        {
            KeyStatus.Text = "✗ This key was not accepted. Check that you copied all of it.";
            KeyStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
        catch (Exception ex)
        {
            KeyStatus.Text = "✗ Could not check the key: " + ex.Message;
            KeyStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    void BrowseExif_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "ExifTool|exiftool*.exe|All programs|*.exe", Title = "Find exiftool.exe" };
        if (dlg.ShowDialog(this) == true) ExifBox.Text = dlg.FileName;
    }

    async void CheckExif_Click(object sender, RoutedEventArgs e)
    {
        var path = string.IsNullOrWhiteSpace(ExifBox.Text)
            ? Path.Combine(AppContext.BaseDirectory, "tools", "exiftool", "exiftool.exe")
            : ExifBox.Text.Trim().Trim('"');
        var et = new ExifTool(path);
        if (!et.Exists) { ExifStatus.Text = "✗ Not found: " + path; return; }
        ExifStatus.Text = "Checking...";
        try
        {
            var v = await et.GetVersionAsync();
            ExifStatus.Text = v.Length > 0 ? $"✓ ExifTool {v} is working." : "✗ ExifTool did not respond.";
        }
        catch (Exception ex)
        {
            ExifStatus.Text = "✗ " + ex.Message;
        }
    }

    async void RescanFaces_Click(object sender, RoutedEventArgs e)
    {
        if (Owner is not MainWindow main) return;
        if (main.IsRunning)
        {
            MessageBox.Show(this, "Please stop the current run first.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (FacesCheck.IsChecked != true)
        {
            MessageBox.Show(this, "Face recognition is switched off. Turn on \"Recognize people's faces\" first.", "SimplePhotoCatalog",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        bool shared = main.Database is RemotePhotoStore;
        var answer = MessageBox.Show(this,
            "SimplePhotoCatalog will check your photos again and add faces it missed before.\n\n" +
            "• The faces you have now, their names and your descriptions all stay.\n" +
            "• It's free: only faces are checked, nothing is described again.\n" +
            "• A backup copy of the library is saved first.\n" +
            (shared ? "• This is the shared library, so it applies to every computer that uses it.\n" : "") +
            "\nThe checking itself happens the next time you press Start, for the folder you choose there. You can stop and continue later.\n\nGo ahead?",
            "Look for missed faces", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            IsEnabled = false;
            var backup = await Task.Run(() => main.Database.RequestFaceRescan());
            if (shared) backup += " (on the server PC)";
            Log.Info("Face rescan requested by user. Backup: " + backup);
            MessageBox.Show(this, "Ready. Close Settings, then press Start in the main window to check your photos for missed faces.\n\n" +
                $"The backup copy is here:\n{backup}", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error("Face rescan request failed", ex);
            MessageBox.Show(this, shared && ex is InvalidOperationException && ex.Message.Contains("Unknown request")
                    ? "SimplePhotoCatalog Server on the storage PC is an older version. Install SimplePhotoCatalog Server 0.11.0 there first, then try again.\n\nNothing was changed."
                    : "Couldn't prepare the face check: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsEnabled = true; }
    }

    async void ClearDatabase_Click(object sender, RoutedEventArgs e)
    {
        if (Owner is not MainWindow main) return;
        if (main.IsRunning)
        {
            MessageBox.Show(this, "Please stop the current run first.", "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var answer = MessageBox.Show(this,
            "This removes EVERYTHING SimplePhotoCatalog has saved: all descriptions, faces, people's names and thumbnails.\n\n" +
            "Your photo files are NOT deleted or changed. (Descriptions already written into photo files stay in those files.)\n\n" +
            "A backup copy of the database is saved first, just in case." +
            (main.Database is RemotePhotoStore ? "\n\nThis is the SHARED library on SimplePhotoCatalog Server: it is cleared for every computer that uses it." : "") +
            "\n\nClear all data?",
            "Clear all data", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        try
        {
            IsEnabled = false;
            var backup = await Task.Run(() =>
            {
                var b = main.Database.ClearAllWithBackup();
                ThumbnailCache.Remove(null);
                return b;
            });
            if (main.Database is RemotePhotoStore) backup += " (on the server PC)";
            Log.Info("Database cleared by user. Backup: " + backup);
            await main.AfterDatabaseClearedAsync();
            MessageBox.Show(this, $"Done. SimplePhotoCatalog's list is now empty.\n\nThe backup copy is here:\n{backup}", "SimplePhotoCatalog",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Log.Error("Clearing the database failed", ex);
            MessageBox.Show(this, "Couldn't clear the data: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsEnabled = true; }
    }

    void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppSettings.DataFolder);
        Process.Start(new ProcessStartInfo(AppSettings.DataFolder) { UseShellExecute = true });
    }

    void Link_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        if (KeyBox.Password.Trim().Length > 0) _settings.SetApiKey(KeyBox.Password);
        if (ModelCombo.SelectedValue is string m) _settings.Model = m;
        _settings.Provider = OllamaRadio.IsChecked == true ? "Ollama" : "Claude";
        _settings.RecognizeFaces = FacesCheck.IsChecked == true;
        _settings.AskBeforeRun = AskBeforeRunCheck.IsChecked == true;
        _settings.OllamaModel = OllamaModelText;
        if (OllamaRemoteRadio.IsChecked == true && RemoteHostBox.Text.Trim().Length == 0)
        {
            MessageBox.Show(this, "Please type the name or address of the other PC, or choose \"On this PC\".", "SimplePhotoCatalog",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _settings.OllamaUrl = OllamaUrlText;
        if (LibraryServerRadio.IsChecked == true)
        {
            if (ServerBox.Text.Trim().Length == 0 || ServerKeyBox.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "Please type the SimplePhotoCatalog Server PC's name and access key, or choose \"On this PC\".", "SimplePhotoCatalog",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _settings.LibraryServer = ServerBox.Text.Trim();
            _settings.SetServerKey(ServerKeyBox.Text);
        }
        else
        {
            _settings.LibraryServer = "";
        }
        if (ParallelCombo.SelectedItem is int n) _settings.ParallelPhotos = n;
        _settings.ExifToolPath = ExifBox.Text.Trim().Trim('"');
        try
        {
            _settings.Save();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings", ex);
            MessageBox.Show(this, "Could not save settings: " + ex.Message, "SimplePhotoCatalog", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
