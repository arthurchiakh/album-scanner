using System.IO;
using AlbumScanner.Core;
using NAPS2.Scan;
using OpenCvSharp;
using Xunit;

namespace AlbumScanner.Tests;
public sealed class PipelineTests : IDisposable
{
    private readonly string folder=Path.Combine(Path.GetTempPath(),"AlbumScannerTests",Guid.NewGuid().ToString("N"));
    private readonly AlbumStore store;
    private readonly ScanEngine engine;
    private readonly FakeScanner scanner=new();
    private readonly Album album;
    public PipelineTests(){store=new(Path.Combine(folder,"state"));engine=new(store,scanner);album=store.OpenAlbum("Family: 旅行",Path.Combine(folder,"output"));album.Dpi=100;store.Save(album);}
    private string Fixture(bool blank=false)
    {
        var path=Path.Combine(folder,Guid.NewGuid().ToString("N")+".png");using var image=new Mat(1169,850,MatType.CV_8UC3,Scalar.White);
        if(!blank){Cv2.Rectangle(image,new Rect(15,15,400,600),new Scalar(80,130,175),-1);Cv2.Rectangle(image,new Rect(435,15,400,600),new Scalar(175,110,65),-1);Cv2.Rectangle(image,new Rect(125,650,600,400),new Scalar(100,170,115),-1);}
        ImageFiles.WritePng(path,image);return path;
    }
    private Task<ScanBatch> Import()=>engine.Import(album,Fixture(),default);
    private Photo First(ScanBatch b)=>store.Photos(b.Id).First(p=>!p.Deleted);
    [Fact] public void DetectsThreePrintsAndFlagsOrientation()
    {
        var photos=new PhotoDetector(new ConservativeOrientationService()).Detect(Fixture(),100,ScanMode.LoosePhotos);
        Assert.Equal(3,photos.Count);Assert.All(photos,p=>Assert.Contains(p.Reasons,r=>r.Contains("orientation")));Assert.True(photos[0].Corners[0].X<photos[1].Corners[0].X);
    }
    [Fact] public void SplitsFrameConnectedPrintsAndClipsCorners()
    {
        var path=Path.Combine(folder,"frame.png");using(var image=new Mat(1169,850,MatType.CV_8UC3,Scalar.White))
        {Cv2.Rectangle(image,new Rect(0,0,600,400),new Scalar(80,130,175),-1);Cv2.Rectangle(image,new Rect(0,580,400,589),new Scalar(175,110,65),-1);Cv2.Rectangle(image,new Rect(450,580,400,589),new Scalar(100,170,115),-1);Cv2.Rectangle(image,new Rect(0,1155,850,14),Scalar.Black,-1);ImageFiles.WritePng(path,image);}
        var photos=new PhotoDetector(new ConservativeOrientationService()).Detect(path,100,ScanMode.LoosePhotos);Assert.Equal(3,photos.Count);Assert.All(photos,p=>PhotoDetector.Validate(p.Corners,850,1169));Assert.Equal(2,photos.Count(p=>p.Reasons.Any(r=>r.Contains("merged group"))));
    }
    [Fact] public void StraightensTiltedPrintAtOriginalResolution()
    {
        var path=Path.Combine(folder,"tilted.png");using(var image=new Mat(1169,850,MatType.CV_8UC3,Scalar.White)){var rect=new RotatedRect(new Point2f(425,550),new Size2f(400,600),12);Cv2.FillConvexPoly(image,rect.Points().Select(p=>new Point((int)p.X,(int)p.Y)),new Scalar(80,130,175));ImageFiles.WritePng(path,image);}
        var photo=Assert.Single(new PhotoDetector(new ConservativeOrientationService()).Detect(path,100,ScanMode.AlbumPage));using var source=ImageFiles.Read(path);using var crop=PhotoDetector.Crop(source,photo);Assert.InRange(crop.Width,394,406);Assert.InRange(crop.Height,594,606);
    }
    private (string Path, Rect[] Prints) FivePrintFixture()
    {
        var path = Path.Combine(folder, "five-prints.png");
        using var image = new Mat(1169, 850, MatType.CV_8UC3, Scalar.White);
        Rect[] prints = [new(0, 0, 503, 355), new(506, 0, 344, 504), new(0, 415, 503, 349),
            new(506, 675, 344, 494), new(0, 827, 503, 342)];
        foreach (var rect in prints)
            Cv2.Rectangle(image, rect, new Scalar(70, 40, 36), -1);
        // A scan frame bridges the seam, but most of the seam remains visible.
        Cv2.Rectangle(image, new Rect(503, 0, 3, 64), new Scalar(70, 40, 36), -1);
        ImageFiles.WritePng(path, image);
        return (path, prints);
    }
    [Fact]
    public void AlbumPageSeparatesFiveTightlyPackedPrintsWithStaggeredGaps()
    {
        var (path, prints) = FivePrintFixture();
        var found = new PhotoDetector(new ConservativeOrientationService()).Detect(path, 100, ScanMode.AlbumPage);
        Assert.Equal(prints.Length, found.Count);
        foreach (var rect in prints)
        {
            var photo = Assert.Single(found, p => Math.Abs(p.Corners.Min(c => c.X) - rect.X) <= 5
                && Math.Abs(p.Corners.Min(c => c.Y) - rect.Y) <= 5);
            Assert.InRange(photo.Corners.Max(c => c.X), rect.Right - 6, rect.Right + 5);
            Assert.InRange(photo.Corners.Max(c => c.Y), rect.Bottom - 6, rect.Bottom + 5);
        }
    }
    [Fact]
    public async Task FindingEdgesReplacesMergedCropsAndUndoRestoresThem()
    {
        var (path, _) = FivePrintFixture();
        album.Mode = ScanMode.AlbumPage;
        var batch = await engine.Import(album, path, default);
        var old = store.Snapshot(batch);
        var middle = old.Photos.Single(p => p.Corners.Min(c => c.Y) == 415);
        old.Photos = [
            new Photo { BatchId = batch.Id, Corners = [new(0,0),new(849,0),new(849,503),new(0,503)] },
            middle,
            new Photo { BatchId = batch.Id, Corners = [new(0,674),new(849,674),new(849,1168),new(0,1168)] }
        ];
        store.CommitState(old);
        engine.RefreshDetection(album, batch);
        var active = store.Photos(batch.Id).Where(p => !p.Deleted).ToList();
        Assert.Equal(5, active.Count);
        Assert.Contains(active, p => p.Id == middle.Id && p.OutputPath == middle.OutputPath);
        Assert.Empty(Directory.GetFiles(album.Folder));
        engine.Undo(album.Id);
        Assert.Equal(old.Photos.Select(p => p.Id).Order(), store.Photos(batch.Id).Select(p => p.Id).Order());
    }
    [Fact] public async Task DraftsAndEditsNeverWriteAlbumFiles()
    {
        var batch=await Import();var photo=First(batch);Assert.Equal(3,store.Photos(batch.Id).Count);Assert.Empty(Directory.GetFiles(album.Folder));
        Assert.All(store.Photos(batch.Id),p=>{Assert.Null(p.Hash);Assert.True(File.Exists(p.PreviewPath));Assert.False(File.Exists(p.OutputPath));});
        engine.Rotate(batch,photo.Id,1);engine.Rename(batch,photo.Id,"Holiday");photo=First(batch);photo.Corners[0]=new(20,20);engine.Edit(batch,photo);
        Assert.Empty(Directory.GetFiles(album.Folder));Assert.True(File.Exists(batch.SourcePath));
    }
    [Fact] public async Task RapidLeftRightAndHalfTurnAreUndoableWithoutReencoding()
    {
        var batch=await Import();var photo=First(batch);var path=photo.PreviewPath!;var stamp=File.GetLastWriteTimeUtc(path);var hash=JpegExporter.Hash(path);
        engine.Rotate(batch,photo.Id,1);engine.Rotate(batch,photo.Id,1);Assert.Equal(2,First(batch).QuarterTurns);
        engine.Undo(album.Id);Assert.Equal(1,First(batch).QuarterTurns);engine.Rotate(batch,photo.Id,-1);Assert.Equal(0,First(batch).QuarterTurns);
        engine.Rotate(batch,photo.Id,2);Assert.Equal(2,First(batch).QuarterTurns);Assert.Equal(hash,JpegExporter.Hash(path));Assert.Equal(stamp,File.GetLastWriteTimeUtc(path));Assert.Empty(Directory.GetFiles(album.Folder));
    }
    [Fact] public async Task CropUndoRestoresExactCorners()
    {
        var batch=await Import();var photo=First(batch);var before=JsonData.Write(photo.Corners);photo.Corners[0]=new(20,20);engine.Edit(batch,photo);Assert.NotEqual(before,JsonData.Write(First(batch).Corners));engine.Undo(album.Id);Assert.Equal(before,JsonData.Write(First(batch).Corners));
    }
    [Fact] public async Task RenameAndUndoReserveNamesBeforeConfirmation()
    {
        var batch=await Import();var original=First(batch).OutputPath;var id=First(batch).Id;engine.Rename(batch,id,"旅行 holiday.jpg");Assert.EndsWith("旅行 holiday.jpg",First(batch).OutputPath);Assert.Empty(Directory.GetFiles(album.Folder));engine.Undo(album.Id);Assert.Equal(original,First(batch).OutputPath);
    }
    [Theory][InlineData("../escape")][InlineData("CON")][InlineData("photo?")][InlineData("trailing.")][InlineData("")]
    public void InvalidRenameIsRejected(string name)=>Assert.Throws<ArgumentException>(()=>ScanEngine.PhotoFilename(name));
    [Fact] public async Task RenameCannotCollideWithAnotherDraftOrExistingFile()
    {
        var batch=await Import();var photos=store.Photos(batch.Id);Assert.Throws<IOException>(()=>engine.Rename(batch,photos[1].Id,Path.GetFileNameWithoutExtension(photos[0].OutputPath)));
        File.WriteAllText(Path.Combine(album.Folder,"external.jpg"),"unrelated");Assert.Throws<IOException>(()=>engine.Rename(batch,photos[0].Id,"external"));Assert.Equal("unrelated",File.ReadAllText(Path.Combine(album.Folder,"external.jpg")));
    }
    [Fact] public async Task RemoveAndUndoRestoreWithoutRenumbering()
    {
        var batch=await Import();var photos=store.Photos(batch.Id);engine.Remove(batch,photos[1]);Assert.Equal(2,store.Photos(batch.Id).Count(p=>!p.Deleted));Assert.Equal(3,store.Photos(batch.Id).Last().Sequence);engine.Undo(album.Id);Assert.Equal(3,store.Photos(batch.Id).Count(p=>!p.Deleted));
    }
    [Fact] public async Task DiscardIsHiddenEverywhereAndUndoRestoresIt()
    {
        var batch=await Import();engine.Discard(batch);Assert.Empty(store.Batches(album.Id));Assert.Equal((0,0),store.Counts(album.Id));Assert.True(File.Exists(batch.SourcePath));engine.Undo(album.Id);Assert.Equal(batch.Id,Assert.Single(store.Batches(album.Id)).Id);Assert.Equal((0,1),store.Counts(album.Id));Assert.Equal(3,store.Photos(batch.Id).Count);
    }
    [Fact] public async Task DiscardCleanupRemovesSourceAndMetadataWhenUndoHistoryEnds()
    {
        var batch=await Import();var preview=First(batch).PreviewPath;engine.Discard(batch);engine.ClearHistory();Assert.Empty(store.Batches(album.Id,true));Assert.False(File.Exists(batch.SourcePath));Assert.False(File.Exists(preview));Assert.Empty(Directory.GetFiles(album.Folder));
    }
    [Fact] public async Task ConfirmationExportsReadableJpegsAndCanBeUndone()
    {
        var batch=await Import();engine.Rename(batch,First(batch).Id,"旅行 holiday");engine.Rotate(batch,First(batch).Id,1);engine.ApproveBatch(batch);
        Assert.Equal(3,Directory.GetFiles(album.Folder,"*.jpg").Length);Assert.Equal((3,0),store.Counts(album.Id));Assert.All(store.Photos(batch.Id),p=>{Assert.True(p.Approved);Assert.True(JpegExporter.Matches(p.OutputPath,p.Hash));Assert.True(JpegExporter.Readable(p.OutputPath));});
        Assert.True(File.Exists(batch.SourcePath));engine.Undo(album.Id);Assert.Empty(Directory.GetFiles(album.Folder));Assert.Equal((0,1),store.Counts(album.Id));Assert.True(File.Exists(batch.SourcePath));Assert.Equal(1,First(batch).QuarterTurns);
        engine.ApproveBatch(store.Batch(batch.Id));engine.ClearHistory();Assert.True(File.Exists(batch.SourcePath));Assert.Equal(3,Directory.GetFiles(album.Folder,"*.jpg").Length);
    }
    [Fact] public async Task ConfirmedRenameAndUndoMoveTheActualFile()
    {
        var batch=await Import();engine.ApproveBatch(batch);var original=First(batch).OutputPath;engine.Rename(batch,First(batch).Id,"New name");var renamed=First(batch);Assert.True(File.Exists(renamed.OutputPath));Assert.False(File.Exists(original));engine.Undo(album.Id);Assert.True(File.Exists(original));Assert.False(File.Exists(renamed.OutputPath));
    }
    [Fact]
    public async Task CompletedBatchResumesAfterRestartAndUpdatesOnlyEditedJpeg()
    {
        var batch = await Import();
        engine.ApproveBatch(batch);
        engine.ClearHistory();
        var published = store.Photos(batch.Id);
        var timestamps = published.ToDictionary(p => p.Id, p => File.GetLastWriteTimeUtc(p.OutputPath));
        Assert.True(File.Exists(batch.SourcePath));

        using var reopened = new AlbumStore(store.DataFolder);
        using var editor = new ScanEngine(reopened, scanner);
        var draft = editor.ResumeEditing(reopened.Batch(batch.Id));
        var photo = reopened.Photos(batch.Id).First();
        photo.Corners[0] = new PixelPoint(30, 30);
        editor.Edit(draft, photo);
        editor.Rotate(draft, photo.Id, 1);
        Assert.Equal((3, 1), reopened.Counts(album.Id));
        Assert.All(published, p => Assert.True(JpegExporter.Matches(p.OutputPath, p.Hash)));
        editor.ClearHistory();
        await editor.Recover(album);

        editor.ApproveBatch(reopened.Batch(batch.Id));
        var revised = reopened.Photos(batch.Id);
        Assert.Equal("Complete", reopened.Batch(batch.Id).Status);
        Assert.Equal((3, 0), reopened.Counts(album.Id));
        Assert.Equal(published.Select(p => p.OutputPath), revised.Select(p => p.OutputPath));
        Assert.NotEqual(published[0].Hash, revised[0].Hash);
        Assert.All(revised.Skip(1), p => Assert.Equal(timestamps[p.Id], File.GetLastWriteTimeUtc(p.OutputPath)));
        Assert.Equal(0, scanner.Captures);

        editor.Undo(album.Id);
        Assert.Equal("Review", reopened.Batch(batch.Id).Status);
        Assert.All(published, p => Assert.True(JpegExporter.Matches(p.OutputPath, p.Hash)));
        Assert.Equal(1, reopened.Photos(batch.Id).First().QuarterTurns);
    }

