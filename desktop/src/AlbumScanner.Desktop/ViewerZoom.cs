namespace AlbumScanner.Desktop;

public static class ViewerZoom
{
    public const double Minimum=.05;
    public const double Maximum=8;
    public static double Clamp(double value)=>double.IsFinite(value)?Math.Clamp(value,Minimum,Maximum):1;
    public static double Fit(double width,double height,double viewportWidth,double viewportHeight)
        =>width<=0||height<=0||viewportWidth<=0||viewportHeight<=0?1:Math.Min(1,Math.Min(viewportWidth/width,viewportHeight/height));
    // Keep the same image pixel under the pointer, including centered-image padding.
    public static double AnchoredOffset(double offset,double pointer,double viewport,double imagePixels,double oldZoom,double newZoom)
    {
        var oldPadding=Math.Max(0,(viewport-imagePixels*oldZoom)/2);
        var imagePoint=(offset+pointer-oldPadding)/oldZoom;
        var newPadding=Math.Max(0,(viewport-imagePixels*newZoom)/2);
        return Math.Clamp(imagePoint*newZoom+newPadding-pointer,0,Math.Max(0,imagePixels*newZoom-viewport));
    }
}
