using System.IO;
using System.Text.Json;

namespace AlbumScanner.Core;

public enum ScanMode { LoosePhotos, AlbumPage }
public record PixelPoint(double X, double Y);
public sealed class Album
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Family";
    public string Prefix { get; set; } = "Family";
    public string Folder { get; set; } = "";
    public long NextSequence { get; set; } = 1;
    public string? ScannerId { get; set; }
    public int Driver { get; set; } = 1;
    public int Dpi { get; set; } = 600;
    public ScanMode Mode { get; set; }
}
public sealed class ScanBatch
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AlbumId { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public int Dpi { get; set; }
    public ScanMode Mode { get; set; }
    public int? ExpectedCount { get; set; }
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public string Status { get; set; } = "Capturing";
    public bool DetectionDone { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int WorkflowVersion { get; set; }
    public List<string> Reasons { get; set; } = [];
    public List<Photo>? PublishedPhotos { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasFullScan => File.Exists(SourcePath);
}
public sealed class Photo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BatchId { get; set; } = "";
    public long Sequence { get; set; }
    public string OutputPath { get; set; } = "";
    public PixelPoint[] Corners { get; set; } = [];
    public int QuarterTurns { get; set; }
    public List<string> Reasons { get; set; } = [];
    public string OrientationVersion { get; set; } = "manual-review-v1";
    public bool Approved { get; set; }
    public bool Deleted { get; set; }
    public string? Hash { get; set; }
    public string? PendingHash { get; set; }
    public string? PendingPath { get; set; }
    public int Revision { get; set; } = 1;
    public int ExportedRevision { get; set; }
    public int PendingRevision { get; set; }
    public string? PreviewPath { get; set; }
    public string? PreviewKey { get; set; }
    public string? RenameFrom { get; set; }
    public string? OriginalJpeg { get; set; }
    public string SourceFor(ScanBatch batch) => OriginalJpeg ?? batch.SourcePath;
    public int Width { get; set; }
    public int Height { get; set; }
    public override string ToString() => $"{Path.GetFileName(OutputPath)}{(Approved ? "" : " · review")}";
}
public sealed class BatchState
{
    public ScanBatch Batch { get; set; } = new();
    public List<Photo> Photos { get; set; } = [];
}
public sealed class UndoAction
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string AlbumId { get; set; } = "";
    public string Label { get; set; } = "";
    public string Kind { get; set; } = "Edit";
    public BatchState? Before { get; set; }
    public BatchState After { get; set; } = new();
    public bool Undoing { get; set; }
    public Dictionary<string, string> PreviousJpegs { get; set; } = [];
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
}
public static class JsonData
{
    public static string Write<T>(T value) => JsonSerializer.Serialize(value);
    public static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value)!;
}