    [Fact]
    public async Task ReleasingOriginalLeavesJpegsAvailableForCropAndRotation()
    {
        var batch = await Import();
        engine.ApproveBatch(batch);
        var initial = First(batch);
        engine.ReleaseOriginal(batch);
        Assert.False(File.Exists(batch.SourcePath));
        Assert.True(JpegExporter.Matches(initial.OutputPath, initial.Hash));

        var draft = engine.ResumeEditing(store.Batch(batch.Id));
        var photo = First(batch);
        Assert.False(draft.HasFullScan);
        Assert.True(File.Exists(photo.OriginalJpeg));
        Assert.Throws<IOException>(() => engine.RefreshDetection(album, draft));
        engine.Rotate(draft, photo.Id, 1);
        Assert.Equal(initial.Height, First(batch).Width);
        Assert.Equal(initial.Width, First(batch).Height);
        photo = First(batch);
        photo.Corners[0] = new PixelPoint(20, 20);
        engine.Edit(draft, photo);
        engine.ApproveBatch(draft);
        using var pixels = ImageFiles.Read(photo.OutputPath);
        Assert.Equal(First(batch).Width, pixels.Width);
        Assert.Equal(First(batch).Height, pixels.Height);
        Assert.Equal(0, scanner.Captures);
        var jpegOriginal = First(batch).OriginalJpeg!;
        engine.ReleaseOriginal(store.Batch(batch.Id));
        Assert.False(File.Exists(jpegOriginal));
        Assert.True(File.Exists(photo.OutputPath));
    }

