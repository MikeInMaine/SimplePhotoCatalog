using System.IO;
using Microsoft.Data.Sqlite;

namespace SimplePhoto.Services;

public enum PhotoStatus { Described, Written, Error }

public sealed class PhotoRecord
{
    public long Id { get; set; }
    public string Path { get; set; } = "";
    public string Folder { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Keywords { get; set; } = "";
    public string Status { get; set; } = "";
    public string Error { get; set; } = "";
    public string Model { get; set; } = "";
    public string DescribedAt { get; set; } = "";
    public string WrittenAt { get; set; } = "";
    public string MetadataTarget { get; set; } = "";
    /// <summary>Names of recognized people, comma separated.</summary>
    public string People { get; set; } = "";
    public bool FacesScanned { get; set; }
    /// <summary>Names that were last written into the file (so removed names can be taken out again).</summary>
    public string WrittenPeople { get; set; } = "";
    /// <summary>Permanent ID of this photo in SimplePhotoCatalog (does not change when the file moves).</summary>
    public string Uid { get; set; } = "";
    public string ImageHash { get; set; } = "";
    /// <summary>The XMP Identifier found in the file, if any.</summary>
    public string FileIdentifier { get; set; } = "";
    /// <summary>When the photo was taken, local time "yyyy-MM-ddTHH:mm:ss" ("" = unknown).</summary>
    public string TakenAt { get; set; } = "";
    /// <summary>"camera" = date from inside the file; "file" = only the file's date was available.</summary>
    public string TakenSource { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? Altitude { get; set; }
    /// <summary>The file's "modified" date when SimplePhotoCatalog first saw it (kept even if the file changes later).</summary>
    public string FirstFileDate { get; set; } = "";

    public IReadOnlyList<string> WrittenPeopleList =>
        WrittenPeople.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public IReadOnlyList<string> PeopleList =>
        People.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public IReadOnlyList<string> KeywordList =>
        Keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public string FileName => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// Local SQLite database at %LOCALAPPDATA%\SimplePhoto\photos.db, with full-text search (FTS5).
/// All methods are thread-safe (one connection per call, serialized writes).
/// </summary>
public sealed partial class PhotoDatabase : IPhotoStore
{
    readonly string _connectionString;
    readonly object _writeGate = new();

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SimplePhoto", "photos.db");

    readonly string _path;

    public PhotoDatabase(string path)
    {
        _path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 30,
        }.ToString();
        Initialize();
    }

    SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    void Initialize()
    {
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS photos (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                path            TEXT NOT NULL UNIQUE COLLATE NOCASE,
                folder          TEXT NOT NULL DEFAULT '',
                file_size       INTEGER NOT NULL DEFAULT 0,
                file_modified   TEXT NOT NULL DEFAULT '',
                title           TEXT NOT NULL DEFAULT '',
                description     TEXT NOT NULL DEFAULT '',
                keywords        TEXT NOT NULL DEFAULT '',
                status          TEXT NOT NULL DEFAULT '',
                error           TEXT NOT NULL DEFAULT '',
                model           TEXT NOT NULL DEFAULT '',
                described_at    TEXT NOT NULL DEFAULT '',
                written_at      TEXT NOT NULL DEFAULT '',
                metadata_target TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS people (
                id   INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE COLLATE NOCASE
            );
            -- manual = 1 means the user decided this face (named it, or chose "ignore" when person_id is NULL).
            CREATE TABLE IF NOT EXISTS faces (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                photo_id   INTEGER NOT NULL,
                x REAL NOT NULL, y REAL NOT NULL, w REAL NOT NULL, h REAL NOT NULL,
                embedding  BLOB NOT NULL,
                person_id  INTEGER NULL,
                manual     INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS faces_person ON faces(person_id);
            CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
            INSERT OR IGNORE INTO meta (key, value) VALUES ('changes', 0);
            CREATE TABLE IF NOT EXISTS photo_looks (
                photo_id     INTEGER PRIMARY KEY,
                hash         INTEGER NOT NULL,
                width        INTEGER NOT NULL,
                height       INTEGER NOT NULL,
                file_size    INTEGER NOT NULL,
                brightness   REAL NOT NULL,
                colorfulness REAL NOT NULL,
                sharpness    REAL NOT NULL,
                file_stamp   TEXT NOT NULL
            );
            """);

        // Upgrade from version 0.1/0.2 databases: add the new columns and rebuild search with a "people" column.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(photos)";
            using var r = cmd.ExecuteReader();
            while (r.Read()) columns.Add(r.GetString(1));
        }
        bool upgrade = !columns.Contains("people");
        using (var tx = c.BeginTransaction())
        {
            if (upgrade)
            {
                Exec(c, tx, "ALTER TABLE photos ADD COLUMN people TEXT NOT NULL DEFAULT ''");
                Exec(c, tx, "ALTER TABLE photos ADD COLUMN faces_scanned INTEGER NOT NULL DEFAULT 0");
                Exec(c, tx, "ALTER TABLE photos ADD COLUMN written_people TEXT NOT NULL DEFAULT ''");
                Exec(c, tx, """
                    DROP TRIGGER IF EXISTS photos_ai;
                    DROP TRIGGER IF EXISTS photos_ad;
                    DROP TRIGGER IF EXISTS photos_au;
                    DROP TABLE IF EXISTS photos_fts;
                    """);
            }
            Exec(c, tx, """
                CREATE VIRTUAL TABLE IF NOT EXISTS photos_fts USING fts5(
                    title, description, keywords, folder, people,
                    content='photos', content_rowid='id',
                    tokenize='porter unicode61 remove_diacritics 2'
                );
                CREATE TRIGGER IF NOT EXISTS photos_ai AFTER INSERT ON photos BEGIN
                    INSERT INTO photos_fts(rowid, title, description, keywords, folder, people)
                    VALUES (new.id, new.title, new.description, new.keywords, new.folder, new.people);
                END;
                CREATE TRIGGER IF NOT EXISTS photos_ad AFTER DELETE ON photos BEGIN
                    INSERT INTO photos_fts(photos_fts, rowid, title, description, keywords, folder, people)
                    VALUES ('delete', old.id, old.title, old.description, old.keywords, old.folder, old.people);
                END;
                CREATE TRIGGER IF NOT EXISTS photos_au AFTER UPDATE ON photos BEGIN
                    INSERT INTO photos_fts(photos_fts, rowid, title, description, keywords, folder, people)
                    VALUES ('delete', old.id, old.title, old.description, old.keywords, old.folder, old.people);
                    INSERT INTO photos_fts(rowid, title, description, keywords, folder, people)
                    VALUES (new.id, new.title, new.description, new.keywords, new.folder, new.people);
                END;
                """);
            if (upgrade) Exec(c, tx, "INSERT INTO photos_fts(photos_fts) VALUES('rebuild')");
            tx.Commit();
        }

        // Version 0.4: every photo gets a permanent ID, and faces point at that ID instead of the file path,
        // so moving or renaming a photo keeps its description and names.
        if (!columns.Contains("uid"))
        {
            using var tx = c.BeginTransaction();
            Exec(c, tx, "ALTER TABLE photos ADD COLUMN uid TEXT");
            Exec(c, tx, "ALTER TABLE photos ADD COLUMN image_hash TEXT NOT NULL DEFAULT ''");
            Exec(c, tx, "ALTER TABLE photos ADD COLUMN file_identifier TEXT NOT NULL DEFAULT ''");
            Exec(c, tx, "UPDATE photos SET uid = lower(hex(randomblob(16))) WHERE uid IS NULL");
            tx.Commit();
        }
        bool facesUsePath;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('faces') WHERE name='photo_path'";
            facesUsePath = Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
        if (facesUsePath)
        {
            using var tx = c.BeginTransaction();
            Exec(c, tx, """
                CREATE TABLE faces_new (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    photo_id   INTEGER NOT NULL,
                    x REAL NOT NULL, y REAL NOT NULL, w REAL NOT NULL, h REAL NOT NULL,
                    embedding  BLOB NOT NULL,
                    person_id  INTEGER NULL,
                    manual     INTEGER NOT NULL DEFAULT 0
                );
                INSERT INTO faces_new (id, photo_id, x, y, w, h, embedding, person_id, manual)
                    SELECT f.id, p.id, f.x, f.y, f.w, f.h, f.embedding, f.person_id, f.manual
                    FROM faces f JOIN photos p ON p.path = f.photo_path;
                DROP INDEX IF EXISTS faces_photo;
                DROP INDEX IF EXISTS faces_person;
                DROP TABLE faces;
                ALTER TABLE faces_new RENAME TO faces;
                """);
            tx.Commit();
        }
        // Version 0.9: date taken and location, read from inside the file and kept even if the file's dates change.
        var photoCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM pragma_table_info('photos')";
            using var r = cmd.ExecuteReader();
            while (r.Read()) photoCols.Add(r.GetString(0));
        }
        foreach (var (col, def) in new[] {
            ("taken_at", "TEXT NOT NULL DEFAULT ''"), ("taken_source", "TEXT NOT NULL DEFAULT ''"),
            ("gps_lat", "REAL NULL"), ("gps_lon", "REAL NULL"), ("gps_alt", "REAL NULL"),
            ("first_file_date", "TEXT NOT NULL DEFAULT ''"), ("capture_read", "INTEGER NOT NULL DEFAULT 0") })
        {
            if (!photoCols.Contains(col)) Exec(c, $"ALTER TABLE photos ADD COLUMN {col} {def}");
        }

        // Version 0.8: a face can remember "this is NOT that person" (unchecked in Name faces in groups).
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('faces') WHERE name='not_person'";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0)
                Exec(c, "ALTER TABLE faces ADD COLUMN not_person INTEGER NULL");
        }
        Exec(c, """
            CREATE UNIQUE INDEX IF NOT EXISTS photos_uid ON photos(uid);
            CREATE INDEX IF NOT EXISTS photos_hash ON photos(image_hash);
            CREATE INDEX IF NOT EXISTS faces_photo_id ON faces(photo_id);
            CREATE INDEX IF NOT EXISTS faces_person ON faces(person_id);
            CREATE TRIGGER IF NOT EXISTS changes_photos_i AFTER INSERT ON photos BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_photos_u AFTER UPDATE ON photos BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_photos_d AFTER DELETE ON photos BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_faces_i AFTER INSERT ON faces BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_faces_u AFTER UPDATE ON faces BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_faces_d AFTER DELETE ON faces BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_people_i AFTER INSERT ON people BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_people_u AFTER UPDATE ON people BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            CREATE TRIGGER IF NOT EXISTS changes_people_d AFTER DELETE ON people BEGIN UPDATE meta SET value = value + 1 WHERE key='changes'; END;
            """);
    }

    static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static void Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public sealed record PhotoState(string Status, bool HasDescription, bool FacesScanned);

    /// <summary>Returns path -> state for every photo already in the database.</summary>
    public Dictionary<string, PhotoState> GetAllStates()
    {
        var result = new Dictionary<string, PhotoState>(StringComparer.OrdinalIgnoreCase);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, status, description <> '', faces_scanned FROM photos";
        using var r = cmd.ExecuteReader();
        while (r.Read()) result[r.GetString(0)] = new PhotoState(r.GetString(1), r.GetBoolean(2), r.GetBoolean(3));
        return result;
    }

    public PhotoRecord? Get(string path)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM photos WHERE path = $p";
        cmd.Parameters.AddWithValue("$p", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    public void SaveDescription(string path, string folder, long size, DateTime modified,
        string title, string description, IEnumerable<string> keywords, string model)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO photos (uid, path, folder, file_size, file_modified, title, description, keywords, status, error, model, described_at, first_file_date)
                VALUES (lower(hex(randomblob(16))), $path, $folder, $size, $mod, $title, $desc, $kw, 'Described', '', $model, $now, $mod)
                ON CONFLICT(path) DO UPDATE SET
                    folder=excluded.folder, file_size=excluded.file_size, file_modified=excluded.file_modified,
                    title=excluded.title, description=excluded.description, keywords=excluded.keywords,
                    status='Described', error='', model=excluded.model, described_at=excluded.described_at,
                    first_file_date=CASE WHEN first_file_date='' THEN excluded.first_file_date ELSE first_file_date END;
                """;
            cmd.Parameters.AddWithValue("$path", path);
            cmd.Parameters.AddWithValue("$folder", folder);
            cmd.Parameters.AddWithValue("$size", size);
            cmd.Parameters.AddWithValue("$mod", modified.ToString("o"));
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$desc", description);
            cmd.Parameters.AddWithValue("$kw", string.Join(", ", keywords));
            cmd.Parameters.AddWithValue("$model", model);
            cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString("o"));
            cmd.ExecuteNonQuery();
        }
    }

    public void MarkWritten(string path, string target, string writtenPeople)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE photos SET status='Written', error='', written_at=$now, metadata_target=$t, written_people=$wp WHERE path=$p";
            cmd.Parameters.AddWithValue("$now", DateTime.Now.ToString("o"));
            cmd.Parameters.AddWithValue("$t", target);
            cmd.Parameters.AddWithValue("$wp", writtenPeople);
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Records a failure. If the photo already has a description, it is kept.</summary>
    public void MarkError(string path, string folder, string error)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO photos (uid, path, folder, status, error) VALUES (lower(hex(randomblob(16))), $p, $f, 'Error', $e)
                ON CONFLICT(path) DO UPDATE SET status='Error', error=excluded.error;
                """;
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$f", folder);
            cmd.Parameters.AddWithValue("$e", error);
            cmd.ExecuteNonQuery();
        }
    }

    public (int Total, int Written, int DescribedOnly, int Errors) GetCounts()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(status='Written'),0),
                   COALESCE(SUM(status='Described'),0),
                   COALESCE(SUM(status='Error'),0)
            FROM photos
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3));
    }

    /// <summary>
    /// Full-text search. Every word must match (prefix match, so "beach" also finds "beaches").
    /// An empty query returns the most recently described photos.
    /// </summary>
    public List<PhotoRecord> Search(string query, int limit = 500)
    {
        var terms = Tokenize(query);
        using var c = Open();
        using var cmd = c.CreateCommand();
        if (terms.Count == 0)
        {
            cmd.CommandText = "SELECT * FROM photos WHERE description <> '' ORDER BY described_at DESC LIMIT $lim";
        }
        else
        {
            cmd.CommandText = """
                SELECT p.* FROM photos_fts f JOIN photos p ON p.id = f.rowid
                WHERE photos_fts MATCH $q AND p.description <> ''
                ORDER BY bm25(photos_fts, 5.0, 2.0, 4.0, 1.0, 6.0) LIMIT $lim
                """;
            cmd.Parameters.AddWithValue("$q", string.Join(" ", terms.Select(t => $"\"{t}\"*")));
        }
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<PhotoRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    public List<PhotoRecord> GetErrors(int limit = 500)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM photos WHERE status='Error' ORDER BY path LIMIT $lim";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<PhotoRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    /// <summary>
    /// Photos that are exactly the same picture as at least one other photo (same content fingerprint,
    /// whatever the file name, folder or metadata). Photos of one set come one after another.
    /// </summary>
    public List<(string Hash, PhotoRecord Photo)> GetDuplicates()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM photos WHERE length(image_hash) = 64 AND image_hash IN (" +
            "SELECT image_hash FROM photos WHERE length(image_hash) = 64 GROUP BY image_hash HAVING COUNT(*) > 1) " +
            "ORDER BY image_hash, path";
        var list = new List<(string, PhotoRecord)>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add((r.GetString(r.GetOrdinal("image_hash")), Read(r)));
        return list;
    }

    /// <summary>How many photos have no fingerprint yet (they get one on the next Start).</summary>
    public int CountWithoutFingerprint()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM photos WHERE image_hash = ''";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ---------------- Shared library support ----------------

    /// <summary>Goes up by one whenever a photo, face or person changes (used to know if there is anything new to save).</summary>
    public long ChangeCount()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key='changes'";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    // ---------------- Looks (for "Show similar") ----------------

    public Dictionary<long, PhotoLook> GetLooks()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT photo_id, hash, width, height, file_size, brightness, colorfulness, sharpness, file_stamp FROM photo_looks";
        var d = new Dictionary<long, PhotoLook>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            d[r.GetInt64(0)] = new PhotoLook(r.GetInt64(0), unchecked((ulong)r.GetInt64(1)), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4),
                r.GetDouble(5), r.GetDouble(6), r.GetDouble(7), r.GetString(8));
        return d;
    }

    public void SaveLook(PhotoLook l)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT OR REPLACE INTO photo_looks (photo_id, hash, width, height, file_size, brightness, colorfulness, sharpness, file_stamp) " +
                              "VALUES ($id, $h, $w, $ht, $s, $b, $c, $sh, $st)";
            cmd.Parameters.AddWithValue("$id", l.PhotoId);
            cmd.Parameters.AddWithValue("$h", unchecked((long)l.Hash));
            cmd.Parameters.AddWithValue("$w", l.Width);
            cmd.Parameters.AddWithValue("$ht", l.Height);
            cmd.Parameters.AddWithValue("$s", l.FileSize);
            cmd.Parameters.AddWithValue("$b", l.Brightness);
            cmd.Parameters.AddWithValue("$c", l.Colorfulness);
            cmd.Parameters.AddWithValue("$sh", l.Sharpness);
            cmd.Parameters.AddWithValue("$st", l.FileStamp);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Every photo that has a description.</summary>
    public List<PhotoRecord> GetAllDescribed()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM photos WHERE description <> '' ORDER BY path";
        var list = new List<PhotoRecord>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    // ---------------- Identity (moves, renames, copies) ----------------

    public sealed record IdentityRow(long Id, string Path, string Uid, string ImageHash, string FileIdentifier,
        string Status, string MetadataTarget, bool HasDescription);

    public List<IdentityRow> GetIdentityRows()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, path, uid, image_hash, file_identifier, status, metadata_target, description <> '' FROM photos";
        var list = new List<IdentityRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new IdentityRow(r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? "" : r.GetString(2), r.GetString(3),
                r.GetString(4), r.GetString(5), r.GetString(6), r.GetBoolean(7)));
        return list;
    }

    public sealed record CaptureRow(string Path, CaptureInfo Info, string FileDate);

    /// <summary>Photos whose date taken and location haven't been read from the file yet.</summary>
    public List<string> GetPathsWithoutCapture()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path FROM photos WHERE capture_read = 0";
        var list = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>
    /// Saves date taken and location. Once a date from inside the file is saved it is kept: a later read only
    /// fills in what is missing, so a file whose dates were changed or stripped doesn't lose them here.
    /// FileDate (the file's modified date) is used as the date only when the file has no date inside.
    /// </summary>
    public void SaveCapture(List<CaptureRow> rows)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var row in rows)
            {
                var i = row.Info;
                string taken = i.TakenAt.Length > 0 ? i.TakenAt : row.FileDate;
                string source = i.TakenAt.Length > 0 ? "camera" : row.FileDate.Length > 0 ? "file" : "";
                Exec(c, tx, """
                    UPDATE photos SET
                        taken_at     = CASE WHEN taken_source='camera' THEN taken_at
                                            WHEN $src='file' AND taken_at<>'' THEN taken_at ELSE $t END,
                        taken_source = CASE WHEN taken_source='camera' THEN taken_source
                                            WHEN $src='file' AND taken_at<>'' THEN taken_source ELSE $src END,
                        gps_lat = COALESCE(gps_lat, $lat), gps_lon = COALESCE(gps_lon, $lon), gps_alt = COALESCE(gps_alt, $alt),
                        first_file_date = CASE WHEN first_file_date='' THEN $fd ELSE first_file_date END,
                        capture_read = 1
                    WHERE path = $p
                    """, ("$t", taken), ("$src", source), ("$lat", i.Latitude), ("$lon", i.Longitude), ("$alt", i.Altitude),
                    ("$fd", row.FileDate), ("$p", row.Path));
            }
            tx.Commit();
        }
    }

    public void SetIdentity(string path, string imageHash, string fileIdentifier)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE photos SET image_hash=$h, file_identifier=$i WHERE path=$p";
            cmd.Parameters.AddWithValue("$h", imageHash);
            cmd.Parameters.AddWithValue("$i", fileIdentifier);
            cmd.Parameters.AddWithValue("$p", path);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>The photo was moved or renamed: point the existing record (and its faces and names) at the new path.</summary>
    public void MovePhoto(long id, string newPath, string newFolder, bool needsRewrite)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            // If an old error-only row exists at the new path (rare), it is replaced by the moved photo.
            Exec(c, tx, "DELETE FROM faces WHERE photo_id IN (SELECT id FROM photos WHERE path=$p AND id<>$id)", ("$p", newPath), ("$id", id));
            Exec(c, tx, "DELETE FROM photos WHERE path=$p AND id<>$id", ("$p", newPath), ("$id", id));
            Exec(c, tx, """
                UPDATE photos SET path=$p, folder=$f,
                    status = CASE WHEN $rw = 1 AND status='Written' THEN 'Described' ELSE status END,
                    metadata_target = CASE WHEN $rw = 1 THEN '' ELSE metadata_target END
                WHERE id=$id
                """, ("$p", newPath), ("$f", newFolder), ("$rw", needsRewrite ? 1 : 0), ("$id", id));
            if (!needsRewrite)
            {
                // Keep "written into" pointing at the right file.
                Exec(c, tx, "UPDATE photos SET metadata_target=$p WHERE id=$id AND metadata_target NOT LIKE '%.xmp'", ("$p", newPath), ("$id", id));
            }
            tx.Commit();
        }
    }

    /// <summary>An exact copy of an already-described photo: reuse its description (no AI request needed).</summary>
    public void CopyDescription(long sourceId, string newPath, string newFolder, string imageHash, string fileIdentifier)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            Exec(c, tx, "DELETE FROM faces WHERE photo_id IN (SELECT id FROM photos WHERE path=$p)", ("$p", newPath));
            Exec(c, tx, "DELETE FROM photos WHERE path=$p", ("$p", newPath));
            Exec(c, tx, """
                INSERT INTO photos (uid, path, folder, title, description, keywords, status, model, described_at, image_hash, file_identifier)
                SELECT lower(hex(randomblob(16))), $p, $f, title, description, keywords, 'Described', model, described_at, $h, $i
                FROM photos WHERE id=$src
                """, ("$p", newPath), ("$f", newFolder), ("$h", imageHash), ("$i", fileIdentifier), ("$src", sourceId));
            tx.Commit();
        }
    }

    /// <summary>Removes photos from SimplePhotoCatalog's list (their description, faces and names). The photo files are not touched.</summary>
    public int DeletePhotos(IEnumerable<long> ids)
    {
        int n = 0;
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var id in ids)
            {
                Exec(c, tx, "DELETE FROM faces WHERE photo_id=$id", ("$id", id));
                Exec(c, tx, "DELETE FROM photo_looks WHERE photo_id=$id", ("$id", id));
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM photos WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", id);
                n += cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        return n;
    }

    /// <summary>Uids of the given photos (to remove their cached thumbnails).</summary>
    public List<string> GetUids(IEnumerable<long> ids)
    {
        var set = ids.ToHashSet();
        return GetIdentityRows().Where(r => set.Contains(r.Id) && r.Uid.Length > 0).Select(r => r.Uid).ToList();
    }

    /// <summary>Saves a complete copy of the database to another file.</summary>
    public void BackupTo(string file)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
            dest.Open();
            c.BackupDatabase(dest);
        }
    }

    /// <summary>Saves a backup copy next to the database, then deletes everything. Returns where the backup is.</summary>
    public string ClearAllWithBackup()
    {
        var backup = BackupNextToDatabase();
        ClearAll();
        return backup;
    }

    string BackupNextToDatabase()
    {
        var folder = System.IO.Path.GetDirectoryName(_path)!;
        var backup = System.IO.Path.Combine(folder, $"photos-backup-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.db");
        BackupTo(backup);
        return backup;
    }

    /// <summary>Deletes every photo, face and person. The photo files are not touched.</summary>
    public void ClearAll()
    {
        lock (_writeGate)
        {
            using var c = Open();
            using (var tx = c.BeginTransaction())
            {
                Exec(c, tx, "DELETE FROM faces");
                Exec(c, tx, "DELETE FROM photo_looks");
                Exec(c, tx, "DELETE FROM people");
                Exec(c, tx, "DELETE FROM photos");
                Exec(c, tx, "INSERT INTO photos_fts(photos_fts) VALUES('rebuild')");
                tx.Commit();
            }
            Exec(c, "VACUUM;");
        }
    }

    // ---------------- Faces & people ----------------

    public sealed record FaceRow(long Id, float X, float Y, float W, float H, long? PersonId, string PersonName, bool Manual);

    public sealed record PersonRow(long Id, string Name, int PhotoCount, int ExampleCount);

    /// <summary>
    /// Stores the faces found in a photo and marks it as scanned. Faces the photo already has are never changed or
    /// removed, so names and choices stay; only faces that weren't known yet are added.
    /// </summary>
    public void SaveFaces(string path, IReadOnlyList<DetectedFace> faces)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            var known = new List<(float X, float Y, float W, float H, float[] Emb)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT x, y, w, h, embedding FROM faces WHERE photo_id=(SELECT id FROM photos WHERE path=$p)";
                cmd.Parameters.AddWithValue("$p", path);
                using var r = cmd.ExecuteReader();
                while (r.Read()) known.Add((r.GetFloat(0), r.GetFloat(1), r.GetFloat(2), r.GetFloat(3), FaceMath.FromBytes((byte[])r[4])));
            }
            // The look-alike check is for videos, where the same person can now be found in a different frame.
            foreach (var f in faces.Where(f => !known.Any(k =>
                         FaceMath.SameFace(k.X, k.Y, k.W, k.H, f.X, f.Y, f.W, f.H) || FaceMath.Similarity(k.Emb, f.Embedding) > 0.55f)))
                Exec(c, tx, "INSERT INTO faces (photo_id, x, y, w, h, embedding) VALUES ((SELECT id FROM photos WHERE path=$p), $x, $y, $w, $h, $e)",
                    ("$p", path), ("$x", f.X), ("$y", f.Y), ("$w", f.W), ("$h", f.H), ("$e", FaceMath.ToBytes(f.Embedding)));
            Exec(c, tx, "UPDATE photos SET faces_scanned=1 WHERE path=$p", ("$p", path));
            tx.Commit();
        }
    }

    /// <summary>
    /// Asks for every photo to be checked for faces again the next time it's in a Start, to add faces that were missed.
    /// Known faces and names stay (see SaveFaces). Saves a backup copy first and returns where it is.
    /// </summary>
    public string RequestFaceRescan()
    {
        lock (_writeGate)
        {
            var backup = BackupNextToDatabase();
            using var c = Open();
            Exec(c, "UPDATE photos SET faces_scanned=0");
            return backup;
        }
    }

    public List<FaceRow> GetFaces(string path)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT f.id, f.x, f.y, f.w, f.h, f.person_id, COALESCE(p.name, ''), f.manual
            FROM faces f LEFT JOIN people p ON p.id = f.person_id
            WHERE f.photo_id = (SELECT id FROM photos WHERE path=$p) ORDER BY f.x
            """;
        cmd.Parameters.AddWithValue("$p", path);
        var list = new List<FaceRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new FaceRow(r.GetInt64(0), r.GetFloat(1), r.GetFloat(2), r.GetFloat(3), r.GetFloat(4),
                r.IsDBNull(5) ? null : r.GetInt64(5), r.GetString(6), r.GetBoolean(7)));
        return list;
    }

