using System.IO;
using System.Linq;
using FaceAiSharp;
using FaceAiSharp.Extensions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace SimplePhoto.Services;

/// <summary>
/// Finds faces and turns each one into a "face print" (a list of 512 numbers) that can be compared
/// with others. Runs entirely on this PC: YuNet finds the faces, FaceAiSharp (ArcFace) makes the face prints. Nothing is uploaded.
/// </summary>
public static class FaceService
{
    public const float SamePersonThreshold = FaceMath.SamePersonThreshold;

    const float MinConfidence = 0.7f; // tuned for YuNet: lower finds a few more faces but many more false alarms
    const int MinFacePixels = 36; // ignore tiny background faces

    static readonly Lazy<YuNetFaceDetector> Detector = new(() => new YuNetFaceDetector(YuNetFaceDetector.DefaultModelPath));
    static readonly Lazy<IFaceEmbeddingsGenerator> Embedder = new(() => new ArcFaceEmbeddingsGenerator(
        new ArcFaceEmbeddingsGeneratorOptions { ModelPath = Path.Combine(AppContext.BaseDirectory, "onnx", "arcfaceresnet100-11-int8.onnx") }));
    static readonly object Gate = new();

    /// <summary>Detects faces in an image (JPEG bytes, already upright) and computes a face print for each.</summary>
    public static List<DetectedFace> Detect(byte[] jpeg)
    {
        using var img = Image.Load<Rgb24>(jpeg);
        var result = new List<DetectedFace>();
        lock (Gate) // keeps memory use predictable; detection is fast anyway
        {
            var faces = Detector.Value.Detect(img, MinConfidence);
            foreach (var f in faces)
            {
                if (f.Box.Width < MinFacePixels || f.Box.Height < MinFacePixels) continue;

                using var aligned = img.Clone();
                Embedder.Value.AlignFaceUsingLandmarks(aligned, f.Landmarks);
                var embedding = Embedder.Value.GenerateEmbedding(aligned);

                var box = RectangleF.Intersect(f.Box, new RectangleF(0, 0, img.Width, img.Height));
                result.Add(new DetectedFace(
                    box.X / img.Width, box.Y / img.Height, box.Width / img.Width, box.Height / img.Height,
                    embedding, f.Confidence));
            }
        }
        return result;
    }

    public static float Similarity(float[] a, float[] b) => FaceMath.Similarity(a, b);

    /// <summary>
    /// For videos (a grid of frames): the same person shows up in several frames, so keep only the clearest
    /// view of each person.
    /// </summary>
    public static List<DetectedFace> DetectDistinct(byte[] jpeg)
    {
        var kept = new List<DetectedFace>();
        foreach (var f in Detect(jpeg).OrderByDescending(f => f.Confidence * f.W * f.H))
            if (!kept.Any(k => Similarity(k.Embedding, f.Embedding) > 0.55f)) kept.Add(f);
        return kept;
    }

    /// <summary>Cuts a square-ish face picture (with a little margin) out of the image, as JPEG bytes.</summary>
    public static byte[] Crop(byte[] jpeg, float x, float y, float w, float h, int size = 160)
    {
        using var img = Image.Load<Rgb24>(jpeg);
        float cx = (x + w / 2) * img.Width, cy = (y + h / 2) * img.Height;
        float side = Math.Max(w * img.Width, h * img.Height) * 1.5f;
        var rect = new Rectangle((int)(cx - side / 2), (int)(cy - side / 2), (int)side, (int)side);
        rect.Intersect(new Rectangle(0, 0, img.Width, img.Height));
        if (rect.Width < 2 || rect.Height < 2) rect = new Rectangle(0, 0, img.Width, img.Height);
        img.Mutate(m => m.Crop(rect).Resize(new ResizeOptions { Size = new Size(size, size), Mode = ResizeMode.Max }));
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms);
        return ms.ToArray();
    }

    public static byte[] ToBytes(float[] embedding) => FaceMath.ToBytes(embedding);

    public static float[] FromBytes(byte[] bytes) => FaceMath.FromBytes(bytes);
}