    [Fact]
    public async Task RevisedExternalJpegCanBeSavedAsCopyAndDiscardKeepsPublishedFiles()
    {
        var batch = await Import();
        engine.ApproveBatch(batch);
        var published = First(batch);
        var draft = engine.ResumeEditing(store.Batch(batch.Id));
        engine.Rotate(draft, published.Id, 1);
        engine.Discard(draft);
        Assert.Equal("Complete", store.Batch(batch.Id).Status);
        Assert.True(JpegExporter.Matches(published.OutputPath, published.Hash));

        draft = engine.ResumeEditing(store.Batch(batch.Id));
        engine.Rotate(draft, published.Id, 1);
        File.WriteAllText(published.OutputPath, "externally changed");
        Assert.Throws<IOException>(() => engine.ApproveBatch(draft));
        Assert.Equal("Review", store.Batch(batch.Id).Status);
        engine.Rename(draft, published.Id, "Edited copy");
        engine.ApproveBatch(draft);
        Assert.Equal("externally changed", File.ReadAllText(published.OutputPath));
        Assert.True(JpegExporter.Readable(Path.Combine(album.Folder, "Edited copy.jpg")));
        engine.Undo(album.Id);
        Assert.False(File.Exists(Path.Combine(album.Folder, "Edited copy.jpg")));
        Assert.Equal("externally changed", File.ReadAllText(published.OutputPath));
    }

