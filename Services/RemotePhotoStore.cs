using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SimplePhoto.Services;

/// <summary>Thrown when SimplePhotoCatalog Server can't be reached (PC off, wrong address, network problem).</summary>
public sealed class ServerUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Thrown when SimplePhotoCatalog Server doesn't accept the access key.</summary>
public sealed class ServerKeyException(string message) : Exception(message);

/// <summary>
/// The shared photo library on a SimplePhotoCatalog Server (for example on the PC that stores the photos).
/// Every call is sent to the server, which keeps the one database; several computers can use it at the same time.
/// </summary>
public sealed class RemotePhotoStore : IPhotoStore
{
    /// <summary>For work that goes through every face in the library, which can take a slow storage PC a while.</summary>
    static readonly TimeSpan LongWait = TimeSpan.FromMinutes(5);

    readonly HttpClient _http;
    readonly TimeSpan _wait;
    public string BaseUrl { get; }
    public string Host { get; }

    public RemotePhotoStore(string address, string key, TimeSpan? timeout = null)
    {
        BaseUrl = NormalizeAddress(address);
        Host = new Uri(BaseUrl).Host;
        _wait = timeout ?? TimeSpan.FromSeconds(60);
        _http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // each request has its own limit, see Send
        _http.DefaultRequestHeaders.Add(RpcJson.KeyHeader, key.Trim());
    }

