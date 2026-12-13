using System.IO;
using Microsoft.Data.Sqlite;

namespace AlbumScanner.Core;

// Every source and sequence reservation is journaled before processing or exporting.
public sealed class AlbumStore : IDisposable
{
    private readonly SqliteConnection db;
    private readonly object sync = new();
    public string DataFolder { get; }
    public AlbumStore(string folder)
    {
        DataFolder = Path.GetFullPath(folder);
        Directory.CreateDirectory(DataFolder);
        Directory.CreateDirectory(Path.Combine(DataFolder, "sources"));
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(DataFolder, "albums.db") }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS albums (id TEXT PRIMARY KEY, payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS batches (id TEXT PRIMARY KEY, album_id TEXT NOT NULL, payload TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS photos (id TEXT PRIMARY KEY, batch_id TEXT NOT NULL, payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS batches_album ON batches(album_id);
            CREATE INDEX IF NOT EXISTS photos_batch ON photos(batch_id);
            CREATE TABLE IF NOT EXISTS undo (id TEXT PRIMARY KEY, album_id TEXT NOT NULL, payload TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }
    public List<Album> Albums() => Read<Album>("SELECT payload FROM albums");
    public List<ScanBatch> Batches(string albumId, bool includeDiscarded = false) => Read<ScanBatch>("SELECT payload FROM batches WHERE album_id=$id", albumId).Where(b=>includeDiscarded || b.Status!="Discarded").OrderBy(x => x.Created).ToList();
    public List<Photo> Photos(string batchId) => Read<Photo>("SELECT payload FROM photos WHERE batch_id=$id", batchId).OrderBy(x => x.Sequence).ToList();
    public List<UndoAction> UndoActions(string albumId) => Read<UndoAction>("SELECT payload FROM undo WHERE album_id=$id", albumId).OrderBy(x=>x.Created).ToList();
    public UndoAction? NextUndo(string albumId)=>Read<UndoAction>("SELECT payload FROM undo WHERE album_id=$id ORDER BY json_extract(payload,'$.Created') DESC,rowid DESC LIMIT 1",albumId).FirstOrDefault();
    public int UndoCount(string albumId){lock(sync){using var cmd=db.CreateCommand();cmd.CommandText="SELECT COUNT(*) FROM undo WHERE album_id=$id";cmd.Parameters.AddWithValue("$id",albumId);return Convert.ToInt32(cmd.ExecuteScalar());}}
    public ScanBatch Batch(string id)=>Read<ScanBatch>("SELECT payload FROM batches WHERE id=$id",id).Single();
    public void Save(UndoAction value) => Upsert("undo", value.Id, value, "album_id", value.AlbumId);
    public BatchState Snapshot(ScanBatch batch) => new() { Batch=JsonData.Read<ScanBatch>(JsonData.Write(batch)), Photos=Photos(batch.Id) };
    public void CommitState(BatchState state, UndoAction? undo = null, string? removeUndo = null)
    {
        lock(sync)
        {
            using var tx=db.BeginTransaction();
            using(var remove=db.CreateCommand()) { remove.Transaction=tx; remove.CommandText="DELETE FROM photos WHERE batch_id=$id"; remove.Parameters.AddWithValue("$id",state.Batch.Id); remove.ExecuteNonQuery(); }
            Upsert("batches",state.Batch.Id,state.Batch,"album_id",state.Batch.AlbumId,tx);
            foreach(var photo in state.Photos) Upsert("photos",photo.Id,photo,"batch_id",state.Batch.Id,tx);
            if(undo!=null) Upsert("undo",undo.Id,undo,"album_id",undo.AlbumId,tx);
            if(removeUndo!=null) { using var remove=db.CreateCommand(); remove.Transaction=tx; remove.CommandText="DELETE FROM undo WHERE id=$id"; remove.Parameters.AddWithValue("$id",removeUndo); remove.ExecuteNonQuery(); }
            tx.Commit();
        }
    }
    public void DeleteUndo(string id) { lock(sync) { using var cmd=db.CreateCommand();cmd.CommandText="DELETE FROM undo WHERE id=$id";cmd.Parameters.AddWithValue("$id",id);cmd.ExecuteNonQuery(); } }
    public void DeleteBatch(string id)
    {
        lock(sync)
        {
            using var tx=db.BeginTransaction(); using var cmd=db.CreateCommand();cmd.Transaction=tx;
            cmd.CommandText="DELETE FROM photos WHERE batch_id=$id; DELETE FROM batches WHERE id=$id";cmd.Parameters.AddWithValue("$id",id);cmd.ExecuteNonQuery();tx.Commit();
        }
    }
    public (int Saved, int Review) Counts(string albumId)
    {
        lock(sync)
        {
            using var cmd=db.CreateCommand();cmd.CommandText="""
                SELECT
                (SELECT COUNT(*) FROM photos p JOIN batches b ON p.batch_id=b.id WHERE b.album_id=$id AND json_extract(b.payload,'$.Status')='Complete' AND json_extract(p.payload,'$.Deleted')=0 AND json_extract(p.payload,'$.Approved')=1) +
                (SELECT COUNT(*) FROM batches b JOIN json_each(b.payload,'$.PublishedPhotos') p WHERE b.album_id=$id AND json_extract(p.value,'$.Deleted')=0 AND json_extract(p.value,'$.Approved')=1),
                (SELECT COUNT(*) FROM batches WHERE album_id=$id AND json_extract(payload,'$.Status') NOT IN ('Complete','Discarded'))
                """;cmd.Parameters.AddWithValue("$id",albumId);using var reader=cmd.ExecuteReader();reader.Read();return(reader.GetInt32(0),reader.GetInt32(1));
        }
    }
    public void Save(Album value) => Upsert("albums", value.Id, value);
    public void Save(ScanBatch value) => Upsert("batches", value.Id, value, "album_id", value.AlbumId);
    public void Save(Photo value) => Upsert("photos", value.Id, value, "batch_id", value.BatchId);
    private List<T> Read<T>(string sql, string? id = null)
    {
        lock (sync)
        {
            using var cmd = db.CreateCommand(); cmd.CommandText = sql;
            if (id != null) cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader(); var list = new List<T>();
            while (reader.Read()) list.Add(JsonData.Read<T>(reader.GetString(0)));
            return list;
        }
    }
    private void Upsert<T>(string table, string id, T value, string? foreign = null, string? foreignValue = null, SqliteTransaction? transaction = null)
    {
        lock (sync)
        {
            using var cmd = db.CreateCommand(); cmd.Transaction = transaction;
            var key = "id";
            cmd.CommandText = foreign == null
                ? $"INSERT INTO {table} ({key},payload) VALUES ($id,$p) ON CONFLICT({key}) DO UPDATE SET payload=$p"
                : $"INSERT INTO {table} ({key},{foreign},payload) VALUES ($id,$f,$p) ON CONFLICT({key}) DO UPDATE SET payload=$p";
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$p", JsonData.Write(value));
            if (foreign != null) cmd.Parameters.AddWithValue("$f", foreignValue!);
            cmd.ExecuteNonQuery();
        }
    }
    public Album OpenAlbum(string name, string folder)
    {
        name = name.Trim(); if (name.Length == 0) throw new ArgumentException("Enter an album name.");
        folder = Path.GetFullPath(folder.Trim());
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Choose an absolute destination folder.");
        Directory.CreateDirectory(folder);
        lock (sync)
        {
            var existing = Albums().FirstOrDefault(a => string.Equals(a.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            var prefix = Sanitize(name);
            var album = new Album { Name = name, Prefix = prefix, Folder = folder };
            Save(album); return album;
        }
    }
    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var result = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(result)) result = "Album";
        return result[..Math.Min(result.Length, 80)];
    }
    public List<Photo> Reserve(Album album, ScanBatch batch, IEnumerable<Photo> regions, UndoAction? redetection = null)
    {
        lock (sync)
        {
            // Read the current counter under the write transaction, then reconcile filenames.
            using var tx = db.BeginTransaction();
            using (var read = db.CreateCommand())
            {
                read.Transaction = tx; read.CommandText = "SELECT payload FROM albums WHERE id=$id"; read.Parameters.AddWithValue("$id", album.Id);
                if (read.ExecuteScalar() is string current) album.NextSequence = Math.Max(album.NextSequence, JsonData.Read<Album>(current).NextSequence);
            }
            foreach (var path in Directory.Exists(album.Folder)?Directory.EnumerateFiles(album.Folder, "*.jpg"):Enumerable.Empty<string>())
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                if (stem.StartsWith(album.Prefix + "_", StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(stem[(album.Prefix.Length + 1)..], out var seq) && seq < long.MaxValue)
                    album.NextSequence = Math.Max(album.NextSequence, seq + 1);
            }
            var result = regions.ToList();
            var occupied=Batches(album.Id).SelectMany(b=>Photos(b.Id)).Where(p=>!p.Deleted).Select(p=>p.OutputPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var photo in result)
            {
                photo.BatchId = batch.Id;
                do
                {
                    photo.Sequence = album.NextSequence++;
                    photo.OutputPath = Path.Combine(album.Folder, $"{album.Prefix}_{photo.Sequence:D4}.jpg");
                } while (File.Exists(photo.OutputPath) || occupied.Contains(photo.OutputPath));
                occupied.Add(photo.OutputPath);
                Upsert("photos", photo.Id, photo, "batch_id", batch.Id, tx);
            }
            batch.DetectionDone = true;
            batch.Status = redetection == null ? "Processing" : "Review";
            if (redetection != null)
            {
                foreach (var photo in redetection.After.Photos)
                    Upsert("photos", photo.Id, photo, "batch_id", batch.Id, tx);
                redetection.After.Batch = batch;
                redetection.After.Photos.AddRange(result);
                Upsert("undo", redetection.Id, redetection, "album_id", album.Id, tx);
            }
            Upsert("albums", album.Id, album, transaction: tx);
            Upsert("batches", batch.Id, batch, "album_id", album.Id, tx);
            tx.Commit(); return result;
        }
    }
    public long SourceBytes() => Directory.EnumerateFiles(Path.Combine(DataFolder, "sources"), "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
    public void Dispose() => db.Dispose();
    public void Backup(string path)
    {
        lock(sync){using var destination=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.GetFullPath(path)}.ToString());destination.Open();db.BackupDatabase(destination);}
    }
}
