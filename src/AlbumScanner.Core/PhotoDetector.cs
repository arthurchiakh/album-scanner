using OpenCvSharp;

namespace AlbumScanner.Core;

public interface IOrientationService
{
    string Version { get; }
    List<string> Evaluate();
}
// A classifier must pass a real-photo pilot before automatic rotations are enabled.
public sealed class ConservativeOrientationService : IOrientationService
{
    public string Version => "manual-review-v1";
    public List<string> Evaluate() => ["Upright orientation needs confirmation; automatic orientation has not been validated."];
}
public sealed class PhotoDetector(IOrientationService orientation, Action<string>? diagnostic = null)
{
    public List<Photo> Detect(string path, int dpi, ScanMode mode)
    {
        using var source = ImageFiles.Read(path);
        if (source.Empty()) throw new InvalidDataException("The source scan cannot be read.");
        var scale = Math.Min(1d, 1800d / Math.Max(source.Width, source.Height));
        using var small = new Mat(); Cv2.Resize(source, small, new Size(), scale, scale, InterpolationFlags.Area);
        var candidates = new List<(Point2f[] corners, double area, double support, bool split)>();
        // Contrast with the outer bed background complements edge-only detection.
        var samples = new List<Vec3b>();
        for (var y=3; y<small.Height; y+=12)
            for (var x=3; x<small.Width; x+=12) samples.Add(small.At<Vec3b>(y,x));
        // A photo can cover the origin or the far edge. A modal color is more robust
        // than an edge median when those edges contain the photographs themselves.
        if (samples.Count == 0) return [];
        var separated = mode == ScanMode.AlbumPage ? FindPageGaps() : [];
        // The scanner frame can connect otherwise separate prints along a bed edge.
        // Ignore that narrow connector during analysis, then preserve captured margins.
        const int frame=5;

        var selected = new List<(Point2f[] corners, double area, double support, bool split)>();
        if (separated.Count > 1) selected.AddRange(separated);
        else
        {
            using var gray = new Mat(); Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            using var blurred = new Mat(); Cv2.GaussianBlur(gray, blurred, new Size(5, 5), 0);
            using var edges = new Mat(); Cv2.Canny(blurred, edges, 25, 80);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
            Cv2.MorphologyEx(edges, edges, MorphTypes.Close, kernel);
            Collect(edges, "edges");
            var dominant = samples.GroupBy(v => (v.Item0 / 16, v.Item1 / 16, v.Item2 / 16)).MaxBy(g => g.Count())!;
            var background = new Scalar(dominant.Average(v => (double)v.Item0), dominant.Average(v => (double)v.Item1), dominant.Average(v => (double)v.Item2));
            diagnostic?.Invoke($"Background BGR: {background.Val0:F0},{background.Val1:F0},{background.Val2:F0}");
            using var difference = new Mat(); Cv2.Absdiff(small, background, difference);
            using var diffGray = new Mat(); Cv2.CvtColor(difference, diffGray, ColorConversionCodes.BGR2GRAY);
            using var mask = new Mat(); Cv2.Threshold(diffGray, mask, 24, 255, ThresholdTypes.Binary);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel, iterations: 2);
            Cv2.Rectangle(mask,new Rect(0,0,mask.Width,frame),Scalar.Black,-1);
            Cv2.Rectangle(mask,new Rect(0,mask.Height-frame,mask.Width,frame),Scalar.Black,-1);
            Cv2.Rectangle(mask,new Rect(0,0,frame,mask.Height),Scalar.Black,-1);
            Cv2.Rectangle(mask,new Rect(mask.Width-frame,0,frame,mask.Height),Scalar.Black,-1);
            Collect(mask, "background");
            foreach (var item in candidates.OrderByDescending(c => c.area))
            {
                var box = Cv2.BoundingRect(item.corners);
                if (selected.Any(s => Overlap(box, Cv2.BoundingRect(s.corners)) > .5)) continue;
                selected.Add(item);
            }
        }
        var photos = new List<Photo>();
        foreach (var candidate in selected)
        {
            var ordered = Order(candidate.corners).Select(p => new PixelPoint(p.X / scale, p.Y / scale)).ToArray();
            var reasons = orientation.Evaluate();
            if (candidate.split) reasons.Add("Separated a suspected merged group using a background gap; check the inner photo edges.");
            if (candidate.support < .83) reasons.Add("Weak or incomplete photo boundaries; check all four corners.");
            if (ordered.Any(p => p.X < 8 / scale || p.Y < 8 / scale || p.X > source.Width - 8 / scale || p.Y > source.Height - 8 / scale))
                reasons.Add("This region touches the scan edge; photo margins may be missing.");
            ordered = ordered.Select(p => new PixelPoint(
                p.X < (frame+2)/scale ? 0 : p.X > source.Width-(frame+2)/scale ? source.Width-1 : p.X,
                p.Y < (frame+2)/scale ? 0 : p.Y > source.Height-(frame+2)/scale ? source.Height-1 : p.Y)).ToArray();
            if (mode == ScanMode.LoosePhotos)
            {
                var widths = new[] { Distance(ordered[0], ordered[1]), Distance(ordered[1], ordered[2]) }.Order().ToArray();
                if (Math.Abs(widths[0] / dpi - 4) > .65 || Math.Abs(widths[1] / dpi - 6) > .8)
                    reasons.Add("Region size differs from a 4R print; check for a merged or partial photo.");
            }
            photos.Add(new Photo { Corners = ordered, Reasons = reasons, OrientationVersion = orientation.Version });
        }
        // Group nearby top edges into rows before ordering from left to right.
        return photos.OrderBy(p => Math.Round(p.Corners.Min(c => c.Y) / (dpi * .4))).ThenBy(p => p.Corners.Min(c => c.X)).ToList();

