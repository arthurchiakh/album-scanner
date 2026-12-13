using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlbumScanner.Core;

namespace AlbumScanner.Desktop;

public sealed class PhotoViewerState
{
    public required string PhotoId { get; init; }
    public required string Name { get; init; }
    public required string ImageKey { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public int QuarterTurns { get; init; }
    public bool CanEdit { get; init; }
    public bool CanUndo { get; init; }
    public bool CanRename { get; init; }
    public required BitmapSource Preview { get; init; }
    public required Func<CancellationToken,BitmapSource> LoadFullImage { get; init; }

    public static BitmapSource LoadUnrotated(ScanBatch batch,Photo photo,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(photo.Approved)
        {
            var frame=MainWindow.LoadBitmap(photo.OutputPath);token.ThrowIfCancellationRequested();return frame;
        }
        using var source=ImageFiles.Read(photo.SourceFor(batch), photo.OriginalJpeg != null);token.ThrowIfCancellationRequested();
        var unrotated=JsonData.Read<Photo>(JsonData.Write(photo));unrotated.QuarterTurns=0;
        using var crop=PhotoDetector.Crop(source,unrotated);token.ThrowIfCancellationRequested();
        var stride=checked((int)crop.Step());
        var bitmap=BitmapSource.Create(crop.Width,crop.Height,96,96,PixelFormats.Bgr24,null,crop.Data,checked(stride*crop.Height),stride);
        bitmap.Freeze();return bitmap;
    }
}