    /// <summary>"STORAGEPC" becomes "http://STORAGEPC:5180".</summary>
    public static string NormalizeAddress(string address)
    {
        var a = address.Trim().TrimEnd('/');
        if (!a.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !a.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            a = "http://" + a;
        if (Uri.TryCreate(a, UriKind.Absolute, out var u) && u.IsDefaultPort && !a.Contains(":" + u.Port))
            a = new UriBuilder(u) { Port = RpcJson.DefaultPort }.Uri.ToString().TrimEnd('/');
        return a;
    }

    /// <summary>Checks the server is there and the key is right.</summary>
    public ServerInfo GetInfo() => Send<ServerInfo>(new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/info"));

    T Call<T>(string method, params object?[] args) => CallWithin<T>(_wait, method, args);

    T CallWithin<T>(TimeSpan wait, string method, params object?[] args)
    {
        var json = JsonSerializer.Serialize(args, RpcJson.Options);
        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/api/call/{method}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        return Send<T>(req, wait);
    }

    void Call(string method, params object?[] args) => Call<JsonElement>(method, args);

    T Send<T>(HttpRequestMessage req, TimeSpan? wait = null)
    {
        using var limit = new CancellationTokenSource(wait ?? _wait);
        HttpResponseMessage resp;
        try
        {
            using (req) resp = _http.Send(req, limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new ServerUnavailableException(
                $"Can't reach SimplePhotoCatalog Server on {Host}. Check that that PC is turned on and connected to the network.", ex);
        }
        using (resp)
        {
            string body;
            using (var reader = new StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8)) body = reader.ReadToEnd();
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                throw new ServerKeyException("SimplePhotoCatalog Server didn't accept the access key. Check the key in Settings.");
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException("SimplePhotoCatalog Server: " + (body.Length > 0 ? body : resp.ReasonPhrase));
            return JsonSerializer.Deserialize<T>(body, RpcJson.Options)!;
        }
    }

    public Dictionary<string, PhotoDatabase.PhotoState> GetAllStates() =>
        new(Call<Dictionary<string, PhotoDatabase.PhotoState>>(nameof(GetAllStates)), StringComparer.OrdinalIgnoreCase);
    public PhotoRecord? Get(string path) => Call<PhotoRecord?>(nameof(Get), path);
    public void SaveDescription(string path, string folder, long size, DateTime modified, string title, string description,
        IEnumerable<string> keywords, string model) =>
        Call(nameof(SaveDescription), path, folder, size, modified, title, description, keywords.ToList(), model);
    public void MarkWritten(string path, string target, string writtenPeople) => Call(nameof(MarkWritten), path, target, writtenPeople);
    public void MarkError(string path, string folder, string error) => Call(nameof(MarkError), path, folder, error);
    public (int Total, int Written, int DescribedOnly, int Errors) GetCounts() =>
        Call<(int Total, int Written, int DescribedOnly, int Errors)>(nameof(GetCounts));
    public List<PhotoRecord> Search(string query, int limit = 500) => Call<List<PhotoRecord>>(nameof(Search), query, limit);
    public List<PhotoRecord> GetErrors(int limit = 500) => Call<List<PhotoRecord>>(nameof(GetErrors), limit);
    public List<(string Hash, PhotoRecord Photo)> GetDuplicates() => Call<List<(string Hash, PhotoRecord Photo)>>(nameof(GetDuplicates));
    public int CountWithoutFingerprint() => Call<int>(nameof(CountWithoutFingerprint));
    public Dictionary<long, PhotoLook> GetLooks() => Call<Dictionary<long, PhotoLook>>(nameof(GetLooks));
    public void SaveLook(PhotoLook l) => Call(nameof(SaveLook), l);
    public List<PhotoRecord> GetAllDescribed() => Call<List<PhotoRecord>>(nameof(GetAllDescribed));
    public List<PhotoDatabase.IdentityRow> GetIdentityRows() => Call<List<PhotoDatabase.IdentityRow>>(nameof(GetIdentityRows));
    public void SetIdentity(string path, string imageHash, string fileIdentifier) => Call(nameof(SetIdentity), path, imageHash, fileIdentifier);
    public void MovePhoto(long id, string newPath, string newFolder, bool needsRewrite) => Call(nameof(MovePhoto), id, newPath, newFolder, needsRewrite);
    public void CopyDescription(long sourceId, string newPath, string newFolder, string imageHash, string fileIdentifier) =>
        Call(nameof(CopyDescription), sourceId, newPath, newFolder, imageHash, fileIdentifier);
    public int DeletePhotos(IEnumerable<long> ids) => Call<int>(nameof(DeletePhotos), ids.ToList());
    public List<string> GetUids(IEnumerable<long> ids) => Call<List<string>>(nameof(GetUids), ids.ToList());
    public string ClearAllWithBackup() => Call<string>(nameof(ClearAllWithBackup));
    public void SaveFaces(string path, IReadOnlyList<DetectedFace> faces) => Call(nameof(SaveFaces), path, faces.ToList());
    public string RequestFaceRescan() => Call<string>(nameof(RequestFaceRescan));
    public List<PhotoDatabase.FaceRow> GetFaces(string path) => Call<List<PhotoDatabase.FaceRow>>(nameof(GetFaces), path);
    public void NameFace(long faceId, string name) => Call(nameof(NameFace), faceId, name);
    public void ClearFace(long faceId, bool ignore) => Call(nameof(ClearFace), faceId, ignore);
    public List<PhotoDatabase.PersonRow> GetPeople() => Call<List<PhotoDatabase.PersonRow>>(nameof(GetPeople));
    public void RenamePerson(long id, string newName) => Call(nameof(RenamePerson), id, newName);
    public void DeletePerson(long id) => Call(nameof(DeletePerson), id);
    public int MatchPeople(string? onlyPath = null) => 
        CallWithin<int>(onlyPath == null ? LongWait : _wait, nameof(MatchPeople), onlyPath);
    public List<PhotoDatabase.FaceGroup> GetFaceGroups(int facesPerGroup = 60, int maxGroups = 40) =>
        Call<List<PhotoDatabase.FaceGroup>>(nameof(GetFaceGroups), facesPerGroup, maxGroups);
    public List<PhotoDatabase.FaceGroup> GetUnnamedFaces(int facesPerGroup = 60) =>
        CallWithin<List<PhotoDatabase.FaceGroup>>(LongWait, nameof(GetUnnamedFaces), facesPerGroup);
    public void NameFaces(List<long> faceIds, string name, List<long> notThisPerson) => Call(nameof(NameFaces), faceIds, name, notThisPerson);
    public void IgnoreFaces(List<long> faceIds) => Call(nameof(IgnoreFaces), faceIds);
    public List<string> GetPathsWithoutCapture() => Call<List<string>>(nameof(GetPathsWithoutCapture));
    public void SaveCapture(List<PhotoDatabase.CaptureRow> rows) => Call(nameof(SaveCapture), rows);
    public BrowseResult Browse(BrowseQuery q) => Call<BrowseResult>(nameof(Browse), q);
    public BrowseFacets GetBrowseFacets() => Call<BrowseFacets>(nameof(GetBrowseFacets));
}
