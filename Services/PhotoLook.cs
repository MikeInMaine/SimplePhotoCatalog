namespace SimplePhoto.Services;

/// <summary>What a photo looks like, in numbers: used to find similar photos and to say how they differ.</summary>
public sealed record PhotoLook(long PhotoId, ulong Hash, int Width, int Height, long FileSize,
    double Brightness, double Colorfulness, double Sharpness, string FileStamp)
{
    public long Pixels => (long)Width * Height;
}
