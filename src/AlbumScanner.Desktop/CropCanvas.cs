using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AlbumScanner.Core;

namespace AlbumScanner.Desktop;
public sealed class CropCanvas : FrameworkElement
{
    public BitmapSource? Source { get; set; }
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public List<Photo> Photos { get; set; } = [];
    public Photo? Selected { get; set; }
    public bool Editable { get; set; } = true;
    public event Action<Photo>? Selection;
    public event Action<Photo>? Edited;
    private int drag = -1;
    internal const double ImageMargin = 12;
    internal double Scale => FitScale(ActualWidth, ActualHeight);
    internal double FitScale(double width, double height) => Source == null ? 1 : Math.Max(.0001,
        Math.Min(Math.Max(1, width - 2 * ImageMargin) / SourceWidth, Math.Max(1, height - 2 * ImageMargin) / SourceHeight));
    private Point Offset => Source == null ? new() : new((ActualWidth - SourceWidth * Scale) / 2, (ActualHeight - SourceHeight * Scale) / 2);
    private Point Screen(PixelPoint p) => new(Offset.X + p.X*Scale, Offset.Y + p.Y*Scale);
    private PixelPoint Pixel(Point p) => new(Math.Clamp((p.X-Offset.X)/Scale, 0, SourceWidth-1), Math.Clamp((p.Y-Offset.Y)/Scale, 0, SourceHeight-1));
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc); dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Source == null) return;
        dc.DrawImage(Source, new Rect(Offset, new Size(SourceWidth*Scale, SourceHeight*Scale)));
        foreach (var photo in Photos.Where(p => !p.Deleted))
        {
            if (photo.Corners.Length != 4) continue;
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open()) { ctx.BeginFigure(Screen(photo.Corners[0]), true, true); ctx.PolyLineTo(photo.Corners.Skip(1).Select(Screen).ToArray(), true, true); }
            var selected = photo.Id == Selected?.Id;
            dc.DrawGeometry(selected ? new SolidColorBrush(Color.FromArgb(32, 40, 115, 72)) : null, new Pen(selected ? Brushes.LimeGreen : Brushes.Orange, selected ? 2.5 : 1.5), geometry);
            if (selected && Editable) foreach (var p in photo.Corners) dc.DrawEllipse(Brushes.White, new Pen(Brushes.DarkGreen, 2), Screen(p), 6, 6);
        }
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e); if (Source == null || e.ChangedButton != MouseButton.Left) return;
        var point = e.GetPosition(this);
        if (Selected != null && Editable)
            for (var i=0; i<4; i++) if ((Screen(Selected.Corners[i])-point).Length < 14) { drag=i; CaptureMouse(); return; }
        var hit = Photos.LastOrDefault(p => !p.Deleted && Contains(p, point));
        if (hit != null) { Selected=hit; Selection?.Invoke(hit); InvalidateVisual(); }
    }
    private bool Contains(Photo photo, Point point)
    {
        var polygon = new StreamGeometry(); using (var c=polygon.Open()) { c.BeginFigure(Screen(photo.Corners[0]), true, true); c.PolyLineTo(photo.Corners.Skip(1).Select(Screen).ToArray(), true, true); } return polygon.FillContains(point);
    }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (drag>=0 && Selected != null) { Selected.Corners[drag]=Pixel(e.GetPosition(this)); InvalidateVisual(); } }
    protected override void OnMouseUp(MouseButtonEventArgs e) { base.OnMouseUp(e); if (drag<0 || Selected == null) return; drag=-1; ReleaseMouseCapture(); Edited?.Invoke(Selected); }
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo) { base.OnRenderSizeChanged(sizeInfo); InvalidateVisual(); }
}
