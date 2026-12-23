using System.Text.Json;

namespace SimplePhoto.Services;

/// <summary>Settings shared by SimplePhotoCatalog and SimplePhotoCatalog Server for talking to each other.</summary>
public static class RpcJson
{
    public const string KeyHeader = "X-SimplePhoto-Key";
    public const int DefaultPort = 5180;

    public static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true, // tuples such as (string Hash, PhotoRecord Photo)
        PropertyNameCaseInsensitive = true,
    };
}

/// <summary>What the server says about itself.</summary>
public sealed record ServerInfo(string App, string Version, string Machine, int Photos);
