namespace SimplePhoto.Services;

/// <summary>
/// When and where a photo or video was taken, as recorded inside the file by the camera or phone.
/// TakenAt is local time "yyyy-MM-ddTHH:mm:ss" ("" if unknown). TakenSource: "camera" (from inside the file)
/// or "file" (only the file's own date was available). Latitude/Longitude in degrees (south/west negative).
/// </summary>
public sealed record CaptureInfo(string TakenAt, string TakenSource, double? Latitude, double? Longitude, double? Altitude);

