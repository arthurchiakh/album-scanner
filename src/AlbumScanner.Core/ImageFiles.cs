using OpenCvSharp;

namespace AlbumScanner.Core;
// OpenCV's native Windows filename API uses the active ANSI code page.
// Managed file I/O preserves album names and paths in every Windows language.
public static class ImageFiles
{
    public static Mat Read(string path, bool ignoreOrientation = false) => Cv2.ImDecode(File.ReadAllBytes(path),
        ignoreOrientation ? ImreadModes.Color | ImreadModes.IgnoreOrientation : ImreadModes.Color);
    public static void WritePng(string path, Mat image)
    {
        var bytes = image.ToBytes(".png");
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes); output.Flush(true);
    }
}
