using System.Text;
using Microsoft.Data.Sqlite;

namespace SimplePhoto.Services;

/// <summary>What the Browse page asks for. Empty lists / nulls mean "no filter".</summary>
public sealed class BrowseQuery
{
    public string Text { get; set; } = "";
    /// <summary>"2017" (a year), "2017-09" (a month), "none" (no known date), or "" (any).</summary>
    public string Date { get; set; } = "";
    /// <summary>Full folder path; photos in it and in its subfolders. "" = any.</summary>
    public string Folder { get; set; } = "";
    /// <summary>Every one of these people must be in the photo.</summary>
    public List<string> People { get; set; } = new();
    public bool FacesWithoutName { get; set; }
    public bool Photos { get; set; } = true;
    public bool Videos { get; set; } = true;
    public bool OnlyRaw { get; set; }
    /// <summary>null = any; true = has a location; false = no location.</summary>
    public bool? HasLocation { get; set; }
    /// <summary>Any of: "Described", "Written", "Error". Empty = all.</summary>
    public List<string> Statuses { get; set; } = new();
    public bool OnlyDuplicates { get; set; }
    /// <summary>"taken_desc", "taken_asc", "path", "size_desc", "described_desc".</summary>
    public string Sort { get; set; } = "taken_desc";
    public int Limit { get; set; } = 50000;
}

/// <summary>One photo in the Browse page (only what the grid and list need; details are read on click).</summary>
public sealed record BrowseItem(long Id, string Path, string Uid, string Title, string TakenAt, string People, long FileSize, bool HasLocation);

public sealed record BrowseResult(List<BrowseItem> Items, int Total);

public sealed record CountedValue(string Value, int Count);

/// <summary>Counts for the filter panel.</summary>
public sealed record BrowseFacets(List<CountedValue> Months, List<CountedValue> Folders, List<CountedValue> People, int Total);

public sealed partial class PhotoDatabase
{
    internal static readonly string[] VideoExtensions =
        [".mp4", ".m4v", ".mov", ".avi", ".mkv", ".wmv", ".mts", ".m2ts", ".3gp", ".webm", ".mpg", ".mpeg", ".vob"];
    internal static readonly string[] RawExtensions =
        [".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".orf", ".rw2", ".raf",
         ".pef", ".srw", ".x3f", ".3fr", ".iiq", ".rwl", ".erf", ".mrw", ".kdc", ".dcr"];

    static string ExtCondition(string[] exts) =>
        "(" + string.Join(" OR ", exts.Select(e => $"lower(p.path) LIKE '%{e}'")) + ")";

    static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public BrowseResult Browse(BrowseQuery q)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string>();

        var terms = Tokenize(q.Text);
        if (terms.Count > 0)
        {
            where.Add("p.id IN (SELECT rowid FROM photos_fts WHERE photos_fts MATCH $q)");
            cmd.Parameters.AddWithValue("$q", string.Join(" ", terms.Select(t => $"\"{t}\"*")));
        }
        if (q.Date == "none") where.Add("p.taken_at = ''");
        else if (q.Date.Length is 4 or 7)
        {
            where.Add("substr(p.taken_at, 1, $dlen) = $date");
            cmd.Parameters.AddWithValue("$dlen", q.Date.Length);
            cmd.Parameters.AddWithValue("$date", q.Date);
        }
        if (q.Folder.Length > 0)
        {
            where.Add(@"p.path LIKE $folder ESCAPE '\'");
            cmd.Parameters.AddWithValue("$folder", EscapeLike(q.Folder.TrimEnd('\\', '/')) + "_%");
        }
        for (int i = 0; i < q.People.Count; i++)
        {
            where.Add($"(', ' || p.people || ', ') LIKE $person{i} ESCAPE '\\'");
            cmd.Parameters.AddWithValue($"$person{i}", "%, " + EscapeLike(q.People[i]) + ", %");
        }
        if (q.FacesWithoutName)
            where.Add("EXISTS (SELECT 1 FROM faces f WHERE f.photo_id = p.id AND f.person_id IS NULL AND f.manual = 0)");
        if (!q.Photos && !q.Videos) where.Add("0");
        else if (!q.Photos) where.Add(ExtCondition(VideoExtensions));
        else if (!q.Videos) where.Add("NOT " + ExtCondition(VideoExtensions));
        if (q.OnlyRaw) where.Add(ExtCondition(RawExtensions));
        if (q.HasLocation == true) where.Add("p.gps_lat IS NOT NULL");
        if (q.HasLocation == false) where.Add("p.gps_lat IS NULL");
        var statuses = q.Statuses.Where(s => s is "Described" or "Written" or "Error").ToList();
        if (statuses.Count > 0) where.Add("p.status IN (" + string.Join(",", statuses.Select(s => $"'{s}'")) + ")");
        if (q.OnlyDuplicates)
            where.Add("length(p.image_hash) = 64 AND p.image_hash IN (SELECT image_hash FROM photos WHERE length(image_hash) = 64 GROUP BY image_hash HAVING COUNT(*) > 1)");

        string order = q.Sort switch
        {
            "taken_asc" => "p.taken_at = '', p.taken_at ASC, p.path",
            "path" => "p.path COLLATE NOCASE",
            "size_desc" => "p.file_size DESC, p.path",
            "described_desc" => "p.described_at DESC, p.path",
            _ => "p.taken_at = '', p.taken_at DESC, p.path",
        };
        string whereSql = where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "";
        cmd.CommandText = $"""
            SELECT p.id, p.path, p.uid, p.title, p.taken_at, p.people, p.file_size, p.gps_lat IS NOT NULL, COUNT(*) OVER ()
            FROM photos p{whereSql} ORDER BY {order} LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", Math.Clamp(q.Limit, 1, 200000));
        var items = new List<BrowseItem>();
        int total = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            items.Add(new BrowseItem(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetBoolean(7)));
            total = r.GetInt32(8);
        }
        return new BrowseResult(items, total);
    }

    public BrowseFacets GetBrowseFacets()
    {
        using var c = Open();
        var months = new List<CountedValue>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT CASE WHEN taken_at = '' THEN 'none' ELSE substr(taken_at, 1, 7) END AS m, COUNT(*) FROM photos GROUP BY m ORDER BY m DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read()) months.Add(new CountedValue(r.GetString(0), r.GetInt32(1)));
        }
        // Folders: counted per folder that directly holds photos; the window adds them up into a tree.
        var folders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT path FROM photos";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                total++;
                var path = r.GetString(0);
                int cut = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
                var dir = cut > 0 ? path[..cut] : "";
                folders[dir] = folders.TryGetValue(dir, out var n) ? n + 1 : 1;
            }
        }
        var people = new List<CountedValue>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT pe.name, COUNT(DISTINCT f.photo_id) FROM people pe
                JOIN faces f ON f.person_id = pe.id GROUP BY pe.id ORDER BY pe.name COLLATE NOCASE
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) people.Add(new CountedValue(r.GetString(0), r.GetInt32(1)));
        }
        return new BrowseFacets(months, folders.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .Select(k => new CountedValue(k.Key, k.Value)).ToList(), people, total);
    }
}
