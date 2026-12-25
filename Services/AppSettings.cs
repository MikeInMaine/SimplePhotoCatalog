using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimplePhoto.Services;

/// <summary>
/// User settings, saved to %LOCALAPPDATA%\SimplePhoto\settings.json.
/// The API key is encrypted with Windows DPAPI so only this Windows user can read it.
/// </summary>
public sealed class AppSettings
{
    public static string DataFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimplePhoto");

    static string SettingsPath => Path.Combine(DataFolder, "settings.json");

    public string RootFolder { get; set; } = "";
    /// <summary>When several folders were picked together: their full paths (RootFolder is then the folder that holds them).</summary>
    public List<string> SelectedFolders { get; set; } = new();
    /// <summary>"Claude" (paid API) or "Ollama" (free, runs on this PC).</summary>
    public string Provider { get; set; } = "Claude";
    public string OllamaUrl { get; set; } = OllamaDescriber.DefaultUrl;
    public string OllamaModel { get; set; } = OllamaDescriber.DefaultModel;

    public bool UseOllama => string.Equals(Provider, "Ollama", StringComparison.OrdinalIgnoreCase);

    /// <summary>Name shown to the user and stored with each description.</summary>
    public string ModelDisplayName => UseOllama
        ? $"free local AI ({OllamaModel})"
        : (Models.FirstOrDefault(m => m.Id == Model).Label?.Split(" (")[0] ?? Model);

    public string ModelIdForRecord => UseOllama ? $"ollama:{OllamaModel}" : Model;
    public string Model { get; set; } = "claude-opus-5-5";
    public bool PreviewOnly { get; set; } = true;
    public bool BackupConfirmed { get; set; }
    /// <summary>After Start has checked the folder, show a summary and wait for an OK. Off: carry on without asking.</summary>
    public bool AskBeforeRun { get; set; }
    /// <summary>Find faces and recognize people the user has named (runs on this PC, free).</summary>
    public bool RecognizeFaces { get; set; } = true;
    /// <summary>Last window size (0 = not saved yet).</summary>
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    /// <summary>Optional override; empty means use the ExifTool bundled with the app.</summary>
    public string ExifToolPath { get; set; } = "";
    public int ParallelPhotos { get; set; } = 3;
    public string EncryptedApiKey { get; set; } = "";
    /// <summary>Address of a SimplePhotoCatalog Server holding a shared library. Empty = the library is on this PC (the default).</summary>
    public string LibraryServer { get; set; } = "";
    public string EncryptedServerKey { get; set; } = "";
    public bool UseServer => LibraryServer.Trim().Length > 0;

    public string GetServerKey() => Unprotect(EncryptedServerKey);
    public void SetServerKey(string key) => EncryptedServerKey = Protect(key.Trim());

    static string Protect(string s) => s.Length == 0 ? ""
        : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));

    static string Unprotect(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    public static readonly (string Id, string Label)[] Models =
    [
        ("claude-opus-5-5", "Claude Opus 5.5 (best descriptions, default)"),
        ("claude-sonnet-5-5", "Claude Sonnet 5.5 (good, about half the cost of Opus)"),
        ("claude-haiku-5-5", "Claude Haiku 5.5 (fastest and much cheaper, simpler descriptions)"),
    ];

    public string GetApiKey()
    {
        if (string.IsNullOrEmpty(EncryptedApiKey)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(EncryptedApiKey), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }

    public void SetApiKey(string key)
    {
        key = key.Trim();
        EncryptedApiKey = key.Length == 0
            ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
    }

    public string ResolveExifToolPath()
    {
        if (!string.IsNullOrWhiteSpace(ExifToolPath)) return ExifToolPath.Trim().Trim('"');
        return Path.Combine(AppContext.BaseDirectory, "tools", "exiftool", "exiftool.exe");
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (s != null)
                {
                    if (!Models.Any(m => m.Id == s.Model)) s.Model = Models[0].Id;
                    s.ParallelPhotos = Math.Clamp(s.ParallelPhotos, 1, 8);
                    if (string.IsNullOrWhiteSpace(s.OllamaModel)) s.OllamaModel = OllamaDescriber.DefaultModel;
                    if (string.IsNullOrWhiteSpace(s.OllamaUrl)) s.OllamaUrl = OllamaDescriber.DefaultUrl;
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Could not read settings, using defaults", ex);
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(DataFolder);
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, SettingsPath, overwrite: true);
    }
}
