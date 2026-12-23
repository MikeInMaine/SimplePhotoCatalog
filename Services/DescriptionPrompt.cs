using System.Text.Json;

namespace SimplePhoto.Services;

public sealed record PhotoDescription(string Title, string Description, IReadOnlyList<string> Keywords);

/// <summary>Thrown for problems that will affect every photo (bad API key, no credit, AI not running), so the run should stop.</summary>
public sealed class FatalRunException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Anything that can describe a photo: Claude (paid) or a local model via Ollama (free).</summary>
public interface IPhotoDescriber
{
    /// <param name="videoNote">For videos: explains that the picture is a grid of frames from a video.</param>
    Task<PhotoDescription> DescribeAsync(byte[] jpegBytes, string folderHint, string fileName, DateTime? takenDate, CancellationToken ct,
        string? videoNote = null);
}

/// <summary>The instructions and answer format shared by every AI provider.</summary>
public static class DescriptionPrompt
{
    public const string System = """
        You write searchable metadata for a family's personal photo library. The goal is that
        someone can later type a few words (for example "dog on the beach" or "birthday cake")
        and find this photo.

        Return JSON with:
        - title: a short, plain title of 3 to 8 words, no ending period.
        - description: 1 to 3 sentences describing what is actually visible: the main subjects,
          what they are doing, the setting, notable objects, season or weather, time of day,
          and any clearly readable text or signs.
        - keywords: 8 to 20 lowercase search terms. Include the main subjects, activity, setting,
          objects, and useful everyday synonyms (for example "dog", "puppy", "pet").

        Rules:
        - Describe only what you can actually see in the image. Look carefully: for example, tell a
          real dog from a stuffed toy, a real person from a statue or a poster.
        - Describe people by what is visible (for example "two children", "older man in a red jacket").
          Never guess anyone's name, identity, age in years, ethnicity, or health.
        - The folder name and date are background context only. Never let them decide what an
          object, animal, or person in the photo is. You may mention a place or event from the
          folder name (for example "2019/07 Maine trip") only if it clearly names one and does not
          contradict what you see.
        - If the image is blurry, dark, or a screenshot or document, say so plainly.
        - Screenshots: if the image shows a computer or phone screen, an app window, a web page or a
          document, the title must start with "Screenshot of" and the description must say what app or
          page it shows. Include the keyword "screenshot". Titles, captions or descriptions written
          inside such an image are not the subject of the image: never copy them as if they described
          a real scene.
        """;

    // The file name is deliberately NOT sent: names like "teddybear.jpg" misled the AI about what
    // is in the picture. Parameter kept so callers don't change.
    public static string UserText(string folderHint, string fileName, DateTime? takenDate, string? videoNote = null) =>
        $"Folder: {(string.IsNullOrEmpty(folderHint) ? "(top level)" : folderHint)}\n" +
        (takenDate is { } d ? $"File date: {d:MMMM d, yyyy}\n" : "") +
        (videoNote != null ? videoNote : "Describe this photo.");

    public static Dictionary<string, JsonElement> Schema() => new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            title = new { type = "string" },
            description = new { type = "string" },
            keywords = new { type = "array", items = new { type = "string" } },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "title", "description", "keywords" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    public static PhotoDescription Parse(string json)
    {
        json = json.Trim();
        // Small local models sometimes wrap the JSON in ``` fences or add a sentence; take the {...} part.
        int a = json.IndexOf('{'), b = json.LastIndexOf('}');
        if (a < 0 || b <= a) throw new InvalidOperationException("The AI did not return a usable description.");
        json = json[a..(b + 1)];

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string title = Clean(Str(root, "title"));
            string description = Clean(Str(root, "description"));
            var keywords = new List<string>();
            if (root.TryGetProperty("keywords", out var kw))
            {
                if (kw.ValueKind == JsonValueKind.Array)
                    keywords.AddRange(kw.EnumerateArray().Select(k => k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : k.ToString()));
                else if (kw.ValueKind == JsonValueKind.String)
                    keywords.AddRange((kw.GetString() ?? "").Split(','));
            }
            var cleaned = keywords
                .Select(k => Clean(k.Replace(',', ' ')).ToLowerInvariant())
                .Where(k => k.Length is > 0 and <= 64)
                .Distinct()
                .Take(25)
                .ToList();
            if (description.Length == 0) throw new InvalidOperationException("The AI returned an empty description.");
            if (title.Length == 0) title = description.Split('.')[0];
            return new PhotoDescription(title, description, cleaned);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("The AI did not return a usable description.", ex);
        }
    }

    static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>Single line, no control characters (metadata fields and ExifTool argument files are line based).</summary>
    static string Clean(string? s) =>
        string.Join(' ', new string((s ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
