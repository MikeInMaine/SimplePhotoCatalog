using System.Numerics;

namespace SimplePhoto.Services;

/// <summary>A face found in a photo. Box is relative to the (upright) photo: 0..1 on both axes.</summary>
public sealed record DetectedFace(float X, float Y, float W, float H, float[] Embedding, float Confidence);

/// <summary>Comparing and storing face prints. Kept separate from FaceService so SimplePhotoCatalog Server can use it without the face models.</summary>
public static class FaceMath
{
    /// <summary>
    /// How similar two face prints must be to count as the same person (0..1).
    /// FaceAiSharp suggests 0.42; slightly higher means fewer wrong names, a few more missed ones.
    /// </summary>
    public const float SamePersonThreshold = 0.45f;

    /// <summary>Face prints are normalized, so the dot product is their similarity.</summary>
    public static float Similarity(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        float s = 0;
        int i = 0;
        // Several numbers at a time: a big library needs millions of comparisons.
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count * 2)
        {
            int step = Vector<float>.Count;
            Vector<float> s1 = Vector<float>.Zero, s2 = Vector<float>.Zero;
            for (; i <= n - step * 2; i += step * 2)
            {
                s1 += new Vector<float>(a, i) * new Vector<float>(b, i);
                s2 += new Vector<float>(a, i + step) * new Vector<float>(b, i + step);
            }
            s = Vector.Sum(s1 + s2);
        }
        for (; i < n; i++) s += a[i] * b[i];
        return s;
    }

    /// <summary>How much two boxes cover the same area: 0 = not at all, 1 = exactly the same.</summary>
    public static float Overlap(float ax, float ay, float aw, float ah, float bx, float by, float bw, float bh)
    {
        float shared = Shared(ax, ay, aw, ah, bx, by, bw, bh);
        float all = aw * ah + bw * bh - shared;
        return all <= 0 ? 0 : shared / all;
    }

    static float Shared(float ax, float ay, float aw, float ah, float bx, float by, float bw, float bh) =>
        Math.Max(0, Math.Min(ax + aw, bx + bw) - Math.Max(ax, bx)) * Math.Max(0, Math.Min(ay + ah, by + bh) - Math.Max(ay, by));

    /// <summary>
    /// True if two boxes in the same photo are around the same face. Different face finders draw the box
    /// a bit tighter or wider, so one box mostly inside another of similar size also counts.
    /// </summary>
    public static bool SameFace(float ax, float ay, float aw, float ah, float bx, float by, float bw, float bh)
    {
        if (Overlap(ax, ay, aw, ah, bx, by, bw, bh) > 0.3f) return true;
        float small = Math.Min(aw * ah, bw * bh), big = Math.Max(aw * ah, bw * bh);
        return small > 0 && big < small * 4 && Shared(ax, ay, aw, ah, bx, by, bw, bh) > small * 0.7f;
    }

    public static byte[] ToBytes(float[] embedding)
    {
        var bytes = new byte[embedding.Length * sizeof(float)];
        Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    public static float[] FromBytes(byte[] bytes)
    {
        var f = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, f, 0, f.Length * sizeof(float));
        return f;
    }
}