        List<(Point2f[] Corners, double Area, double Support, bool Split)> FindPageGaps()
        {
            // With densely packed prints, the most common color may belong to a photo.
            // Use the light bed or paper color for this pass, before closing can bridge narrow gaps.
            var paper = samples.Where(p => Math.Min(p.Item0, Math.Min(p.Item1, p.Item2)) >= 220)
                .GroupBy(p => (p.Item0 / 8, p.Item1 / 8, p.Item2 / 8)).MaxBy(group => group.Count());
            if (paper == null || paper.Count() < samples.Count * .02) return [];
            var paperColor = new Scalar(paper.Average(p => (double)p.Item0), paper.Average(p => (double)p.Item1), paper.Average(p => (double)p.Item2));
            using var colorDistance = new Mat();
            using var intensityDistance = new Mat();
            using var foreground = new Mat();
            Cv2.Absdiff(small, paperColor, colorDistance);
            Cv2.CvtColor(colorDistance, intensityDistance, ColorConversionCodes.BGR2GRAY);
            Cv2.Threshold(intensityDistance, foreground, 26, 1, ThresholdTypes.Binary);
            using var sums = new Mat();
            Cv2.Integral(foreground, sums, MatType.CV_32S);
            var minimumSide = Math.Max(30, (int)(dpi * scale));
            var minimumGap = Math.Max(1, (int)Math.Round(dpi * scale * .015));
            var remainingRegions = 96;
            var regions = Divide(new Rect(0, 0, small.Width, small.Height), 0);
            return regions?.Select(Refine).ToList() ?? [];

            (Point2f[] Corners, double Area, double Support, bool Split) Refine(Rect region)
            {
                var area = (double)region.Width * region.Height;
                using var cropMask = new Mat(foreground, region);
                Cv2.FindContours(cropMask, out Point[][] contours, out _, RetrievalModes.External,
                    ContourApproximationModes.ApproxSimple, offset: new Point(region.X, region.Y));
                var contour = contours.MaxBy(points => Math.Abs(Cv2.ContourArea(points)));
                if (contour != null)
                {
                    var quad = Cv2.ApproxPolyDP(contour, .015 * Cv2.ArcLength(contour, true), true);
                    if (quad.Length == 4 && Cv2.IsContourConvex(quad) && Math.Abs(Cv2.ContourArea(quad)) >= area * .85)
                        return (quad.Select(p => new Point2f(p.X, p.Y)).ToArray(), area, Count(region) / area, true);
                }
                Point2f[] corners = [new(region.X, region.Y), new(region.Right - 1, region.Y),
                    new(region.Right - 1, region.Bottom - 1), new(region.X, region.Bottom - 1)];
                return (corners, area, Count(region) / area, true);
            }

            int Count(Rect rect) => sums.At<int>(rect.Bottom, rect.Right) - sums.At<int>(rect.Y, rect.Right)
                - sums.At<int>(rect.Bottom, rect.X) + sums.At<int>(rect.Y, rect.X);

            List<Rect>? Divide(Rect region, int depth)
            {
                if (--remainingRegions < 0) return null;
                double Foreground(int index, bool columns) => columns
                    ? Count(new Rect(index, region.Y, 1, region.Height)) / (double)region.Height
                    : Count(new Rect(region.X, index, region.Width, 1)) / (double)region.Width;
                bool Blank(int index, bool columns) => Foreground(index, columns) <= .04;

                while (region.Width >= minimumSide && Blank(region.X, true)) { region.X++; region.Width--; }
                while (region.Width >= minimumSide && Blank(region.Right - 1, true)) region.Width--;
                while (region.Height >= minimumSide && Blank(region.Y, false)) { region.Y++; region.Height--; }
                while (region.Height >= minimumSide && Blank(region.Bottom - 1, false)) region.Height--;
                if (region.Width < minimumSide || region.Height < minimumSide) return null;

                if (depth < 8)
                {
                    var gaps = FindGaps(true, .04).Concat(FindGaps(false, .04))
                        .OrderByDescending(g => g.End - g.Start)
                        .Concat(FindGaps(true, .17)).Concat(FindGaps(false, .17));
                    foreach (var (columns, start, end) in gaps)
                    {
                        var first = columns ? new Rect(region.X, region.Y, start - region.X, region.Height)
                            : new Rect(region.X, region.Y, region.Width, start - region.Y);
                        var second = columns ? new Rect(end, region.Y, region.Right - end, region.Height)
                            : new Rect(region.X, end, region.Width, region.Bottom - end);
                        var left = Divide(first, depth + 1);
                        if (left == null) continue;
                        var right = Divide(second, depth + 1);
                        if (right == null) continue;
                        left.AddRange(right);
                        return left;
                    }
                }
                return Count(region) >= (double)region.Width * region.Height * .7 ? [region] : null;

                IEnumerable<(bool Columns, int Start, int End)> FindGaps(bool columns, double threshold)
                {
                    var first = (columns ? region.X : region.Y) + minimumSide;
                    var last = (columns ? region.Right : region.Bottom) - minimumSide;
                    for (var start = first; start < last; start++)
                    {
                        if (Foreground(start, columns) > threshold) continue;
                        var end = start + 1;
                        while (end < last && Foreground(end, columns) <= threshold) end++;
                        var margin = Math.Max(3, (int)Math.Round(dpi * scale * .15));
                        if (end - start >= minimumGap && (threshold <= .04 ||
                            (Foreground(start - margin, columns) >= .35 && Foreground(end + margin, columns) >= .35)))
                            yield return (columns, start, end);
                        start = end;
                    }
                }
            }
        }

