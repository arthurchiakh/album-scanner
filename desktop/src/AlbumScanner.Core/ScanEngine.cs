using NAPS2.Scan;

namespace AlbumScanner.Core;

public sealed class ScanEngine(AlbumStore store, IScannerService scanner) : IDisposable
{
    private readonly PhotoDetector detector = new(new ConservativeOrientationService());
    private readonly JpegExporter exporter = new(store);
    private readonly ReviewPreviews previews = new(store);
    private readonly SemaphoreSlim pipeline = new(1);
    public event Action<string>? Progress;
    private static T Copy<T>(T value)=>JsonData.Read<T>(JsonData.Write(value));
    private ScanBatch Current(string id)=>store.Batch(id);
    private BatchState Snapshot(ScanBatch batch)=>store.Snapshot(Current(batch.Id));
    private UndoAction Action(string label,string kind,BatchState? before,BatchState after)=>new(){AlbumId=after.Batch.AlbumId,Label=label,Kind=kind,Before=before,After=Copy(after)};
    private void Commit(string label,string kind,BatchState before,BatchState after)
    {
        store.CommitState(after,Action(label,kind,before,after));TrimHistory(after.Batch.AlbumId);
    }
    private void TrimHistory(string albumId)
    {
        if(store.UndoCount(albumId)<=40)return;
        foreach(var old in store.UndoActions(albumId).SkipLast(40))store.DeleteUndo(old.Id);
        CleanupArchived();
    }
    private static void Editable(ScanBatch batch)
    {
        if(batch.Status is "Complete" or "Discarded" or "Confirming")throw new InvalidOperationException("Undo confirmation or select a pending batch before editing.");
        if(!File.Exists(batch.SourcePath))throw new IOException("The source scan is unavailable. A new scan is needed to change this crop.");
    }
    public async Task<ScanBatch> Scan(Album album,ScanDevice device,CancellationToken token)
    {
        await pipeline.WaitAsync(token);var batch=NewBatch(album);
        try
        {
            var scale=Math.Max(1,Math.Pow(batch.Dpi/600d,2));CheckSpace(store.DataFolder,(long)(600_000_000*scale));
            store.Save(batch);Progress?.Invoke($"Scanning in color at {batch.Dpi} dpi…");
            await scanner.Capture(device,batch.Dpi,batch.SourcePath,token);batch.Status="Captured";store.Save(batch);
            await Task.Run(()=>Process(album,batch),CancellationToken.None);
            var after=store.Snapshot(batch);store.Save(Action("Scan","Scan",null,after));TrimHistory(album.Id);return batch;
        }
        catch(Exception ex){batch.Status="Error";batch.Reasons=[ex is OperationCanceledException?"Scan canceled; transferred pixels remain recoverable.":ex.Message];store.Save(batch);throw;}
        finally{pipeline.Release();}
    }
    public async Task<ScanBatch> Import(Album album,string path,CancellationToken token)
    {
        await pipeline.WaitAsync(token);var batch=NewBatch(album);
        try
        {
            CheckSpace(store.DataFolder,Math.Max(new FileInfo(path).Length*3,200_000_000));store.Save(batch);
            await Task.Run(()=>{using var image=ImageFiles.Read(path);if(image.Empty())throw new IOException("This image could not be read.");ImageFiles.WritePng(batch.SourcePath,image);batch.Status="Captured";store.Save(batch);Process(album,batch);});
            var after=store.Snapshot(batch);store.Save(Action("Import scan","Scan",null,after));TrimHistory(album.Id);return batch;
        }
        catch(Exception ex){batch.Status="Error";batch.Reasons=[ex.Message];store.Save(batch);throw;}
        finally{pipeline.Release();}
    }
    private ScanBatch NewBatch(Album album)
    {
        var batch=new ScanBatch{AlbumId=album.Id,Dpi=album.Dpi,Mode=album.Mode,ExpectedCount=album.Mode==ScanMode.LoosePhotos?3:null,WorkflowVersion=2};
        batch.SourcePath=Path.Combine(store.DataFolder,"sources",batch.Id+".png");return batch;
    }
    public void Process(Album album,ScanBatch batch)
    {
        Progress?.Invoke("Finding photos and preparing review previews…");
        if(!batch.DetectionDone)
        {
            var detected=detector.Detect(batch.SourcePath,batch.Dpi,batch.Mode);batch.Reasons.Clear();
            if(batch.ExpectedCount is int expected && detected.Count!=expected)batch.Reasons.Add($"Expected {expected} photos; found {detected.Count}. Check the detected edges or scan again.");
            if(detected.Count==0)batch.Reasons.Add("No usable photo edges found. Reposition the photos and scan again.");
            store.Reserve(album,batch,detected);
        }
        foreach(var photo in store.Photos(batch.Id).Where(p=>!p.Deleted))previews.Ensure(batch,photo);
        batch.Status="Review";batch.WorkflowVersion=2;store.Save(batch);
        Progress?.Invoke("Ready for review. Your album folder is updated only when you confirm this batch.");
    }
    public void Edit(ScanBatch batch,Photo photo)
    {
        Editable(batch);var before=Snapshot(batch);var state=Copy(before);
        var old=state.Photos.First(p=>p.Id==photo.Id);
        photo=Copy(photo);photo.QuarterTurns=((photo.QuarterTurns%4)+4)%4;photo.Revision=old.Revision+1;photo.Approved=false;photo.Reasons=["Changes ready for confirmation."];
        previews.Ensure(state.Batch,photo,false);state.Photos[state.Photos.FindIndex(p=>p.Id==photo.Id)]=photo;state.Batch.Status="Review";
        Commit("Edit photo","Edit",before,state);
    }
    public void Rotate(ScanBatch batch,string photoId,int turns)
    {
        var photo=store.Photos(batch.Id).First(p=>p.Id==photoId);photo.QuarterTurns+=turns;Edit(batch,photo);
    }
    public void Remove(ScanBatch batch,Photo photo)
    {
        Editable(batch);var before=Snapshot(batch);var after=Copy(before);after.Photos.First(p=>p.Id==photo.Id).Deleted=true;
        Commit("Remove photo","Remove",before,after);
    }
    public void RefreshDetection(Album album,ScanBatch batch)
    {
        Editable(batch);var before=Snapshot(batch);var found=detector.Detect(batch.SourcePath,batch.Dpi,batch.Mode);
        var existing=store.Photos(batch.Id).Where(p=>!p.Deleted).ToList();var used=new HashSet<string>();var added=new List<Photo>();
        foreach(var region in found)
        {
            var match=existing.FirstOrDefault(p=>!used.Contains(p.Id)&&Overlap(p.Corners,region.Corners)>.6);
            if(match==null){added.Add(region);continue;}
            used.Add(match.Id);match.Corners=region.Corners;match.Reasons=region.Reasons;match.Revision++;store.Save(match);
        }
        if(added.Count>0)store.Reserve(album,batch,added);
        batch.Reasons.Clear();var count=existing.Count+added.Count;
        if(batch.ExpectedCount is int expected&&count!=expected)batch.Reasons.Add($"Expected {expected} photos; found {count}.");
        store.Save(batch);Process(album,batch);var after=store.Snapshot(batch);store.Save(Action("Find edges again","Detect",before,after));TrimHistory(album.Id);
    }
    private static double Overlap(PixelPoint[] a,PixelPoint[] b)
    {
        var left=Math.Max(a.Min(p=>p.X),b.Min(p=>p.X));var right=Math.Min(a.Max(p=>p.X),b.Max(p=>p.X));var top=Math.Max(a.Min(p=>p.Y),b.Min(p=>p.Y));var bottom=Math.Min(a.Max(p=>p.Y),b.Max(p=>p.Y));
        var areaA=(a.Max(p=>p.X)-a.Min(p=>p.X))*(a.Max(p=>p.Y)-a.Min(p=>p.Y));var areaB=(b.Max(p=>p.X)-b.Min(p=>p.X))*(b.Max(p=>p.Y)-b.Min(p=>p.Y));
        return Math.Max(0,right-left)*Math.Max(0,bottom-top)/Math.Max(1,Math.Min(areaA,areaB));
    }
    public static string PhotoFilename(string name)
    {
        name=name.Trim();if(name.EndsWith(".jpg",StringComparison.OrdinalIgnoreCase))name=name[..^4];
        if(name.Length==0||name.Length>160||name.EndsWith('.')||name.Any(c=>Path.GetInvalidFileNameChars().Contains(c)||char.IsControl(c)))throw new ArgumentException("Use a photo name without Windows filename characters or a trailing dot.");
        var root=name.Split('.')[0].ToUpperInvariant();
        if(new[]{"CON","PRN","AUX","NUL"}.Contains(root)||(root.Length==4&&(root.StartsWith("COM")||root.StartsWith("LPT"))&&root[3]>='0'&&root[3]<='9'))throw new ArgumentException("That filename is reserved by Windows.");
        return name+".jpg";
    }
    public void Rename(ScanBatch batch,string photoId,string name)
    {
        var before=Snapshot(batch);if(before.Batch.Status=="Discarded")throw new InvalidOperationException("This scan was discarded.");
        var after=Copy(before);var photo=after.Photos.First(p=>p.Id==photoId);var oldPath=photo.OutputPath;
        var target=Path.Combine(Path.GetDirectoryName(oldPath)!,PhotoFilename(name));
        if(string.Equals(target,oldPath,StringComparison.Ordinal))return;
        if(photo.Approved&&!JpegExporter.Matches(oldPath,photo.Hash))throw new IOException("This JPEG changed externally. Its filename was not changed.");
        var other=store.Batches(batch.AlbumId).SelectMany(b=>store.Photos(b.Id)).Any(p=>!p.Deleted&&p.Id!=photo.Id&&string.Equals(p.OutputPath,target,StringComparison.OrdinalIgnoreCase));
        if(other || (File.Exists(target)&&!string.Equals(target,oldPath,StringComparison.OrdinalIgnoreCase)))throw new IOException("Another photo already uses this name. Choose a different name.");
        photo.OutputPath=target;var undo=Action("Rename photo","Rename",before,after);store.Save(undo);
        if(photo.Approved){photo.RenameFrom=oldPath;store.Save(photo);FinishRename(photo);}
        store.CommitState(after,undo);TrimHistory(batch.AlbumId);
    }
    private void FinishRename(Photo photo)
    {
        if(photo.RenameFrom==null)return;
        if(JpegExporter.Matches(photo.RenameFrom,photo.Hash))
        {
            if(File.Exists(photo.OutputPath)&&!string.Equals(photo.OutputPath,photo.RenameFrom,StringComparison.OrdinalIgnoreCase))throw new IOException("The rename destination is occupied; no file was overwritten.");
            File.Move(photo.RenameFrom,photo.OutputPath,false);
        }
        else if(!JpegExporter.Matches(photo.OutputPath,photo.Hash))throw new IOException("The photo changed externally; its filename was not changed.");
        photo.RenameFrom=null;store.Save(photo);
    }
    public void ApproveBatch(ScanBatch batch)
    {
        Editable(batch);var before=Snapshot(batch);var photos=before.Photos.Where(p=>!p.Deleted).ToList();
        if(photos.Count==0)throw new InvalidOperationException("No photos were detected. Scan again or discard this scan.");
        if(photos.Select(p=>p.OutputPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=photos.Count)throw new IOException("Two photos have the same name. Rename one before confirming.");
        foreach(var photo in photos)if(File.Exists(photo.OutputPath))throw new IOException($"{Path.GetFileName(photo.OutputPath)} already exists. Rename this photo before confirming; no existing file was overwritten.");
        Directory.CreateDirectory(Path.GetDirectoryName(photos[0].OutputPath)!);
        CheckSpace(Path.GetDirectoryName(photos[0].OutputPath)!,200_000_000);
        var undo=Action("Confirm batch","Confirm",before,before);store.Save(undo);batch.Status="Confirming";store.Save(batch);FinishConfirmation(batch,undo);
    }
    private void FinishConfirmation(ScanBatch batch,UndoAction? undo)
    {
        Progress?.Invoke("Saving confirmed photos to your album…");
        foreach(var photo in store.Photos(batch.Id).Where(p=>!p.Deleted))
        {
            exporter.Reconcile(photo);
            if(photo.Revision!=photo.ExportedRevision||!JpegExporter.Matches(photo.OutputPath,photo.Hash))exporter.Export(batch,photo);
            photo.Approved=true;photo.Reasons.Clear();store.Save(photo);
        }
        batch.Status="Complete";batch.Reasons.Clear();var after=store.Snapshot(batch);after.Batch=Copy(batch);
        if(undo!=null)undo.After=Copy(after);store.CommitState(after,undo);exporter.ReleaseSource();TrimHistory(batch.AlbumId);
        Progress?.Invoke("Batch confirmed and saved. Ctrl+Z can undo confirmation during this session.");
    }
    public void Discard(ScanBatch batch)
    {
        var before=Snapshot(batch);if(before.Batch.Status=="Complete")throw new InvalidOperationException("Undo confirmation before discarding this scan.");
        var after=Copy(before);after.Batch.Status="Discarded";after.Batch.Reasons.Clear();Commit("Discard scan","Discard",before,after);batch.Status="Discarded";previews.Dispose();exporter.ReleaseSource();
    }
    public UndoAction? NextUndo(string albumId)=>store.NextUndo(albumId);
    public ScanBatch? Undo(string albumId)
    {
        var action=NextUndo(albumId);return action==null?null:Restore(action);
    }
    private ScanBatch Restore(UndoAction action)
    {
        var current=Snapshot(action.After.Batch);var target=action.Before==null?Copy(current):Copy(action.Before);
        if(action.Before==null)target.Batch.Status="Discarded";
        if(action.Kind=="Confirm")
        {
            if(!File.Exists(target.Batch.SourcePath)||!JpegExporter.Readable(target.Batch.SourcePath))throw new IOException("The original scan is missing or damaged. Confirmed JPEGs were kept.");
            var exported=current.Photos.Where(p=>p.Hash!=null&&!p.Deleted).ToList();
            foreach(var p in exported)if(File.Exists(p.OutputPath)&&!JpegExporter.Matches(p.OutputPath,p.Hash))throw new IOException("A confirmed JPEG changed externally. Undo stopped to preserve that file.");
            action.Undoing=true;store.Save(action);foreach(var p in exported)if(JpegExporter.Matches(p.OutputPath,p.Hash))File.Delete(p.OutputPath);
        }
        if(action.Kind=="Rename")
        {
            foreach(var old in target.Photos.Where(p=>p.Approved))
            {
                var now=current.Photos.FirstOrDefault(p=>p.Id==old.Id);if(now==null||now.OutputPath==old.OutputPath)continue;
                if(File.Exists(old.OutputPath)&&!string.Equals(old.OutputPath,now.OutputPath,StringComparison.OrdinalIgnoreCase))
                {if(!File.Exists(now.OutputPath)&&JpegExporter.Matches(old.OutputPath,old.Hash))continue;throw new IOException("The original filename is now occupied; undo did not overwrite it.");}
                if(!JpegExporter.Matches(now.OutputPath,now.Hash))throw new IOException("This photo changed externally. Undo did not overwrite it.");
                action.Undoing=true;store.Save(action);File.Move(now.OutputPath,old.OutputPath,false);
            }
        }
        if(target.Batch.Status!="Complete"&&target.Batch.Status!="Discarded")foreach(var photo in target.Photos.Where(p=>!p.Deleted))previews.Ensure(target.Batch,photo,false);
        store.CommitState(target,removeUndo:action.Id);CleanupArchived();return target.Batch;
    }
    public async Task Recover(Album album)
    {
        await pipeline.WaitAsync();
        try
        {
            await Task.Run(()=>
            {
                foreach(var undo in store.UndoActions(album.Id).Where(u=>u.Undoing))Restore(undo);
                foreach(var batch in store.Batches(album.Id,true))
                {
                    try
                    {
                        foreach(var photo in store.Photos(batch.Id))if(photo.RenameFrom!=null)FinishRename(photo);
                        if(batch.Status is "Discarded" or "Complete")continue;
                        var partial=batch.SourcePath+".capture.png";
                        if(!File.Exists(batch.SourcePath)&&File.Exists(partial)&&JpegExporter.Readable(partial))File.Move(partial,batch.SourcePath,false);
                        if(batch.Status=="Confirming"){FinishConfirmation(batch,store.UndoActions(album.Id).LastOrDefault(u=>u.Kind=="Confirm"&&u.After.Batch.Id==batch.Id));continue;}
                        if(!File.Exists(batch.SourcePath)){batch.Status="Error";batch.Reasons=["Capture did not finish. Scan again or discard this entry."];store.Save(batch);continue;}
                        MigrateDraft(batch);Process(album,batch);
                    }
                    catch(Exception ex){batch.Reasons.Add(ex.Message);if(batch.Status!="Confirming")batch.Status="Error";store.Save(batch);}
                }
                CleanupArchived();
            });
        }
        finally{pipeline.Release();}
    }
    private void MigrateDraft(ScanBatch batch)
    {
        if(batch.WorkflowVersion>=2)return;
        foreach(var photo in store.Photos(batch.Id))
        {
            exporter.Reconcile(photo);
            if(JpegExporter.Matches(photo.OutputPath,photo.Hash))
            {
                var recovery=Path.Combine(store.DataFolder,"previous-drafts");Directory.CreateDirectory(recovery);var target=Path.Combine(recovery,photo.Id+".jpg");
                if(!File.Exists(target))File.Copy(photo.OutputPath,target,false);if(JpegExporter.Matches(target,photo.Hash))File.Delete(photo.OutputPath);
            }
            photo.Hash=null;photo.PendingHash=null;photo.PendingPath=null;photo.ExportedRevision=0;photo.Approved=false;store.Save(photo);
        }
        batch.WorkflowVersion=2;store.Save(batch);
    }
    private void DeleteManaged(string path)
    {
        var resolved=Path.GetFullPath(path);var root=store.DataFolder.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
        if(resolved.StartsWith(root,StringComparison.OrdinalIgnoreCase)&&File.Exists(resolved))File.Delete(resolved);
    }
    public void ClearHistory()
    {
        foreach(var album in store.Albums())foreach(var undo in store.UndoActions(album.Id).Where(u=>!u.Undoing))store.DeleteUndo(undo.Id);CleanupArchived();
    }
    private void CleanupArchived()
    {
        foreach(var album in store.Albums())
        {
            var retained=store.UndoActions(album.Id).SelectMany(u=>new[]{u.Before?.Batch.Id,u.After.Batch.Id}).Where(id=>id!=null).ToHashSet();
            foreach(var batch in store.Batches(album.Id,true).Where(b=>b.Status is "Complete" or "Discarded"))
            {
                if(retained.Contains(batch.Id))continue;
                if(batch.Status=="Complete"&&!File.Exists(batch.SourcePath))continue;
                if(batch.Status=="Complete"&&File.Exists(batch.SourcePath)&&!store.Photos(batch.Id).Where(p=>!p.Deleted).All(p=>JpegExporter.Matches(p.OutputPath,p.Hash)))continue;
                DeleteManaged(batch.SourcePath);DeleteManaged(batch.SourcePath+".capture.png");foreach(var photo in store.Photos(batch.Id))if(photo.PreviewPath!=null)DeleteManaged(photo.PreviewPath);
                if(batch.Status=="Discarded")store.DeleteBatch(batch.Id);
            }
        }
        var referenced=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var album in store.Albums())
        {
            foreach(var pending in store.Batches(album.Id).Where(b=>b.Status!="Complete"))
                foreach(var photo in store.Photos(pending.Id).Where(p=>!p.Deleted&&p.PreviewPath!=null))referenced.Add(photo.PreviewPath!);
            foreach(var undo in store.UndoActions(album.Id))
                foreach(var photo in (undo.Before?.Photos??[]).Concat(undo.After.Photos).Where(p=>p.PreviewPath!=null))referenced.Add(photo.PreviewPath!);
        }
        var cache=Path.Combine(store.DataFolder,"previews");
        if(Directory.Exists(cache))foreach(var file in Directory.EnumerateFiles(cache,"*.jpg"))if(!referenced.Contains(file))DeleteManaged(file);
    }
    public static void CheckSpace(string path,long minimum)
    {
        var drive=new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);if(drive.AvailableFreeSpace<minimum)throw new IOException($"Not enough free space on {drive.Name}. Resolve pending work or choose another destination.");
    }
    public void Dispose(){ClearHistory();previews.Dispose();exporter.Dispose();pipeline.Dispose();}
}
