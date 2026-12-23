using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace SimplePhoto.Services;

/// <summary>A face YuNet found, in pixels of the picture it was given. Landmarks: eye, eye, nose, mouth corner, mouth corner
/// (left to right as seen in the picture), the order FaceAiSharp needs to straighten a face.</summary>
public sealed record FoundFace(RectangleF Box, PointF[] Landmarks, float Confidence);

/// <summary>
/// Finds faces with the YuNet model (models/yunet_n_dynamic.onnx, BSD license). Runs on this PC's processor.
/// </summary>
public sealed class YuNetFaceDetector : IDisposable
{
    /// <summary>Pictures are shrunk to this size first: faster, and YuNet misses very large faces otherwise.</summary>
    const int MaxEdge = 640;
    const float OverlapLimit = 0.4f;
    static readonly int[] Strides = [8, 16, 32];

    readonly InferenceSession _session;

    public YuNetFaceDetector(string modelPath) => _session = new InferenceSession(modelPath);

    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "models", "yunet_n_dynamic.onnx");

    public List<FoundFace> Detect(Image<Rgb24> image, float minConfidence)
    {
        float scale = Math.Min(1f, (float)MaxEdge / Math.Max(image.Width, image.Height));
        int w = Math.Max(1, (int)Math.Round(image.Width * scale)), h = Math.Max(1, (int)Math.Round(image.Height * scale));
        // The model needs sizes that divide by 32; the extra edge stays black.
        int pw = (w + 31) / 32 * 32, ph = (h + 31) / 32 * 32;
        var input = new DenseTensor<float>([1, 3, ph, pw]);
        using (var small = image.Clone(x => x.Resize(w, h)))
        {
            small.ProcessPixelRows(rows =>
            {
                var data = input.Buffer.Span;
                int plane = pw * ph;
                for (int y = 0; y < h; y++)
                {
                    var row = rows.GetRowSpan(y);
                    int at = y * pw;
                    for (int x = 0; x < w; x++, at++)
                    {
                        data[at] = row[x].B; // the model expects blue, green, red
                        data[plane + at] = row[x].G;
                        data[2 * plane + at] = row[x].R;
                    }
                }
            });
        }

        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_session.InputNames[0], input)]);
        var outputs = results.ToDictionary(r => r.Name, r => ((DenseTensor<float>)r.AsTensor<float>()).Buffer);
        float sx = (float)image.Width / w, sy = (float)image.Height / h;
        var candidates = new List<FoundFace>();
        foreach (int stride in Strides)
        {
            var cls = outputs[$"cls_{stride}"].Span;
            var obj = outputs[$"obj_{stride}"].Span;
            var box = outputs[$"bbox_{stride}"].Span;
            var kps = outputs[$"kps_{stride}"].Span;
            int cols = pw / stride;
            for (int i = 0; i < cls.Length; i++)
            {
                float score = MathF.Sqrt(Math.Clamp(cls[i], 0, 1) * Math.Clamp(obj[i], 0, 1));
                if (score < minConfidence) continue;
                int col = i % cols, row = i / cols;
                float cx = (col + box[i * 4]) * stride, cy = (row + box[i * 4 + 1]) * stride;
                float bw = MathF.Exp(box[i * 4 + 2]) * stride, bh = MathF.Exp(box[i * 4 + 3]) * stride;
                var marks = new PointF[5];
                for (int k = 0; k < 5; k++)
                    marks[k] = new PointF((kps[i * 10 + k * 2] + col) * stride * sx, (kps[i * 10 + k * 2 + 1] + row) * stride * sy);
                candidates.Add(new FoundFace(new RectangleF((cx - bw / 2) * sx, (cy - bh / 2) * sy, bw * sx, bh * sy), marks, score));
            }
        }

        // The model reports each face several times: keep the most certain one of each.
        var kept = new List<FoundFace>();
        foreach (var c in candidates.OrderByDescending(c => c.Confidence))
            if (!kept.Any(k => FaceMath.Overlap(k.Box.X, k.Box.Y, k.Box.Width, k.Box.Height, c.Box.X, c.Box.Y, c.Box.Width, c.Box.Height) > OverlapLimit))
                kept.Add(c);
        return kept;
    }

    public void Dispose() => _session.Dispose();
}
