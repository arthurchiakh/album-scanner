using System.IO;
using AlbumScanner.Core;
using AlbumScanner.Desktop;
using OpenCvSharp;
using Xunit;

namespace AlbumScanner.Tests;
public sealed class ViewerTests
{
    [Fact]public void FitShowsEntirePhotoWithoutUpscaling()
    {
        Assert.Equal(.2,ViewerZoom.Fit(4000,3000,1000,600),6);
        Assert.Equal(1,ViewerZoom.Fit(400,300,1000,600),6);
        Assert.Equal(1,ViewerZoom.Fit(0,300,1000,600),6);
    }
    [Theory][InlineData(.001,.05)][InlineData(40,8)][InlineData(1,1)][InlineData(double.NaN,1)]
    public void ZoomIsBounded(double input,double expected)=>Assert.Equal(expected,ViewerZoom.Clamp(input),6);
    [Fact]public void ZoomKeepsTheSamePixelUnderThePointer()
    {
        var oldOffset=100d;var pointer=200d;var oldZoom=1d;var newZoom=2d;
        var result=ViewerZoom.AnchoredOffset(oldOffset,pointer,400,1000,oldZoom,newZoom);
        Assert.Equal((oldOffset+pointer)/oldZoom,(result+pointer)/newZoom,6);
    }
    [Fact]public void CenteredPreviewZoomsIntoItsCenter()
    {
        Assert.Equal(300,ViewerZoom.AnchoredOffset(0,500,1000,800,.5,2),6);
        Assert.Equal(0,ViewerZoom.AnchoredOffset(300,500,1000,800,2,.5),6);
    }
    [Fact]public void PointerOutsideImageDoesNotCreateNegativeScroll()
    {
        Assert.Equal(0,ViewerZoom.AnchoredOffset(0,0,1000,800,.5,1),6);
        Assert.Equal(600,ViewerZoom.AnchoredOffset(800,900,1000,800,2,2),6);
    }
    [Fact]public void DraftViewerUsesOriginalPixelsWithoutWritingAnAlbumJpeg()
    {
        var folder=Path.Combine(Path.GetTempPath(),"AlbumScannerViewerTests",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        var sourcePath=Path.Combine(folder,"source.png");var output=Path.Combine(folder,"not-exported.jpg");
        try
        {
            using(var source=new Mat(800,1000,MatType.CV_8UC3,new Scalar(30,80,170)))ImageFiles.WritePng(sourcePath,source);
            var batch=new ScanBatch{SourcePath=sourcePath,Dpi=600};var photo=new Photo{OutputPath=output,QuarterTurns=1,Corners=[new(50,50),new(850,50),new(850,650),new(50,650)]};
            var image=PhotoViewerState.LoadUnrotated(batch,photo,default);
            Assert.Equal(800,image.PixelWidth);Assert.Equal(600,image.PixelHeight);Assert.True(image.IsFrozen);Assert.False(File.Exists(output));
            using var canceled=new CancellationTokenSource();canceled.Cancel();Assert.Throws<OperationCanceledException>(()=>PhotoViewerState.LoadUnrotated(batch,photo,canceled.Token));
        }
        finally{if(File.Exists(sourcePath))File.Delete(sourcePath);Directory.Delete(folder);}
    }
}