        void Collect(Mat binary, string method)
        {
            Cv2.FindContours(binary, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                var area = Math.Abs(Cv2.ContourArea(contour));
                if (diagnostic != null && area > Math.Pow(dpi*scale,2)*.5)
                {
                    var box=Cv2.BoundingRect(contour); var bounds=Cv2.MinAreaRect(contour);
                    diagnostic($"{method}: box {box.X/scale:F0},{box.Y/scale:F0} {box.Width/scale:F0}x{box.Height/scale:F0}; area={area/(dpi*scale*dpi*scale):F2} sq.in; fill={area/(bounds.Size.Width*bounds.Size.Height):F3}");
                }
                var minimum = Math.Pow(dpi * scale, 2) * (mode == ScanMode.LoosePhotos ? 5 : .6);
                if (area < minimum || area > small.Width * small.Height * .94) continue;
                var rect = Cv2.MinAreaRect(contour);
                var rectArea = rect.Size.Width * rect.Size.Height;
                if (rectArea <= 0 || area / rectArea < .65 || Math.Min(rect.Size.Width, rect.Size.Height) < 30) continue;
                if (mode==ScanMode.LoosePhotos && method=="background")
                {
                    var box=Cv2.BoundingRect(contour);
                    if (box.Width/(dpi*scale)>7 && box.Height/(dpi*scale)>5)
                    {
                        var values=Enumerable.Range(box.X+box.Width*3/10,box.Width*4/10).Select(x=>
                        {
                            double total=0; int count=0;
                            for(var y=box.Y+box.Height/10;y<box.Bottom-box.Height/10;y+=3) { total+=binary.At<byte>(y,x)>0 ? 1 : 0; count++; }
                            return (X:x, Value:total/Math.Max(1,count));
                        }).ToList();
                        var valley=values.MinBy(v=>v.Value);
                        diagnostic?.Invoke($"Merge gap: x={valley.X/scale:F0}, foreground fraction={valley.Value:F3}");
                        var gaps=new List<(int Start,int End)>(); int? start=null;
                        foreach(var value in values)
                        {
                            if(value.Value<.15) start??=value.X;
                            else if(start!=null) { gaps.Add((start.Value,value.X)); start=null; }
                        }
                        if(start!=null) gaps.Add((start.Value,values[^1].X+1));
                        var gap=gaps.OrderByDescending(g=>g.End-g.Start).FirstOrDefault();
                        if(gap.End-gap.Start>=Math.Max(3,dpi*scale*.015))
                        {
                            var children=new List<(Point2f[] corners,double area,double support,bool split)>();
                            foreach(var part in new[]{new Rect(box.X,box.Y,gap.Start-box.X,box.Height),new Rect(gap.End,box.Y,box.Right-gap.End,box.Height)})
                            {
                                using var roi=new Mat(binary,part);
                                Cv2.FindContours(roi,out Point[][] parts,out _,RetrievalModes.External,ContourApproximationModes.ApproxSimple,offset:new Point(part.X,part.Y));
                                var child=parts.MaxBy(p=>Math.Abs(Cv2.ContourArea(p)));
                                if(child==null) continue;
                                var childArea=Math.Abs(Cv2.ContourArea(child)); var childRect=Cv2.MinAreaRect(child);
                                var fill=childArea/(childRect.Size.Width*childRect.Size.Height);
                                var shortSide=Math.Min(childRect.Size.Width,childRect.Size.Height)/(dpi*scale);
                                var longSide=Math.Max(childRect.Size.Width,childRect.Size.Height)/(dpi*scale);
                                if(childArea<minimum || fill<.65 || Math.Abs(shortSide-4)>.85 || Math.Abs(longSide-6)>.85) continue;
                                var quad=Cv2.ApproxPolyDP(child,.025*Cv2.ArcLength(child,true),true);
                                children.Add((quad.Length==4 && Cv2.IsContourConvex(quad) ? quad.Select(p=>new Point2f(p.X,p.Y)).ToArray() : childRect.Points(),childArea,fill,true));
                            }
                            if(children.Count==2) { candidates.AddRange(children); continue; }
                        }
                    }
                }
                var approx = Cv2.ApproxPolyDP(contour, .025 * Cv2.ArcLength(contour, true), true);
                Point2f[] corners = approx.Length == 4 && Cv2.IsContourConvex(approx)
                    ? approx.Select(p => new Point2f(p.X, p.Y)).ToArray() : rect.Points();
                candidates.Add((corners, area, area / rectArea, false));
            }
        }
    }
    private static double Overlap(Rect a, Rect b) { var c = a.Intersect(b); return (double)c.Width * c.Height / Math.Min((double)a.Width * a.Height, (double)b.Width * b.Height); }
    public static double Distance(PixelPoint a, PixelPoint b) => Math.Sqrt(Math.Pow(a.X-b.X, 2) + Math.Pow(a.Y-b.Y, 2));
    public static Point2f[] Order(Point2f[] points)
    {
        var center = new Point2f(points.Average(p => p.X), points.Average(p => p.Y));
        var sorted = points.OrderBy(p => Math.Atan2(p.Y-center.Y, p.X-center.X)).ToArray();
        var start = Array.IndexOf(sorted, sorted.MinBy(p => p.X + p.Y));
        return Enumerable.Range(0, 4).Select(i => sorted[(start+i)%4]).ToArray();
    }
    public static void Validate(PixelPoint[] corners, int width, int height)
    {
        if (corners.Length != 4 || corners.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X < 0 || p.Y < 0 || p.X >= width || p.Y >= height))
            throw new ArgumentException("Place all four corners inside the source scan.");
        var points = corners.Select(p => new Point2f((float)p.X, (float)p.Y)).ToArray();
        if (!Cv2.IsContourConvex(points) || Math.Abs(Cv2.ContourArea(points)) < 100)
            throw new ArgumentException("Corners must form a non-crossing rectangle with a usable area.");
    }
    public static Mat Crop(Mat source, Photo photo)
    {
        Validate(photo.Corners, source.Width, source.Height);
        var p = photo.Corners;
        var (width, height) = CropSize(p, source.Width, source.Height);
        if (width < 10 || height < 10 || (long)width * height > 200_000_000) throw new ArgumentException("Crop dimensions are outside the supported range.");
        var crop = new Mat();
        if (width == source.Width && height == source.Height && p.SequenceEqual(FullFrame(width, height)))
            source.CopyTo(crop);
        else
        {
            var from = p.Select(v => new Point2f((float)v.X, (float)v.Y)).ToArray();
            Point2f[] to = [new(0,0), new(width-1,0), new(width-1,height-1), new(0,height-1)];
            using var transform = Cv2.GetPerspectiveTransform(from, to);
            Cv2.WarpPerspective(source, crop, transform, new Size(width, height), InterpolationFlags.Cubic, BorderTypes.Replicate);
        }
        switch (((photo.QuarterTurns % 4) + 4) % 4)
        {
            case 1: Cv2.Rotate(crop, crop, RotateFlags.Rotate90Clockwise); break;
            case 2: Cv2.Rotate(crop, crop, RotateFlags.Rotate180); break;
            case 3: Cv2.Rotate(crop, crop, RotateFlags.Rotate90Counterclockwise); break;
        }
        return crop;
    }
    public static PixelPoint[] FullFrame(int width, int height) =>
        [new(0, 0), new(width - 1, 0), new(width - 1, height - 1), new(0, height - 1)];

    public static (int Width, int Height) CropSize(PixelPoint[] corners, int sourceWidth, int sourceHeight)
    {
        if (corners.SequenceEqual(FullFrame(sourceWidth, sourceHeight))) return (sourceWidth, sourceHeight);
        return ((int)Math.Round(Math.Max(Distance(corners[0], corners[1]), Distance(corners[3], corners[2]))),
            (int)Math.Round(Math.Max(Distance(corners[0], corners[3]), Distance(corners[1], corners[2]))));
    }
}
