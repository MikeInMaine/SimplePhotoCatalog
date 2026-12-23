using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SimplePhoto.Services;

/// <summary>
/// Describes photos with a free AI model running on this PC through Ollama (https://ollama.com).
/// Nothing leaves the computer and there is no cost.
/// </summary>
public sealed class OllamaDescriber : IPhotoDescriber
{
    public const string DefaultUrl = "http://localhost:11434";
    public const string DefaultModel = "gemma4";

    // A computer without a graphics card can take a minute or more per photo, and the first
    // photo also waits for the model to load, so allow plenty of time.
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    readonly string _baseUrl;
    readonly string _model;
    bool _sendThink = true;

    public OllamaDescriber(string baseUrl, string model)
    {
        _baseUrl = NormalizeUrl(baseUrl);
        _model = model.Trim();
    }

    public static string NormalizeUrl(string url)
    {
        url = string.IsNullOrWhiteSpace(url) ? DefaultUrl : url.Trim().TrimEnd('/');
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "http://" + url;
        // "mainpc" or "192.168.1.20" without a port means Ollama's usual port 11434.
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsDefaultPort && !url.Contains(":" + u.Port))
            url = new UriBuilder(u) { Port = 11434 }.Uri.ToString().TrimEnd('/');
        return url;
    }

    /// <summary>The PC name or address in an Ollama URL, or "" when it is this PC.</summary>
    public static string RemoteHost(string url)
    {
        if (!Uri.TryCreate(NormalizeUrl(url), UriKind.Absolute, out var u)) return "";
        var h = u.Host;
        return h is "localhost" or "127.0.0.1" or "::1" or "[::1]" ? "" : h;
    }

    public async Task<PhotoDescription> DescribeAsync(byte[] jpegBytes, string folderHint, string fileName,
        DateTime? takenDate, CancellationToken ct, string? videoNote = null)
    {
        var body = new JsonObject
        {
            ["model"] = _model,
            ["stream"] = false,
            ["keep_alive"] = "15m",
            ["format"] = JsonSerializer.SerializeToNode(DescriptionPrompt.Schema()),
            ["options"] = new JsonObject { ["temperature"] = 0.2 },
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = DescriptionPrompt.System },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = DescriptionPrompt.UserText(folderHint, fileName, takenDate, videoNote),
                    ["images"] = new JsonArray { Convert.ToBase64String(jpegBytes) },
                },
            },
        };
        // "Thinking" makes local models much slower and is not needed for describing photos.
        if (_sendThink) body["think"] = false;

        var (status, text) = await PostAsync(body, ct);

        // Models without a thinking mode may reject the "think" setting; retry once without it.
        if (status >= 400 && _sendThink && text.Contains("think", StringComparison.OrdinalIgnoreCase))
        {
            _sendThink = false;
            body.Remove("think");
            (status, text) = await PostAsync(body, ct);
        }

        if (status == 404 || (status >= 400 && text.Contains("not found", StringComparison.OrdinalIgnoreCase)))
            throw new FatalRunException(
                $"The free AI model \"{_model}\" is not downloaded yet. Open Settings and click \"Download model\".");
        if (status >= 400)
        {
            var err = ErrorText(text);
            if (err.Contains("memory", StringComparison.OrdinalIgnoreCase))
                throw new FatalRunException($"Your PC doesn't have enough memory for \"{_model}\". Try a smaller model in Settings (for example gemma4:e2b). Details: {err}");
            if (err.Contains("vision", StringComparison.OrdinalIgnoreCase) || err.Contains("image", StringComparison.OrdinalIgnoreCase))
                throw new FatalRunException($"\"{_model}\" can't look at pictures. Pick a vision model in Settings, such as gemma4. Details: {err}");
            throw new InvalidOperationException($"Ollama error: {err}");
        }

        string content;
        try
        {
            using var doc = JsonDocument.Parse(text);
            content = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException("Ollama returned an unexpected answer.", ex);
        }
        return DescriptionPrompt.Parse(content);
    }

    async Task<(int Status, string Text)> PostAsync(JsonObject body, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.PostAsync($"{_baseUrl}/api/chat", Json(body), ct);
            return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
        }
        catch (HttpRequestException ex)
        {
            throw new FatalRunException(
                "Can't reach Ollama (the free local AI). Make sure Ollama is installed and running " +
                "(look for the llama icon near the clock), then press Start again.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The local AI took more than 10 minutes on this photo and was skipped.", ex);
        }
    }

    static StringContent Json(JsonObject body) =>
        new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    static string ErrorText(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var e)) return e.ToString();
        }
        catch (JsonException) { }
        return text.Length > 300 ? text[..300] : text;
    }

    /// <summary>Lists models installed in Ollama. Throws if Ollama isn't reachable.</summary>
    public static async Task<List<string>> ListInstalledModelsAsync(string baseUrl, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var json = await Http.GetStringAsync($"{NormalizeUrl(baseUrl)}/api/tags", cts.Token);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("models").EnumerateArray()
            .Select(m => m.GetProperty("name").GetString() ?? "")
            .Where(n => n.Length > 0)
            .OrderBy(n => n)
            .ToList();
    }

    /// <summary>True if "gemma4" matches an installed "gemma4:latest" and so on.</summary>
    public static bool IsInstalled(IEnumerable<string> installed, string model)
    {
        model = model.Trim();
        return installed.Any(n => n.Equals(model, StringComparison.OrdinalIgnoreCase)
                                  || (!model.Contains(':') && n.Equals(model + ":latest", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Downloads a model into Ollama (same as "ollama pull"), reporting progress text.</summary>
    public static async Task PullAsync(string baseUrl, string model, IProgress<string> progress, CancellationToken ct)
    {
        var body = new JsonObject { ["model"] = model.Trim(), ["stream"] = true };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{NormalizeUrl(baseUrl)}/api/pull") { Content = Json(body) };
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new System.IO.StreamReader(stream);
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) != null)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
                throw new InvalidOperationException(err.ToString());
            var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
            if (root.TryGetProperty("total", out var t) && root.TryGetProperty("completed", out var c) && t.GetInt64() > 0)
                progress.Report($"Downloading... {c.GetInt64() * 100 / t.GetInt64()}%  ({c.GetInt64() / 1_000_000:N0} of {t.GetInt64() / 1_000_000:N0} MB)");
            else if (status.Length > 0)
                progress.Report(status);
        }
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Download failed ({(int)resp.StatusCode}).");
    }
}
