using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace AlbumScanner.Core;

public sealed class JpegExporter(AlbumStore store, Func<string, Mat>? sourceReader = null) : IDisposable
{
    private Mat? cachedSource;
    private string? cachedPath;
    private long cachedLength;
    private DateTime cachedWrite;
    // One decoded scan is shared by exports and edits. Never accumulate full scans.
    private Mat Source(string path, bool ignoreOrientation = false)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new IOException("The retained source scan is missing.");
        if (cachedSource != null && cachedPath == file.FullName && cachedLength == file.Length && cachedWrite == file.LastWriteTimeUtc) return cachedSource;
        ReleaseSource();
        var image = sourceReader?.Invoke(path) ?? ImageFiles.Read(path, ignoreOrientation);
        if (image.Empty()) { image.Dispose(); throw new IOException("The retained source scan cannot be read."); }
        cachedSource = image; cachedPath = file.FullName; cachedLength = file.Length; cachedWrite = file.LastWriteTimeUtc;
        return image;
    }
    public (int Width, int Height) SourceDimensions(ScanBatch batch)
    {
        var source = Source(batch.SourcePath); return (source.Width, source.Height);
    }
    public void ValidateRegion(ScanBatch batch, Photo photo)
    {
        var source = Source(photo.SourceFor(batch), photo.OriginalJpeg != null); PhotoDetector.Validate(photo.Corners, source.Width, source.Height);
    }
    public void ReleaseSource() { cachedSource?.Dispose(); cachedSource = null; cachedPath = null; }
    public void Dispose() => ReleaseSource();
    public static string Hash(string path)
    {
        using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input));
    }
    public static bool Matches(string path, string? hash) => hash != null && File.Exists(path) && Hash(path) == hash;
    public static bool Readable(string path)
    {
        using var image = ImageFiles.Read(path); return !image.Empty() && image.Width > 0 && image.Height > 0;
    }
    public void Export(ScanBatch batch, Photo photo)
    {
        Reconcile(photo);
        var source = Source(photo.SourceFor(batch), photo.OriginalJpeg != null);
        using var crop = PhotoDetector.Crop(source, photo);
        // Scanner RGB is treated as sRGB when no calibrated input profile is available.
        // WIC encodes once, with an embedded sRGB profile and the capture resolution.
        var stride = checked((int)crop.Step());
        var bitmap = BitmapSource.Create(crop.Width, crop.Height, batch.Dpi, batch.Dpi, PixelFormats.Bgr24, null,
            crop.Data, checked(stride * crop.Height), stride);
        var frame = BitmapFrame.Create(bitmap, null, null, new System.Collections.ObjectModel.ReadOnlyCollection<ColorContext>([new ColorContext(PixelFormats.Bgr24)]));
        var encoder = new JpegBitmapEncoder { QualityLevel = 95 }; encoder.Frames.Add(frame);
        var staged = Path.Combine(Path.GetDirectoryName(photo.OutputPath)!, $".{photo.Id}.pending.jpg");
        using (var output = new FileStream(staged, FileMode.Create, FileAccess.Write, FileShare.None)) { encoder.Save(output); output.Flush(true); }
        using (var verify = ImageFiles.Read(staged))
            if (verify.Empty() || verify.Width != crop.Width || verify.Height != crop.Height) throw new IOException("JPEG verification failed. The source has been retained.");
        photo.PendingPath = staged; photo.PendingHash = Hash(staged); photo.PendingRevision = photo.Revision; photo.Width = crop.Width; photo.Height = crop.Height;
        store.Save(photo); // Persist intent before the filesystem move.
        Reconcile(photo);
    }
    public void Reconcile(Photo photo)
    {
        if (photo.PendingHash == null || photo.PendingPath == null) return;
        if (Matches(photo.OutputPath, photo.PendingHash)) { Finish(photo); return; }
        if (!Matches(photo.PendingPath, photo.PendingHash)) throw new IOException("A pending JPEG is missing or changed. The source is retained for recovery.");
        if (File.Exists(photo.OutputPath))
        {
            if (!Matches(photo.OutputPath, photo.Hash)) throw new IOException($"The file {Path.GetFileName(photo.OutputPath)} belongs to another export or was changed externally. It was not overwritten.");
            // Replace only our verified previous output, preserving the assigned name.
            try { File.Move(photo.PendingPath, photo.OutputPath, true); }
            catch (UnauthorizedAccessException ex)
            {
                throw new IOException($"Could not replace “{Path.GetFileName(photo.OutputPath)}”. Close it in other apps, then use Retry pending work.", ex);
            }
        }
        else File.Move(photo.PendingPath, photo.OutputPath, false);
        if (!Matches(photo.OutputPath, photo.PendingHash) || !Readable(photo.OutputPath)) throw new IOException("The saved JPEG could not be verified.");
        Finish(photo);
    }
    private void Finish(Photo photo)
    {
        var staged = photo.PendingPath;
        photo.Hash = photo.PendingHash; photo.ExportedRevision = photo.PendingRevision; photo.PendingHash = null; photo.PendingPath = null; store.Save(photo);
        if (staged != null && File.Exists(staged) && Matches(staged, photo.Hash)) File.Delete(staged);
    }
}
