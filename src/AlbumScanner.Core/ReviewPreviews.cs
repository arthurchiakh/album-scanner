using System.Security.Cryptography;
using System.Text;
using OpenCvSharp;

namespace AlbumScanner.Core;

// Rotation changes metadata only. This small, unrotated crop is reused by the UI.
public sealed class ReviewPreviews(AlbumStore store) : IDisposable
{
    private Mat? reduced;
    private string? sourcePath;
    private int width, height;
    private double scale;
    public static (int Width,int Height) Dimensions(string path)
    {
        using var input=File.OpenRead(path);
        var frame=System.Windows.Media.Imaging.BitmapDecoder.Create(input,System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,System.Windows.Media.Imaging.BitmapCacheOption.None).Frames[0];
        return(frame.PixelWidth,frame.PixelHeight);
    }
    public void Ensure(ScanBatch batch,Photo photo,bool persist=true)
    {
        var source = photo.SourceFor(batch);
        var size = photo.OriginalJpeg != null ? Dimensions(source) : (batch.Width, batch.Height);
        if (size.Item1 == 0 || size.Item2 == 0)
        {
            size = Dimensions(source);
            (batch.Width, batch.Height) = size;
            if (persist) store.Save(batch);
        }
        PhotoDetector.Validate(photo.Corners, size.Item1, size.Item2);
        var regionKey = (photo.OriginalJpeg ?? "") + JsonData.Write(photo.Corners);
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(regionKey)))[..16];
        var path=Path.Combine(store.DataFolder,"previews",$"{photo.Id}-{key}.jpg");
        var p=photo.Corners;
        var (cropWidth, cropHeight) = PhotoDetector.CropSize(p, size.Item1, size.Item2);
        photo.Width=photo.QuarterTurns%2==0?cropWidth:cropHeight;photo.Height=photo.QuarterTurns%2==0?cropHeight:cropWidth;
        if(!File.Exists(path))
        {
            if(sourcePath!=source || reduced==null)
            {
                Dispose(); using var full=ImageFiles.Read(source, photo.OriginalJpeg != null);width=full.Width;height=full.Height;
                scale=Math.Min(1d,1800d/Math.Max(width,height));reduced=new Mat();Cv2.Resize(full,reduced,new Size(),scale,scale,InterpolationFlags.Area);sourcePath=source;
            }
            var small=new Photo { Corners=p.Select(c=>new PixelPoint(Math.Clamp(c.X*scale,0,reduced!.Width-1),Math.Clamp(c.Y*scale,0,reduced.Height-1))).ToArray() };
            using var crop=PhotoDetector.Crop(reduced!,small);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path,crop.ToBytes(".jpg",new ImageEncodingParam(ImwriteFlags.JpegQuality,85)));
        }
        photo.PreviewPath=path;photo.PreviewKey=key;if(persist)store.Save(photo);
    }
    public void Dispose() { reduced?.Dispose();reduced=null;sourcePath=null; }
}
