namespace SimplePhoto.Services;

/// <summary>
/// Everything SimplePhotoCatalog saves about photos. Either the database on this PC (PhotoDatabase)
/// or a shared library on a SimplePhotoCatalog Server (RemotePhotoStore). Both behave the same.
/// </summary>
public interface IPhotoStore
{
    Dictionary<string, PhotoDatabase.PhotoState> GetAllStates();
    PhotoRecord? Get(string path);
    void SaveDescription(string path, string folder, long size, DateTime modified,
        string title, string description, IEnumerable<string> keywords, string model);
    void MarkWritten(string path, string target, string writtenPeople);
    void MarkError(string path, string folder, string error);
    (int Total, int Written, int DescribedOnly, int Errors) GetCounts();
    List<PhotoRecord> Search(string query, int limit = 500);
    List<PhotoRecord> GetErrors(int limit = 500);
    List<(string Hash, PhotoRecord Photo)> GetDuplicates();
    int CountWithoutFingerprint();
    Dictionary<long, PhotoLook> GetLooks();
    void SaveLook(PhotoLook l);
    List<PhotoRecord> GetAllDescribed();
    List<PhotoDatabase.IdentityRow> GetIdentityRows();
    void SetIdentity(string path, string imageHash, string fileIdentifier);
    void MovePhoto(long id, string newPath, string newFolder, bool needsRewrite);
    void CopyDescription(long sourceId, string newPath, string newFolder, string imageHash, string fileIdentifier);
    int DeletePhotos(IEnumerable<long> ids);
    List<string> GetUids(IEnumerable<long> ids);
    string ClearAllWithBackup();
    void SaveFaces(string path, IReadOnlyList<DetectedFace> faces);
    string RequestFaceRescan();
    List<PhotoDatabase.FaceRow> GetFaces(string path);
    void NameFace(long faceId, string name);
    void ClearFace(long faceId, bool ignore);
    List<PhotoDatabase.PersonRow> GetPeople();
    void RenamePerson(long id, string newName);
    void DeletePerson(long id);
    int MatchPeople(string? onlyPath = null);
    List<PhotoDatabase.FaceGroup> GetFaceGroups(int facesPerGroup = 60, int maxGroups = 40);
    List<PhotoDatabase.FaceGroup> GetUnnamedFaces(int facesPerGroup = 60);
    void NameFaces(List<long> faceIds, string name, List<long> notThisPerson);
    void IgnoreFaces(List<long> faceIds);
    List<string> GetPathsWithoutCapture();
    void SaveCapture(List<PhotoDatabase.CaptureRow> rows);
    BrowseResult Browse(BrowseQuery q);
    BrowseFacets GetBrowseFacets();
}