    /// <summary>The user says this face is the named person (a new person is created if needed).</summary>
    public void NameFace(long faceId, string name)
    {
        name = name.Trim();
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            Exec(c, tx, "INSERT OR IGNORE INTO people (name) VALUES ($n)", ("$n", name));
            Exec(c, tx, "UPDATE faces SET person_id=(SELECT id FROM people WHERE name=$n), manual=1 WHERE id=$id", ("$n", name), ("$id", faceId));
            tx.Commit();
        }
    }

    /// <summary>ignore=true: "not someone I want to name" (never auto-named). ignore=false: forget my choice, let SimplePhotoCatalog guess.</summary>
    public void ClearFace(long faceId, bool ignore)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            Exec(c, tx, "UPDATE faces SET person_id=NULL, manual=$m WHERE id=$id", ("$m", ignore ? 1 : 0), ("$id", faceId));
            tx.Commit();
        }
    }

    public List<PersonRow> GetPeople()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT p.id, p.name,
                   (SELECT COUNT(DISTINCT photo_id) FROM faces WHERE person_id = p.id),
                   (SELECT COUNT(*) FROM faces WHERE person_id = p.id AND manual = 1)
            FROM people p ORDER BY p.name
            """;
        var list = new List<PersonRow>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new PersonRow(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3)));
        return list;
    }

    /// <summary>Renames a person. If the new name already exists, the two are merged.</summary>
    public void RenamePerson(long id, string newName)
    {
        newName = newName.Trim();
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            long? existing = null;
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id FROM people WHERE name=$n AND id<>$id";
                cmd.Parameters.AddWithValue("$n", newName);
                cmd.Parameters.AddWithValue("$id", id);
                if (cmd.ExecuteScalar() is long l) existing = l;
            }
            if (existing is { } other)
            {
                Exec(c, tx, "UPDATE faces SET person_id=$o WHERE person_id=$id", ("$o", other), ("$id", id));
                Exec(c, tx, "UPDATE faces SET not_person=$o WHERE not_person=$id", ("$o", other), ("$id", id));
                Exec(c, tx, "DELETE FROM people WHERE id=$id", ("$id", id));
            }
            else
            {
                Exec(c, tx, "UPDATE people SET name=$n WHERE id=$id", ("$n", newName), ("$id", id));
            }
            tx.Commit();
        }
    }

    public void DeletePerson(long id)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            Exec(c, tx, "UPDATE faces SET person_id=NULL, manual=0 WHERE person_id=$id", ("$id", id));
            Exec(c, tx, "UPDATE faces SET not_person=NULL WHERE not_person=$id", ("$id", id));
            Exec(c, tx, "DELETE FROM people WHERE id=$id", ("$id", id));
            tx.Commit();
        }
    }

    public sealed record GroupFace(long FaceId, string Path, string Uid, float X, float Y, float W, float H, float Score);

    /// <summary>A set of faces SimplePhotoCatalog thinks are the same person. PersonId/Name are set when it already has a guess.</summary>
    public sealed record FaceGroup(long? PersonId, string SuggestedName, int TotalFaces, List<GroupFace> Faces);

    /// <summary>
    /// The first groups of GetUnnamedFaces, without the faces that appear only once.
    /// Kept for SimplePhotoCatalog before 0.12.0, which asks a newer server for this.
    /// </summary>
    public List<FaceGroup> GetFaceGroups(int facesPerGroup = 60, int maxGroups = 40) =>
        FindUnnamedFaces(facesPerGroup, 3000).Where(g => g.PersonId != null || g.TotalFaces >= 2).Take(maxGroups).ToList();

    /// <summary>
    /// Every face the user hasn't decided yet, grouped by who SimplePhotoCatalog thinks they are: first the faces it already
    /// guessed as someone (one group per person), then look-alike faces it can't name yet, biggest groups first. Faces
    /// that look like no other face come last, each as a group of one, with the biggest (clearest) faces first.
    /// Within a group the closest matches come first. Each group returns at most facesPerGroup faces.
    /// </summary>
    public List<FaceGroup> GetUnnamedFaces(int facesPerGroup = 60) => FindUnnamedFaces(facesPerGroup, int.MaxValue);

    List<FaceGroup> FindUnnamedFaces(int facesPerGroup, int maxUnknown)
    {
        var examples = new List<(long PersonId, float[] Emb)>();
        var names = new Dictionary<long, string>();
        var open = new List<(long Id, string Path, string Uid, float X, float Y, float W, float H, long? Person, long? NotPerson, float[] Emb)>();
        using (var c = Open())
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT id, name FROM people";
                using var r = cmd.ExecuteReader();
                while (r.Read()) names[r.GetInt64(0)] = r.GetString(1);
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT person_id, embedding FROM faces WHERE manual=1 AND person_id IS NOT NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read()) examples.Add((r.GetInt64(0), FaceMath.FromBytes((byte[])r[1])));
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT f.id, ph.path, ph.uid, f.x, f.y, f.w, f.h, f.person_id, f.not_person, f.embedding
                    FROM faces f JOIN photos ph ON ph.id = f.photo_id
                    WHERE f.manual = 0
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    open.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetFloat(3), r.GetFloat(4), r.GetFloat(5), r.GetFloat(6),
                        r.IsDBNull(7) ? null : r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8), FaceMath.FromBytes((byte[])r[9])));
            }
        }

        var groups = new List<FaceGroup>();

        // 1) Faces already guessed as someone: "Is this Anna?"
        foreach (var g in open.Where(f => f.Person != null && names.ContainsKey(f.Person.Value)).GroupBy(f => f.Person!.Value)
                     .OrderByDescending(g => g.Count()))
        {
            var mine = examples.Where(e => e.PersonId == g.Key).Select(e => e.Emb).ToList();
            var faces = g.Select(f => new GroupFace(f.Id, f.Path, f.Uid, f.X, f.Y, f.W, f.H,
                    mine.Count == 0 ? 0 : mine.Max(e => FaceMath.Similarity(f.Emb, e))))
                .OrderByDescending(f => f.Score).Take(facesPerGroup).ToList();
            groups.Add(new FaceGroup(g.Key, names[g.Key], g.Count(), faces));
        }

        // 2) Faces nobody is guessed for: put look-alikes together. Bigger faces first (they're clearer
        //    and usually the people that matter).
        var unknown = open.Where(f => f.Person == null || !names.ContainsKey(f.Person.Value))
            .OrderByDescending(f => f.W * f.H).Take(maxUnknown).ToList();
        var clusters = new List<(float[] Sum, float[] Center, List<int> Members)>();
        // Each face joins the cluster it looks most like, or starts a new one. That means comparing every face with every
        // cluster, so it's done for a block of faces at a time on all processor cores (much kinder to the memory too).
        // Clusters that change while a block is handled are compared again, so the result is the same as one by one.
        const int Block = 64, Slice = 256;
        var changedIn = new List<int>(); // the block (start index) in which each cluster last changed
        for (int start = 0; start < unknown.Count; start += Block)
        {
            int count = Math.Min(Block, unknown.Count - start), existing = clusters.Count;
            var found = new List<(int Face, int Cluster, float Score)>[(existing + Slice - 1) / Slice];
            Parallel.For(0, found.Length, s =>
            {
                var hits = found[s] = [];
                for (int k = s * Slice; k < Math.Min(existing, (s + 1) * Slice); k++)
                    for (int j = 0; j < count; j++)
                    {
                        var score = FaceMath.Similarity(unknown[start + j].Emb, clusters[k].Center);
                        if (score >= FaceMath.SamePersonThreshold) hits.Add((j, k, score));
                    }
            });
            var byFace = found.SelectMany(h => h).ToLookup(h => h.Face);
            var changed = new List<int>();
            for (int j = 0; j < count; j++)
            {
                int i = start + j;
                var emb = unknown[i].Emb;
                int best = -1;
                float bestScore = FaceMath.SamePersonThreshold;
                foreach (var h in byFace[j])
                    if (changedIn[h.Cluster] != start) Consider(h.Cluster, h.Score);
                foreach (var k in changed) Consider(k, FaceMath.Similarity(emb, clusters[k].Center));
                void Consider(int k, float score)
                {
                    if (score > bestScore || score == bestScore && k > best) { bestScore = score; best = k; }
                }

                if (best < 0)
                {
                    best = clusters.Count;
                    clusters.Add(((float[])emb.Clone(), Normalize(emb), [i]));
                    changedIn.Add(-1);
                }
                else
                {
                    var (sum, _, members) = clusters[best];
                    for (int d = 0; d < sum.Length && d < emb.Length; d++) sum[d] += emb[d];
                    members.Add(i);
                    clusters[best] = (sum, Normalize(sum), members);
                }
                if (changedIn[best] != start) { changedIn[best] = start; changed.Add(best); }
            }
        }
        foreach (var cl in clusters.OrderByDescending(c => c.Members.Count))
        {
            var center = cl.Center;
            var faces = cl.Members.Select(i => unknown[i])
                .Select(f => new GroupFace(f.Id, f.Path, f.Uid, f.X, f.Y, f.W, f.H, FaceMath.Similarity(f.Emb, center)))
                .OrderByDescending(f => f.Score).Take(facesPerGroup).ToList();
            groups.Add(new FaceGroup(null, "", cl.Members.Count, faces));
        }
        return groups;
    }

    static float[] Normalize(float[] v)
    {
        double n = 0;
        foreach (var x in v) n += x * x;
        n = Math.Sqrt(n);
        if (n == 0) return v;
        var r = new float[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = (float)(v[i] / n);
        return r;
    }

    /// <summary>
    /// Names a whole group at once. The checked faces become this person (as if named one by one).
    /// The unchecked ones are remembered as "not this person", so SimplePhotoCatalog stops guessing them as them.
    /// </summary>
    public void NameFaces(List<long> faceIds, string name, List<long> notThisPerson)
    {
        name = name.Trim();
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            Exec(c, tx, "INSERT OR IGNORE INTO people (name) VALUES ($n)", ("$n", name));
            foreach (var id in faceIds)
                Exec(c, tx, "UPDATE faces SET person_id=(SELECT id FROM people WHERE name=$n), manual=1, not_person=NULL WHERE id=$id", ("$n", name), ("$id", id));
            foreach (var id in notThisPerson)
                Exec(c, tx, """
                    UPDATE faces SET not_person=(SELECT id FROM people WHERE name=$n),
                        person_id=CASE WHEN person_id=(SELECT id FROM people WHERE name=$n) THEN NULL ELSE person_id END
                    WHERE id=$id AND manual=0
                    """, ("$n", name), ("$id", id));
            tx.Commit();
        }
    }

    /// <summary>"Don't name these faces" for many faces at once (strangers in the background).</summary>
    public void IgnoreFaces(List<long> faceIds)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var id in faceIds)
                Exec(c, tx, "UPDATE faces SET person_id=NULL, manual=1 WHERE id=$id", ("$id", id));
            tx.Commit();
        }
    }

    /// <summary>
    /// Matches every face the user hasn't decided against the people the user has named, then updates
    /// each photo's list of names. Photos whose names changed and were already written get marked
    /// "described" again, so the next Start (with Preview only off) writes the new names into the file.
    /// Pass a path to only re-match that one photo (used while scanning). Returns how many photos changed.
    /// </summary>
    public int MatchPeople(string? onlyPath = null)
    {
        lock (_writeGate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();

            // Examples the user named, grouped by person.
            var examples = new List<(long PersonId, float[] Emb)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT person_id, embedding FROM faces WHERE manual=1 AND person_id IS NOT NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read()) examples.Add((r.GetInt64(0), FaceMath.FromBytes((byte[])r[1])));
            }

            // Faces SimplePhotoCatalog decides.
            var updates = new List<(long FaceId, long? PersonId)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT id, person_id, embedding, not_person FROM faces WHERE manual=0" + (onlyPath != null ? " AND photo_id=(SELECT id FROM photos WHERE path=$p)" : "");
                if (onlyPath != null) cmd.Parameters.AddWithValue("$p", onlyPath);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    long id = r.GetInt64(0);
                    long? current = r.IsDBNull(1) ? null : r.GetInt64(1);
                    var emb = FaceMath.FromBytes((byte[])r[2]);
                    long? notPerson = r.IsDBNull(3) ? null : r.GetInt64(3);
                    long? best = null;
                    float bestScore = FaceMath.SamePersonThreshold;
                    foreach (var (pid, ex) in examples)
                    {
                        if (pid == notPerson) continue; // the user said this face isn't them
                        var score = FaceMath.Similarity(emb, ex);
                        if (score >= bestScore) { bestScore = score; best = pid; }
                    }
                    if (best != current) updates.Add((id, best));
                }
            }
            foreach (var (faceId, pid) in updates)
                Exec(c, tx, "UPDATE faces SET person_id=$pid WHERE id=$id", ("$pid", pid), ("$id", faceId));

            // Rebuild each photo's "people" text.
            var namesByPhoto = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT ph.path, p.name FROM faces f JOIN people p ON p.id=f.person_id JOIN photos ph ON ph.id=f.photo_id" + (onlyPath != null ? " WHERE ph.path=$p" : "");
                if (onlyPath != null) cmd.Parameters.AddWithValue("$p", onlyPath);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (!namesByPhoto.TryGetValue(r.GetString(0), out var set))
                        namesByPhoto[r.GetString(0)] = set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(r.GetString(1));
                }
            }
            var current2 = new List<(string Path, string People)>();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT path, people FROM photos WHERE (faces_scanned=1 OR people<>'' OR id IN (SELECT photo_id FROM faces))" + (onlyPath != null ? " AND path=$p" : "");
                if (onlyPath != null) cmd.Parameters.AddWithValue("$p", onlyPath);
                using var r = cmd.ExecuteReader();
                while (r.Read()) current2.Add((r.GetString(0), r.GetString(1)));
            }
            int changed = 0;
            foreach (var (path, people) in current2)
            {
                var now = namesByPhoto.TryGetValue(path, out var set) ? string.Join(", ", set) : "";
                if (now == people) continue;
                changed++;
                Exec(c, tx, "UPDATE photos SET people=$n, status=CASE WHEN status='Written' THEN 'Described' ELSE status END WHERE path=$p",
                    ("$n", now), ("$p", path));
            }
            tx.Commit();
            return changed;
        }
    }

    static List<string> Tokenize(string query)
    {
        // Keep letters/digits only; everything else separates words. This also makes the
        // query safe for FTS5 (no operators or quotes get through).
        var words = new List<string>();
        var sb = new System.Text.StringBuilder();
        foreach (var ch in query ?? "")
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0) { words.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) words.Add(sb.ToString());
        return words;
    }

    static PhotoRecord Read(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(r.GetOrdinal("id")),
        Path = r.GetString(r.GetOrdinal("path")),
        Folder = r.GetString(r.GetOrdinal("folder")),
        Title = r.GetString(r.GetOrdinal("title")),
        Description = r.GetString(r.GetOrdinal("description")),
        Keywords = r.GetString(r.GetOrdinal("keywords")),
        Status = r.GetString(r.GetOrdinal("status")),
        Error = r.GetString(r.GetOrdinal("error")),
        Model = r.GetString(r.GetOrdinal("model")),
        DescribedAt = r.GetString(r.GetOrdinal("described_at")),
        WrittenAt = r.GetString(r.GetOrdinal("written_at")),
        MetadataTarget = r.GetString(r.GetOrdinal("metadata_target")),
        People = r.GetString(r.GetOrdinal("people")),
        FacesScanned = r.GetBoolean(r.GetOrdinal("faces_scanned")),
        WrittenPeople = r.GetString(r.GetOrdinal("written_people")),
        Uid = r.IsDBNull(r.GetOrdinal("uid")) ? "" : r.GetString(r.GetOrdinal("uid")),
        ImageHash = r.GetString(r.GetOrdinal("image_hash")),
        FileIdentifier = r.GetString(r.GetOrdinal("file_identifier")),
        TakenAt = r.GetString(r.GetOrdinal("taken_at")),
        TakenSource = r.GetString(r.GetOrdinal("taken_source")),
        Latitude = r.IsDBNull(r.GetOrdinal("gps_lat")) ? null : r.GetDouble(r.GetOrdinal("gps_lat")),
        Longitude = r.IsDBNull(r.GetOrdinal("gps_lon")) ? null : r.GetDouble(r.GetOrdinal("gps_lon")),
        Altitude = r.IsDBNull(r.GetOrdinal("gps_alt")) ? null : r.GetDouble(r.GetOrdinal("gps_alt")),
        FirstFileDate = r.GetString(r.GetOrdinal("first_file_date")),
    };
}