    [Fact]
    public async Task InterruptedRevisionCompletesAfterReopenAndCanBeUndone()
    {
        var batch = await Import();
        engine.ApproveBatch(batch);
        var published = store.Photos(batch.Id);
        var draft = engine.ResumeEditing(store.Batch(batch.Id));
        engine.Rotate(draft, published[0].Id, 1);
        engine.Rotate(draft, published[1].Id, 1);
        using (File.Open(published[1].OutputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => engine.ApproveBatch(draft));
        Assert.Equal("Confirming", store.Batch(batch.Id).Status);
        Assert.False(JpegExporter.Matches(published[0].OutputPath, published[0].Hash));
        Assert.True(JpegExporter.Matches(published[1].OutputPath, published[1].Hash));
        engine.ClearHistory();
        await engine.Recover(album);
        Assert.Equal("Complete", store.Batch(batch.Id).Status);
        Assert.False(JpegExporter.Matches(published[1].OutputPath, published[1].Hash));
        engine.Undo(album.Id);
        Assert.All(published, p => Assert.True(JpegExporter.Matches(p.OutputPath, p.Hash)));
    }
    [Fact] public async Task ConfirmationDoesNotOverwriteAnExternalCollision()
    {
        var batch=await Import();var photo=First(batch);File.WriteAllText(photo.OutputPath,"external");Assert.Throws<IOException>(()=>engine.ApproveBatch(batch));Assert.Equal("external",File.ReadAllText(photo.OutputPath));Assert.Single(Directory.GetFiles(album.Folder));
    }
    [Fact] public async Task UndoConfirmationPreservesExternallyModifiedJpeg()
    {
        var batch=await Import();engine.ApproveBatch(batch);var photo=First(batch);File.WriteAllText(photo.OutputPath,"changed elsewhere");Assert.Throws<IOException>(()=>engine.Undo(album.Id));Assert.Equal(3,Directory.GetFiles(album.Folder).Length);Assert.True(File.Exists(batch.SourcePath));
    }
    [Fact] public async Task UndoConfirmationNeverDeletesOnlyCopyIfSourceMissing()
    {
        var batch=await Import();engine.ApproveBatch(batch);File.Delete(batch.SourcePath);Assert.Throws<IOException>(()=>engine.Undo(album.Id));Assert.Equal(3,Directory.GetFiles(album.Folder).Length);
    }
    [Fact] public async Task RestartRecoveryKeepsDraftEditsAndSequenceWithoutExporting()
    {
        var batch=await Import();engine.Rotate(batch,First(batch).Id,3);engine.Rename(batch,First(batch).Id,"Restored name");var next=album.NextSequence;
        using(var reopened=new AlbumStore(store.DataFolder))using(var recovered=new ScanEngine(reopened,new FakeScanner())){await recovered.Recover(reopened.Albums().Single());Assert.Equal(3,reopened.Photos(batch.Id).First().QuarterTurns);Assert.EndsWith("Restored name.jpg",reopened.Photos(batch.Id).First().OutputPath);Assert.Equal(next,reopened.Albums().Single().NextSequence);}
        Assert.Empty(Directory.GetFiles(album.Folder));var second=await Import();Assert.Equal(4,First(second).Sequence);
    }
    [Fact] public async Task PartialConfirmationRecoversWithoutDuplicateExports()
    {
        var batch=await Import();var before=store.Snapshot(batch);var action=new UndoAction{AlbumId=album.Id,Kind="Confirm",Label="Confirm batch",Before=before,After=before};store.Save(action);batch.Status="Confirming";store.Save(batch);
        using(var exporter=new JpegExporter(store))exporter.Export(batch,First(batch));await engine.Recover(album);
        Assert.Equal("Complete",store.Batch(batch.Id).Status);Assert.Equal(3,Directory.GetFiles(album.Folder).Length);Assert.Equal(4,album.NextSequence);engine.Undo(album.Id);Assert.Empty(Directory.GetFiles(album.Folder));
    }
    [Fact] public async Task InterruptedUndoConfirmationResumesSafely()
    {
        var batch=await Import();engine.ApproveBatch(batch);var action=engine.NextUndo(album.Id)!;action.Undoing=true;store.Save(action);File.Delete(First(batch).OutputPath);await engine.Recover(album);Assert.Equal("Review",store.Batch(batch.Id).Status);Assert.Empty(Directory.GetFiles(album.Folder));Assert.True(File.Exists(batch.SourcePath));
    }
    [Fact] public async Task LegacyDraftMovesOutOfAlbumBeforeReview()
    {
        var batch=await Import();using(var exporter=new JpegExporter(store))exporter.Export(batch,First(batch));batch.WorkflowVersion=0;store.Save(batch);await engine.Recover(album);Assert.Empty(Directory.GetFiles(album.Folder));Assert.Single(Directory.GetFiles(Path.Combine(store.DataFolder,"previous-drafts")));Assert.Null(First(batch).Hash);
    }
    [Fact] public async Task EmptyScanIsRetainedWithoutInventingPhotos()
    {
        var batch=await engine.Import(album,Fixture(true),default);Assert.Empty(store.Photos(batch.Id));Assert.True(File.Exists(batch.SourcePath));Assert.Contains(batch.Reasons,r=>r.Contains("Expected 3"));Assert.Throws<InvalidOperationException>(()=>engine.ApproveBatch(batch));
    }
    [Fact] public async Task AlbumPageHasNoFixedCount()
    {
        album.Mode=ScanMode.AlbumPage;var batch=await engine.Import(album,Fixture(true),default);Assert.Null(batch.ExpectedCount);Assert.DoesNotContain(batch.Reasons,r=>r.Contains("Expected 3"));
    }
    [Fact] public async Task RedetectionPreservesNamesAndUndoRemovesNewChanges()
    {
        var batch=await Import();var before=store.Photos(batch.Id);engine.RefreshDetection(album,batch);Assert.Equal(before.Select(p=>p.Id),store.Photos(batch.Id).Select(p=>p.Id));Assert.Empty(Directory.GetFiles(album.Folder));engine.Undo(album.Id);Assert.Equal(before.Select(p=>p.OutputPath),store.Photos(batch.Id).Select(p=>p.OutputPath));
    }
    [Fact] public void PersistentCounterReconcilesExistingFiles()
    {
        File.WriteAllText(Path.Combine(album.Folder,album.Prefix+"_0099.jpg"),"external");var batch=new ScanBatch{AlbumId=album.Id};store.Save(batch);Assert.Equal(100,store.Reserve(album,batch,[new Photo()]).Single().Sequence);using var reopened=new AlbumStore(store.DataFolder);Assert.Equal(101,reopened.Albums().Single().NextSequence);
    }
    [Fact] public async Task ReservedCustomFilenameCannotBeAllocatedToNextScan()
    {
        var batch=await Import();engine.Rename(batch,First(batch).Id,album.Prefix+"_0004");var next=await Import();Assert.Equal(5,First(next).Sequence);
    }
    [Fact] public async Task ExportHasDpiAndColorProfile()
    {
        var batch=await Import();engine.ApproveBatch(batch);using var input=File.OpenRead(First(batch).OutputPath);var frame=System.Windows.Media.Imaging.BitmapDecoder.Create(input,System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];Assert.InRange(frame.DpiX,99.5,100.5);Assert.NotEmpty(frame.ColorContexts!);
    }
    [Fact] public async Task StagedExportReconcilesMoveBeforeDatabaseCommit()
    {
        var batch=await Import();var photo=First(batch);using var exporter=new JpegExporter(store);exporter.Export(batch,photo);photo.PendingPath=Path.Combine(album.Folder,"missing.jpg");photo.PendingHash=photo.Hash;photo.PendingRevision=photo.Revision;photo.Hash=null;store.Save(photo);exporter.Reconcile(photo);Assert.NotNull(photo.Hash);Assert.Null(photo.PendingHash);
    }
    [Fact] public async Task CaptureFailureIsJournaledAndNeverAutomaticallyRescans()
    {
        await Assert.ThrowsAsync<IOException>(()=>engine.Scan(album,new ScanDevice(Driver.Wia,"fake","test"),default));await engine.Recover(album);Assert.Equal(1,scanner.Captures);Assert.Equal("Error",Assert.Single(store.Batches(album.Id)).Status);
    }
    [Fact] public async Task UndoHistoryIsBoundedAndDiscardStaysHiddenAfterReopen()
    {
        var batch=await Import();for(int i=0;i<45;i++)engine.Rotate(batch,First(batch).Id,1);Assert.Equal(40,store.UndoCount(album.Id));engine.Discard(batch);
        using var reopened=new AlbumStore(store.DataFolder);Assert.Empty(reopened.Batches(album.Id));Assert.Equal((0,0),reopened.Counts(album.Id));Assert.NotNull(reopened.NextUndo(album.Id));
    }
    [Fact] public async Task ConfirmedCaseOnlyRenameAndUndoAreSafe()
    {
        var batch=await Import();engine.ApproveBatch(batch);var original=First(batch).OutputPath;engine.Rename(batch,First(batch).Id,Path.GetFileNameWithoutExtension(original).ToUpperInvariant());Assert.True(JpegExporter.Matches(First(batch).OutputPath,First(batch).Hash));engine.Undo(album.Id);Assert.Equal(original,First(batch).OutputPath);Assert.Equal(3,Directory.GetFiles(album.Folder).Length);
    }
    [Fact] public async Task InterruptedConfirmedRenameCompletesOnRecovery()
    {
        var batch=await Import();engine.ApproveBatch(batch);var photo=First(batch);var old=photo.OutputPath;photo.RenameFrom=old;photo.OutputPath=Path.Combine(album.Folder,"Recovered rename.jpg");store.Save(photo);File.Move(old,photo.OutputPath);
        await engine.Recover(album);var saved=First(batch);Assert.Null(saved.RenameFrom);Assert.True(JpegExporter.Matches(saved.OutputPath,saved.Hash));
    }
    [Fact] public async Task FinalJpegUsesLatestRapidRotationWithoutPixelDownscaling()
    {
        var batch=await Import();var photo=First(batch);engine.Rotate(batch,photo.Id,1);engine.Rotate(batch,photo.Id,1);engine.Rotate(batch,photo.Id,-1);
        var desired=First(batch);using var source=ImageFiles.Read(batch.SourcePath);using var expected=PhotoDetector.Crop(source,desired);engine.ApproveBatch(batch);using var actual=ImageFiles.Read(desired.OutputPath);
        Assert.Equal(expected.Size(),actual.Size());using var difference=new Mat();Cv2.Absdiff(expected,actual,difference);var mean=Cv2.Mean(difference);Assert.True(mean.Val0<3&&mean.Val1<3&&mean.Val2<3);
    }
    [Fact] public async Task OldCropPreviewsArePrunedWhenUndoHistoryEnds()
    {
        var batch=await Import();var photo=First(batch);var old=photo.PreviewPath!;photo.Corners[0]=new(20,20);engine.Edit(batch,photo);var current=First(batch).PreviewPath!;Assert.True(File.Exists(old));engine.ClearHistory();Assert.False(File.Exists(old));Assert.True(File.Exists(current));Assert.True(File.Exists(batch.SourcePath));
    }
    [Fact] public async Task ConfirmationRecreatesAnEmptyDestinationRemovedDuringReview()
    {
        var batch=await Import();Directory.Delete(album.Folder);engine.ApproveBatch(batch);Assert.Equal(3,Directory.GetFiles(album.Folder,"*.jpg").Length);
    }
    [Fact] public async Task ScanningWithMissingAlbumFolderStillPreparesDraftsAndRecovery()
    {
        Directory.Delete(album.Folder);var batch=await Import();Assert.Equal(3,store.Photos(batch.Id).Count);Assert.False(Directory.Exists(album.Folder));
        await engine.Recover(album);Assert.Equal("Review",store.Batch(batch.Id).Status);Assert.False(Directory.Exists(album.Folder));
        engine.ApproveBatch(batch);Assert.Equal(3,Directory.GetFiles(album.Folder,"*.jpg").Length);
    }
    [Fact] public void RejectsCrossedAndOutsideCorners()
    {
        Assert.Throws<ArgumentException>(()=>PhotoDetector.Validate([new(0,0),new(100,100),new(0,100),new(100,0)],200,200));Assert.Throws<ArgumentException>(()=>PhotoDetector.Validate([new(-1,0),new(100,0),new(100,100),new(0,100)],200,200));
    }
    public void Dispose(){engine.Dispose();store.Dispose();Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();var root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"AlbumScannerTests"))+Path.DirectorySeparatorChar;if(Path.GetFullPath(folder).StartsWith(root,StringComparison.OrdinalIgnoreCase)&&Directory.Exists(folder))Directory.Delete(folder,true);}
    private sealed class FakeScanner:IScannerService
    {
        public int Captures;
        public Task<List<ScanDevice>> Devices(Driver driver,CancellationToken token)=>Task.FromResult(new List<ScanDevice>());
        public Task<ScanCaps> Capabilities(ScanDevice device,CancellationToken token)=>Task.FromResult(new ScanCaps());
        public Task Capture(ScanDevice device,int dpi,string path,CancellationToken token){Captures++;throw new IOException("Simulated scanner disconnect");}
        public void Dispose(){}
    }
}
