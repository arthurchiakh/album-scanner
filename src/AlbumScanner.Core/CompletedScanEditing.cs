namespace AlbumScanner.Core;

public sealed partial class ScanEngine
{
    public bool CanResume(ScanBatch batch) => batch.Status == "Complete" &&
        (batch.HasFullScan || store.Photos(batch.Id).Any(photo => !photo.Deleted &&
            (File.Exists(photo.OriginalJpeg) || File.Exists(photo.OutputPath))));

    public ScanBatch ResumeEditing(ScanBatch batch)
    {
        var before = Snapshot(batch);
        if (!CanResume(before.Batch)) throw new IOException("No original scan or saved JPEG is available for this batch.");
        var draft = Copy(before);
        draft.Batch.PublishedPhotos = Copy(before.Photos);
        draft.Batch.Status = "Review";
        draft.Batch.WorkflowVersion = 2;
        if (draft.Batch.HasFullScan)
            (draft.Batch.Width, draft.Batch.Height) = ReviewPreviews.Dimensions(draft.Batch.SourcePath);

        var editable = 0;
        foreach (var photo in draft.Photos.Where(photo => !photo.Deleted))
        {
            if (!File.Exists(photo.SourceFor(draft.Batch)))
            {
                if (!File.Exists(photo.OutputPath))
                {
                    photo.Reasons = ["The saved JPEG for this photo is missing."];
                    continue;
                }
                var folder = Path.Combine(store.DataFolder, "sources", "jpeg-originals");
                Directory.CreateDirectory(folder);
                photo.OriginalJpeg = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".jpg");
                File.Copy(photo.OutputPath, photo.OriginalJpeg);
                var (width, height) = ReviewPreviews.Dimensions(photo.OriginalJpeg);
                photo.Corners = PhotoDetector.FullFrame(width, height);
                photo.QuarterTurns = 0; // The historical JPEG already includes the earlier rotation.
            }
            photo.Approved = false;
            previews.Ensure(draft.Batch, photo, false);
            editable++;
        }
        if (editable == 0) throw new IOException("No editable photo could be opened.");
        Commit("Resume editing", "Resume", before, draft);
        return draft.Batch;
    }

    private static IEnumerable<string> OriginalPaths(ScanBatch batch, IEnumerable<Photo> photos) =>
        photos.Select(photo => photo.OriginalJpeg).OfType<string>().Append(batch.SourcePath)
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

    public long RetainedOriginalBytes(ScanBatch batch) =>
        OriginalPaths(batch, store.Photos(batch.Id)).Sum(path => new FileInfo(path).Length);

    public void ReleaseOriginal(ScanBatch batch)
    {
        var state = Snapshot(batch);
        if (state.Batch.Status != "Complete") throw new InvalidOperationException("Finish the draft before removing the original scan.");
        var sources = OriginalPaths(state.Batch, state.Photos).ToList();
        if (sources.Count == 0) return;
        var sourcesFolder = Path.Combine(store.DataFolder, "sources") + Path.DirectorySeparatorChar;
        if (sources.Any(source => !Path.GetFullPath(source).StartsWith(sourcesFolder, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The original is outside Album Scanner's storage folder.");
        var exports = state.Photos.Where(photo => !photo.Deleted).ToList();
        if (exports.Count == 0 || exports.Any(photo => !JpegExporter.Matches(photo.OutputPath, photo.Hash)))
            throw new IOException("Some saved JPEGs are missing or changed. The original scan was kept.");
        foreach (var action in store.UndoActions(batch.AlbumId).Where(action => action.After.Batch.Id == batch.Id))
            store.DeleteUndo(action.Id);
        foreach (var source in sources) File.Delete(source);
        state.Batch.SourcePath = "";
        foreach (var photo in state.Photos) photo.OriginalJpeg = null;
        store.CommitState(state);
        CleanupArchived();
    }

    private static bool IsChanged(ScanBatch batch, Photo photo)
    {
        if (batch.PublishedPhotos == null) return true;
        var published = batch.PublishedPhotos.FirstOrDefault(p => p.Id == photo.Id);
        return published == null || photo.Revision != published.Revision || photo.OutputPath != published.OutputPath;
    }

    private void PrepareRevision(BatchState state, UndoAction action)
    {
        var originals = state.Batch.PublishedPhotos!;
        foreach (var photo in state.Photos.Where(p => !p.Deleted && IsChanged(state.Batch, p)))
        {
            var published = originals.FirstOrDefault(p => p.Id == photo.Id &&
                string.Equals(p.OutputPath, photo.OutputPath, StringComparison.OrdinalIgnoreCase));
            if (File.Exists(photo.OutputPath))
            {
                if (published == null || !JpegExporter.Matches(photo.OutputPath, published.Hash))
                    throw new IOException($"“{Path.GetFileName(photo.OutputPath)}” changed or already exists. Choose Save as copy for that photo.");
                var folder = Path.Combine(store.DataFolder, "revisions");
                Directory.CreateDirectory(folder);
                var backup = Path.Combine(folder, action.Id + "-" + photo.Id + ".jpg");
                File.Copy(photo.OutputPath, backup);
                if (!JpegExporter.Matches(backup, published.Hash))
                    throw new IOException("A saved JPEG changed while it was being prepared. Try again or save a copy.");
                action.PreviousJpegs.Add(photo.Id, backup);
            }
            photo.Hash = published?.Hash;
        }
    }

    private void RestoreRevision(BatchState current, UndoAction action)
    {
        var originalDraft = action.Before!;
        var files = new List<(Photo Photo, string? Backup, string NewHash)>();
        foreach (var photo in current.Photos.Where(p => !p.Deleted && IsChanged(originalDraft.Batch, p)))
        {
            action.PreviousJpegs.TryGetValue(photo.Id, out var backup);
            var old = originalDraft.Batch.PublishedPhotos!.FirstOrDefault(p => p.Id == photo.Id);
            if (backup != null && !JpegExporter.Matches(backup, old?.Hash))
                throw new IOException("The backup JPEG is missing or damaged. The saved photos were kept.");
            if (backup != null && JpegExporter.Matches(photo.OutputPath, old?.Hash)) continue;
            var alreadyWritten = JpegExporter.Matches(photo.OutputPath, photo.PendingHash);
            var newHash = alreadyWritten ? photo.PendingHash : photo.Approved || photo.ExportedRevision == photo.Revision ? photo.Hash : null;
            if (newHash == null) continue;
            if (!File.Exists(photo.OutputPath) && backup == null) continue;
            if (File.Exists(photo.OutputPath) && !JpegExporter.Matches(photo.OutputPath, newHash))
                throw new IOException("A revised JPEG changed outside the app. Undo preserved that file.");
            files.Add((photo, backup, newHash));
        }

        action.Undoing = true;
        store.Save(action);
        foreach (var (photo, backup, newHash) in files)
        {
            var exists = File.Exists(photo.OutputPath);
            if (exists && !JpegExporter.Matches(photo.OutputPath, newHash))
                throw new IOException("A revised JPEG changed while undoing. Undo preserved that file.");
            if (backup == null)
            {
                if (exists) File.Delete(photo.OutputPath);
            }
            else
            {
                var staged = photo.OutputPath + "." + action.Id + ".restore";
                File.Copy(backup, staged, true);
                File.Move(staged, photo.OutputPath, exists);
            }
        }
        foreach (var photo in current.Photos)
            if (photo.PendingPath != null && JpegExporter.Matches(photo.PendingPath, photo.PendingHash))
                File.Delete(photo.PendingPath);
    }

    private void CleanupRevisionFiles()
    {
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var backups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var album in store.Albums())
        {
            foreach (var batch in store.Batches(album.Id, true))
                KeepSources(store.Photos(batch.Id).Concat(batch.PublishedPhotos ?? []));
            foreach (var undo in store.UndoActions(album.Id))
            {
                backups.UnionWith(undo.PreviousJpegs.Values);
                KeepSources(undo.After.Photos.Concat(undo.Before?.Photos ?? []));
                KeepSources((undo.After.Batch.PublishedPhotos ?? []).Concat(undo.Before?.Batch.PublishedPhotos ?? []));
            }
        }
        DeleteUnused(Path.Combine(store.DataFolder, "sources", "jpeg-originals"), sources);
        DeleteUnused(Path.Combine(store.DataFolder, "revisions"), backups);

        void KeepSources(IEnumerable<Photo> photos)
        {
            foreach (var photo in photos)
                if (photo.OriginalJpeg != null) sources.Add(photo.OriginalJpeg);
        }
        void DeleteUnused(string folder, HashSet<string> retained)
        {
            if (!Directory.Exists(folder)) return;
            foreach (var file in Directory.EnumerateFiles(folder, "*.jpg"))
                if (!retained.Contains(file)) DeleteManaged(file);
        }
    }
}
