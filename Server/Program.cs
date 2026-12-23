using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimplePhoto.Services;

// SimplePhotoCatalog Server: keeps ONE shared SimplePhotoCatalog library (database) on this PC, so several computers
// running SimplePhotoCatalog can use it at the same time. It never reads or changes the photo files themselves.

var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";
var dataDir = Environment.GetEnvironmentVariable("SIMPLEPHOTO_SERVER_DATA") is { Length: > 0 } d ? d
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SimplePhoto Server");
Directory.CreateDirectory(dataDir);
Log.FilePath = Path.Combine(dataDir, "server-log.txt");

// Settings: port and access key (made once, then kept).
var configPath = Path.Combine(dataDir, "server.json");
ServerConfig config;
try { config = File.Exists(configPath) ? JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(configPath)) ?? new() : new(); }
catch { config = new(); }
if (string.IsNullOrWhiteSpace(config.AccessKey))
{
    // Easy to read aloud and type: no 0/O or 1/l/I.
    const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    var key = new StringBuilder();
    for (int i = 0; i < 12; i++) { if (i > 0 && i % 4 == 0) key.Append('-'); key.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]); }
    config.AccessKey = key.ToString();
}
if (config.Port <= 0) config.Port = RpcJson.DefaultPort;
File.WriteAllText(configPath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));

var db = new PhotoDatabase(Path.Combine(dataDir, "photos.db"));
var addresses = LocalAddresses();
var info = $"""
    SimplePhotoCatalog Server {version}
    Library: {Path.Combine(dataDir, "photos.db")}

    In SimplePhotoCatalog on your other computers, open Settings and under "Where is the photo library?" enter:
      Server:     {Environment.MachineName}   (or {string.Join(" / ", addresses)})
      Access key: {config.AccessKey}
    """;
File.WriteAllText(Path.Combine(dataDir, "how-to-connect.txt"), info + Environment.NewLine);
Console.WriteLine(info);
Console.WriteLine();
Console.WriteLine($"Listening on port {config.Port}. Keep this running (or install it to start with Windows). Press Ctrl+C to stop.");
Log.Info($"SimplePhotoCatalog Server {version} started on port {config.Port}");

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls($"http://0.0.0.0:{config.Port}");
builder.Services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
var app = builder.Build();

var keyBytes = Encoding.UTF8.GetBytes(config.AccessKey);
app.Use(async (ctx, next) =>
{
    var given = Encoding.UTF8.GetBytes(ctx.Request.Headers[RpcJson.KeyHeader].ToString().Trim());
    if (!CryptographicOperations.FixedTimeEquals(given, keyBytes))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsync("Wrong access key.");
        return;
    }
    await next();
});

app.MapGet("/api/info", () => Results.Text(JsonSerializer.Serialize(
    new ServerInfo("SimplePhotoCatalog Server", version, Environment.MachineName, db.GetCounts().Total), RpcJson.Options), "application/json", Encoding.UTF8));

// Every IPhotoStore method can be called as POST /api/call/{name} with its arguments as a JSON array.
var methods = typeof(IPhotoStore).GetMethods().ToDictionary(m => m.Name, StringComparer.Ordinal);
app.MapPost("/api/call/{name}", async (string name, HttpContext ctx) =>
{
    if (!methods.TryGetValue(name, out var method)) return Results.NotFound("Unknown request: " + name);
    try
    {
        using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var given = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [];
        var ps = method.GetParameters();
        var callArgs = new object?[ps.Length];
        for (int i = 0; i < ps.Length; i++)
            callArgs[i] = i < given.Count ? given[i].Deserialize(ps[i].ParameterType, RpcJson.Options)
                : ps[i].HasDefaultValue ? ps[i].DefaultValue : throw new ArgumentException($"Missing value for {ps[i].Name}.");
        var result = await Task.Run(() => method.Invoke(db, callArgs));
        var json = method.ReturnType == typeof(void) ? "null" : JsonSerializer.Serialize(result, method.ReturnType, RpcJson.Options);
        return Results.Text(json, "application/json", Encoding.UTF8);
    }
    catch (Exception ex)
    {
        var real = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
        Log.Error($"Request {name} failed", real);
        return Results.Problem(real.Message, statusCode: 500);
    }
});

app.Run();

static List<string> LocalAddresses()
{
    try
    {
        return Dns.GetHostAddresses(Dns.GetHostName())
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Select(a => a.ToString()).Distinct().ToList();
    }
    catch { return []; }
}

sealed class ServerConfig
{
    public int Port { get; set; } = RpcJson.DefaultPort;
    public string AccessKey { get; set; } = "";
}
