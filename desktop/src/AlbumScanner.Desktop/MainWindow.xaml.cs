using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using AlbumScanner.Core;
using Microsoft.Win32;
using NAPS2.Scan;

namespace AlbumScanner.Desktop;

public partial class MainWindow : Window
{
    private readonly AlbumStore store;
    private readonly IScannerService scanner;
    private readonly ScanEngine engine;
    private Album? album;
    private ScanBatch? batch;
    private Photo? selected;
    private CancellationTokenSource? operation;
    private bool busy, updating, initialized, closeWhenDone, loadingDevices;
    private bool updatingBatches;
    private string? displayedSource;
    private readonly Dictionary<string,BitmapSource> imageCache = [];
    private readonly string settingsPath;
    private readonly string? smokeFolder;
    private bool CanEditSelected=>!busy&&selected!=null&&batch!=null&&batch.Status is not("Complete" or "Discarded" or "Confirming")&&File.Exists(batch.SourcePath);
    private Driver Driver => DriverPicker.SelectedIndex switch { 1 => NAPS2.Scan.Driver.Twain, 2 => NAPS2.Scan.Driver.Escl, _ => NAPS2.Scan.Driver.Wia };
    private sealed record BatchItem(ScanBatch Batch) { public string Label => $"{Batch.Created:dd MMM HH:mm} · {Batch.Status}{(Batch.Reasons.Count > 0 ? " · check" : "")}"; }
    private sealed record PhotoItem(Photo Photo, BitmapSource? Thumbnail) { public string Label => Photo.ToString(); }

    public MainWindow(string dataFolder, string? smokeFolder = null)
    {
        this.smokeFolder = smokeFolder;
        InitializeComponent();
        settingsPath = Path.Combine(dataFolder, "last-album.txt");
        store = new(dataFolder); scanner = smokeFolder == null ? new ScannerService() : new SmokeScanner(); engine = new(store, scanner);
        engine.Progress += message => Dispatcher.InvokeAsync(() => StatusText.Text = message);
        SourceCanvas.Selection += photo => PhotoPicker.SelectedItem = PhotoPicker.Items.Cast<PhotoItem>().FirstOrDefault(i => i.Photo.Id == photo.Id);
        SourceCanvas.Edited += async photo => await Run(async _ => { await Task.Run(() => engine.Edit(batch!, photo)); RefreshPhotos(photo.Id); });
        OutputFolder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Scanned Albums", "Family");
        PreviewKeyDown += async (_, e) =>
        {
            if(e.OriginalSource is TextBox)return;
            if(e.Key==Key.Z&&Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){e.Handled=true;await UndoLast();}
            else if(e.Key==Key.F2){e.Handled=true;RenameSelected();}
            else if(e.Key==Key.F5&&!busy){e.Handled=true;await StartScan();}
            else if(e.Key==Key.Enter&&PhotoPicker.IsKeyboardFocusWithin){e.Handled=true;OpenPhotoViewer();}
        };
        Closing += OnClosing;
        Loaded += async (_, _) =>
        {
            initialized = true; updating = true;
            AlbumPicker.ItemsSource = store.Albums();
            var last = File.Exists(settingsPath) ? File.ReadAllText(settingsPath) : null;
            AlbumPicker.SelectedItem = store.Albums().FirstOrDefault(a => a.Id == last) is { } found
                ? AlbumPicker.Items.Cast<Album>().FirstOrDefault(a => a.Id == found.Id) : AlbumPicker.Items.Cast<Album>().FirstOrDefault();
            updating = false;
            await Run(async _ =>
            {
                if (AlbumPicker.SelectedItem is Album existing) await SelectAlbum(existing);
                else await LoadDevices();
                RefreshCounts();
            });
            if (this.smokeFolder != null) await SmokeTest(this.smokeFolder);
        };
    }
    private async Task SmokeTest(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var sample=Path.Combine(folder,"synthetic-scan.png");
            using (var image=new OpenCvSharp.Mat(3507,2550,OpenCvSharp.MatType.CV_8UC3,OpenCvSharp.Scalar.White))
            {
                OpenCvSharp.Cv2.Rectangle(image,new OpenCvSharp.Rect(45,45,1200,1800),new OpenCvSharp.Scalar(100,150,190),-1);
                OpenCvSharp.Cv2.Rectangle(image,new OpenCvSharp.Rect(1305,45,1200,1800),new OpenCvSharp.Scalar(180,135,95),-1);
                OpenCvSharp.Cv2.Rectangle(image,new OpenCvSharp.Rect(375,1950,1800,1200),new OpenCvSharp.Scalar(100,160,100),-1);
                OpenCvSharp.Cv2.ImWrite(sample,image);
            }
            await SelectAlbum(store.OpenAlbum("Test Album",Path.Combine(folder,"output")));
            album!.Dpi=300; store.Save(album);
            batch=await engine.Import(album,sample,default); RefreshBatches(batch.Id); RefreshCounts();
            PhotoPicker.SelectedIndex = 1;
            var photoId=selected!.Id; var existingSource=SourceCanvas.Source;
            RotateSelected(1);RotateSelected(1);
            if(selected?.QuarterTurns!=2)throw new InvalidOperationException("Rapid double rotation lost an action.");
            await UndoLast();
            if(selected?.Id!=photoId || selected.QuarterTurns!=1 || !ReferenceEquals(existingSource,SourceCanvas.Source))
                throw new InvalidOperationException("Rotation did not preserve the selected photo and source preview.");
            if(SourceCanvas.SourceWidth!=2550 || SourceCanvas.SourceHeight!=3507 || SourceCanvas.Source!.PixelWidth!=1800)
                throw new InvalidOperationException("Source preview did not retain original crop coordinates while using a reduced display image.");
            engine.Rename(batch!,photoId,"Summer holiday");RefreshPhotos(photoId);
            if(Directory.GetFiles(album.Folder,"*.jpg").Length!=0)throw new InvalidOperationException("A draft was saved to the album before confirmation.");
            var originalBatch=batch!.Id;engine.Discard(batch);RefreshBatches();RefreshCounts();
            if(BatchPicker.Items.Cast<BatchItem>().Any(b=>b.Batch.Id==originalBatch)||PhotoPicker.Items.Count!=0)throw new InvalidOperationException("Discarded scan remained visible.");
            await UndoLast();
            await Task.Run(()=>engine.ApproveBatch(batch!));RefreshBatches(originalBatch);RefreshCounts();
            if(Directory.GetFiles(album.Folder,"*.jpg").Length!=3)throw new InvalidOperationException("Confirmation did not export exactly three photos.");
            var confirmedMenu=new ContextMenu();BuildPhotoMenu(confirmedMenu);
            if(confirmedMenu.Items.OfType<MenuItem>().Any(i=>(i.Header.ToString()!.StartsWith("Rotate")||i.Header.ToString()=="Remove photo")&&i.IsEnabled)||!confirmedMenu.Items.OfType<MenuItem>().Any(i=>i.Header.ToString()=="Rename photo…"&&i.IsEnabled))
                throw new InvalidOperationException("Confirmed-photo context menu exposed unavailable edits or disabled rename.");
            await UndoLast();PhotoPicker.SelectedItem=PhotoPicker.Items.Cast<PhotoItem>().First(i=>i.Photo.Id==photoId);
            if(Directory.GetFiles(album.Folder,"*.jpg").Length!=0)throw new InvalidOperationException("Undo confirmation left exported JPEGs behind.");
            await CheckPhotoViewer(folder,photoId);
            await Dispatcher.InvokeAsync(() => {},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            var bitmap=new RenderTargetBitmap((int)ActualWidth,(int)ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32); bitmap.Render(this);
            var encoder=new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using(var output=File.Create(Path.Combine(folder,"desktop.png"))) encoder.Save(output);
            File.WriteAllText(Path.Combine(folder,"desktop-check.txt"),$"Scanner: isolated UI test\nSaved: {SavedCount.Text}\nReview: {ReviewCount.Text}\nSource: {SourceCanvas.SourceWidth}x{SourceCanvas.SourceHeight}\nPreview: {PhotoPreview.Source != null}\nRapid double rotation and undo: passed\nRename, discard/undo, confirm/undo, draft-folder isolation: passed\nModal viewer, full-resolution load, zoom/fit, live rotation/undo and context-menu states: passed\n");
        }
        catch(Exception ex) { File.WriteAllText(Path.Combine(folder,"smoke-error.txt"),ex.ToString()); Environment.ExitCode=1; }
        Close();
    }
    private Task CheckPhotoViewer(string folder,string photoId)
    {
        var completion=new TaskCompletionSource();var viewer=CreatePhotoViewer();Exception? failure=null;
        var originalTurns=selected!.QuarterTurns;
        viewer.Loaded+=async(_,_)=>
        {
            try
            {
                var timer=Stopwatch.StartNew();while(!viewer.FullResolutionReady&&timer.Elapsed<TimeSpan.FromSeconds(10))await Task.Delay(20);
                if(!viewer.FullResolutionReady)throw new InvalidOperationException("The modal did not load the full-resolution crop.");
                if(viewer.Owner!=this)throw new InvalidOperationException("The enlarged viewer did not have the correct modal owner.");
                viewer.SetZoom(1);if(viewer.Zoom!=1||viewer.IsFit)throw new InvalidOperationException("Actual-size zoom failed.");
                viewer.ZoomBy(1.25);if(Math.Abs(viewer.Zoom-1.25)>.0001)throw new InvalidOperationException("Zoom-in failed.");
                viewer.ZoomBy(.8);if(Math.Abs(viewer.Zoom-1)>.0001)throw new InvalidOperationException("Zoom-out failed.");
                viewer.ApplyRotation(1);if(selected?.QuarterTurns!=(originalTurns+1)%4||!viewer.FullResolutionReady)throw new InvalidOperationException("Rotation in the modal lost its full-resolution image or did not update the photo.");
                await UndoLast();viewer.RefreshPhoto();if(selected?.Id!=photoId||selected.QuarterTurns!=originalTurns)throw new InvalidOperationException("Undo in the modal did not update the selected photo.");
                viewer.FitPhoto();if(!viewer.IsFit)throw new InvalidOperationException("Fit-to-window failed.");
                var menu=new ContextMenu();BuildPhotoMenu(menu);
                if(!menu.Items.OfType<MenuItem>().Any(i=>i.Header.ToString()=="Enlarge photo…"&&i.IsEnabled)||!menu.Items.OfType<MenuItem>().Any(i=>i.Header.ToString()=="Rotate left"&&i.IsEnabled))throw new InvalidOperationException("Draft context-menu actions were missing.");
                viewer.UpdateLayout();var bitmap=new RenderTargetBitmap((int)viewer.ActualWidth,(int)viewer.ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32);bitmap.Render(viewer);
                var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using(var output=File.Create(Path.Combine(folder,"viewer.png")))encoder.Save(output);
            }
            catch(Exception ex){failure=ex;}
            finally{viewer.Close();}
        };
        viewer.ShowDialog();if(failure!=null)completion.SetException(failure);else completion.SetResult();return completion.Task;
    }
    private async Task Run(Func<CancellationToken,Task> work)
    {
        if (busy) return;
        busy = true; operation = new(); SetBusy();
        try { await work(operation.Token); }
        catch (OperationCanceledException) { StatusText.Text = "Capture canceled. Transferred sources remain recoverable."; }
        catch (Exception ex)
        {
            File.AppendAllText(Path.Combine(store.DataFolder, "errors.log"), $"{DateTimeOffset.Now}: {ex}\n");
            StatusText.Text = ex.Message;
            MessageBox.Show(this, ex.Message, "Album Scanner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            operation.Dispose(); operation = null; busy = false; SetBusy(); RefreshCounts();
            if (album != null) RefreshBatches(batch?.Id);
            if (closeWhenDone) Close();
        }
    }
    private void SetBusy()
    {
        SetupPanel.IsEnabled = !busy; ScanButton.IsEnabled = !busy && album != null && DevicePicker.SelectedItem is ScanDevice;
        ImportButton.IsEnabled = !busy && album != null; RecoveryButton.IsEnabled = !busy && album != null;
        ReviewTools.IsEnabled = !busy && batch != null && File.Exists(batch.SourcePath) && batch.Status is not ("Discarded" or "Complete" or "Confirming");
        UndoButton.IsEnabled=!busy&&album!=null&&engine.NextUndo(album.Id)!=null;
        UndoButton.ToolTip=album==null?"Ctrl+Z":$"Undo {engine.NextUndo(album.Id)?.Label ?? "last action"} · Ctrl+Z";
        PhotoPicker.IsEnabled = !busy; BatchPicker.IsEnabled = !busy;
        SourceCanvas.Editable = ReviewTools.IsEnabled;
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
    private async Task LoadDevices()
    {
        loadingDevices = true;
        DeviceStatus.Text = "Looking for scanners…";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var devices = await scanner.Devices(Driver, timeout.Token);
            DevicePicker.ItemsSource = devices;
            DevicePicker.SelectedItem = devices.FirstOrDefault(d => d.ID == album?.ScannerId)
                ?? devices.FirstOrDefault(d => d.Name.Contains("(USB)", StringComparison.OrdinalIgnoreCase)) ?? devices.FirstOrDefault();
            if (devices.Count == 0) DeviceStatus.Text = "No scanner found. Check power and USB, or try another connection.";
            if (DevicePicker.SelectedItem is ScanDevice current) { SavePreferences(); await UpdateDeviceStatus(current); }
        }
        catch (Exception ex) { DeviceStatus.Text = $"Scanner discovery: {ex.Message}"; }
        finally { loadingDevices = false; }
        SetBusy();
    }
    private async void RefreshDevices(object sender, RoutedEventArgs e) => await Run(async _ => await LoadDevices());
    private async void DriverChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || updating) return;
        SavePreferences(); await Run(async _ => await LoadDevices());
    }
    private async void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || loadingDevices || DevicePicker.SelectedItem is not ScanDevice device) return;
        SavePreferences();
        await UpdateDeviceStatus(device);
    }
    private async Task UpdateDeviceStatus(ScanDevice device)
    {
        DeviceStatus.Text = "Checking scanner capabilities…";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var caps = await scanner.Capabilities(device, timeout.Token);
            if (!ReferenceEquals(DevicePicker.SelectedItem, device)) return;
            var area = caps.FlatbedCaps?.PageSizeCaps?.ScanArea;
            DeviceStatus.Text = area == null ? "Full-bed bounds unavailable. Try another driver." : $"Connected · {area.WidthInMm:F1} × {area.HeightInMm:F1} mm\nColor flatbed · {string.Join(", ", caps.FlatbedCaps?.DpiCaps?.CommonValues ?? [])} dpi";
        }
        catch (Exception ex) { DeviceStatus.Text = $"Could not read scanner capabilities: {ex.Message}"; }
        SetBusy();
    }
    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose an album destination", InitialDirectory = Directory.Exists(OutputFolder.Text) ? OutputFolder.Text : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) };
        if (dialog.ShowDialog(this) == true) OutputFolder.Text = dialog.FolderName;
    }
    private async void OpenAlbum(object sender, RoutedEventArgs e)
    {
        await Run(async _ =>
        {
            var opened = store.OpenAlbum(AlbumName.Text, OutputFolder.Text);
            updating = true; AlbumPicker.ItemsSource = store.Albums(); AlbumPicker.SelectedItem = AlbumPicker.Items.Cast<Album>().First(a => a.Id == opened.Id); updating = false;
            await SelectAlbum(opened);
        });
    }
    private async void AlbumChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || updating || AlbumPicker.SelectedItem is not Album picked) return;
        await Run(async _ => await SelectAlbum(picked));
    }
    private async Task SelectAlbum(Album value)
    {
        album = value; batch = null; selected = null; updating = true;
        AlbumName.Text = value.Name; OutputFolder.Text = value.Folder;
        DriverPicker.SelectedIndex = value.Driver == (int)NAPS2.Scan.Driver.Twain ? 1 : value.Driver == (int)NAPS2.Scan.Driver.Escl ? 2 : 0;
        ModePicker.SelectedIndex = (int)value.Mode; DpiPicker.SelectedIndex = value.Dpi == 300 ? 0 : value.Dpi == 1200 ? 2 : 1;
        updating = false; File.WriteAllText(settingsPath, value.Id);
        await LoadDevices(); await engine.Recover(value); RefreshBatches(); RefreshCounts();
        StatusText.Text = $"{value.Name} is ready. F5 scans the next batch.";
    }
    private void PreferencesChanged(object sender, SelectionChangedEventArgs e) { if (initialized && !updating) SavePreferences(); }
    private void SavePreferences()
    {
        if (album == null || updating) return;
        album.Driver = (int)Driver; album.ScannerId = (DevicePicker.SelectedItem as ScanDevice)?.ID;
        album.Dpi = int.Parse(((ComboBoxItem)DpiPicker.SelectedItem).Tag.ToString()!); album.Mode = (ScanMode)ModePicker.SelectedIndex; store.Save(album);
    }
    private async void ScanClicked(object sender, RoutedEventArgs e) => await StartScan();
    private async Task StartScan()
    {
        if (album == null || DevicePicker.SelectedItem is not ScanDevice device || busy) return;
        SavePreferences(); await Run(async token => { batch = await engine.Scan(album, device, token); RefreshBatches(batch.Id); });
    }
    private void CancelClicked(object sender, RoutedEventArgs e) { operation?.Cancel(); StatusText.Text = "Cancel requested. Waiting for the scanner to finish its current transfer…"; }
    private async void ImportClicked(object sender, RoutedEventArgs e)
    {
        if (album == null) return;
        var dialog = new OpenFileDialog { Title = "Import a full-bed scan", Filter = "Scanned images|*.png;*.tif;*.tiff;*.jpg;*.jpeg;*.bmp" };
        if (dialog.ShowDialog(this) == true) await Run(async token => { batch = await engine.Import(album, dialog.FileName, token); RefreshBatches(batch.Id); });
    }
    private async void RecoverClicked(object sender, RoutedEventArgs e) { if (album != null) await Run(async _ => { await engine.Recover(album); RefreshBatches(batch?.Id); StatusText.Text = "Recovery finished. Check any remaining review reasons."; }); }
    private void OpenOutput(object sender, RoutedEventArgs e) { if (album != null) Process.Start(new ProcessStartInfo("explorer.exe", album.Folder) { UseShellExecute = true }); }
    private void RefreshCounts()
    {
        var counts=album==null?(Saved:0,Review:0):store.Counts(album.Id);
        SavedCount.Text=counts.Saved.ToString();ReviewCount.Text=counts.Review.ToString();StorageCount.Text=$"{store.SourceBytes()/1024d/1024:F1} MB";
        SetBusy();
    }
    private void RefreshBatches(string? preferred = null)
    {
        if (album == null) return;
        var preferredPhoto = selected?.Id;
        var items = store.Batches(album.Id).OrderByDescending(b => b.Created).Select(b => new BatchItem(b)).ToList();
        updatingBatches = true;
        BatchPicker.ItemsSource = items;
        BatchPicker.SelectedItem = items.FirstOrDefault(i => i.Batch.Id == preferred) ?? items.FirstOrDefault(i => i.Batch.Status != "Complete" && i.Batch.Status != "Discarded") ?? items.FirstOrDefault();
        updatingBatches = false;
        if (BatchPicker.SelectedItem is BatchItem current) ShowBatch(current.Batch, preferredPhoto);
        if (items.Count == 0) { batch = null; selected=null;displayedSource = null; SourceCanvas.Source = null; SourceCanvas.Photos = []; SourceCanvas.InvalidateVisual(); PhotoPicker.ItemsSource = null; PhotoPreview.Source = null;PhotoDetails.Text=""; PlacementGuide.Visibility = Visibility.Visible; ReviewReasons.Text = "Place your photos and press Scan. Save them to your album with Confirm batch."; }
    }
    private void BatchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || updatingBatches || BatchPicker.SelectedItem is not BatchItem item) return;
        ShowBatch(item.Batch, null);
    }
    private void ShowBatch(ScanBatch value, string? preferredPhoto)
    {
        batch = value; selected = null;
        if (!File.Exists(batch.SourcePath)) { displayedSource = null; SourceCanvas.Source = null; }
        else if (displayedSource != batch.SourcePath)
        {
            using var input = File.OpenRead(batch.SourcePath);
            var header = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            SourceCanvas.SourceWidth = header.PixelWidth; SourceCanvas.SourceHeight = header.PixelHeight;
            SourceCanvas.Source = LoadBitmap(batch.SourcePath, Math.Min(1800, header.PixelWidth)); displayedSource = batch.SourcePath;
        }
        PlacementGuide.Visibility = SourceCanvas.Source == null && batch.Status != "Complete" ? Visibility.Visible : Visibility.Collapsed;
        RefreshPhotos(preferredPhoto); SetBusy();
    }
    private void RefreshPhotos(string? preferred = null,bool refreshCounts=true)
    {
        if (batch == null) return;
        var photos = store.Photos(batch.Id).Where(p => !p.Deleted).ToList();
        SourceCanvas.Photos = photos; SourceCanvas.Selected = null; SourceCanvas.InvalidateVisual();
        var items = photos.Select(p => new PhotoItem(p, PhotoImage(p,250))).ToList(); PhotoPicker.ItemsSource = items;
        PhotoPicker.SelectedItem = items.FirstOrDefault(i => i.Photo.Id == preferred) ?? items.FirstOrDefault();
        if (items.Count == 0) { selected = null; PhotoPreview.Source = null; PhotoDetails.Text = "No photos detected. Reposition your photos and scan again."; UpdateReasons(); }
        if(refreshCounts)RefreshCounts();else SetBusy();
    }
    private void PhotoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || PhotoPicker.SelectedItem is not PhotoItem item) return;
        selected = item.Photo; SourceCanvas.Selected = selected; SourceCanvas.InvalidateVisual();
        PhotoPreview.Source = PhotoImage(selected,1200);
        PhotoDetails.Text = $"{Path.GetFileName(selected.OutputPath)}\n{selected.Width:N0} × {selected.Height:N0} pixels · {(selected.Approved ? "Saved to album" : "Not saved to album yet")}";
        UpdateReasons();
    }
    private void UpdateReasons()
    {
        if (batch == null) return;
        ReviewReasons.Text = batch.Status == "Complete" ? "Saved to your album. Ctrl+Z can undo confirmation during this session." : string.Join("  •  ", batch.Reasons.Concat(selected?.Reasons ?? []).Distinct());
        EditorHint.Text = batch.Status == "Complete" ? "Right-click or F2 to rename a photo. Undo history clears when the app closes." : "Drag corners to adjust. F2 renames. Ctrl+Z undoes an action. Photos save only when you confirm.";
    }
    internal static BitmapSource LoadBitmap(string path, int decodeWidth = 0)
    {
        using var stream = File.OpenRead(path); var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad; image.StreamSource = stream;
        if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth; image.EndInit(); image.Freeze(); return image;
    }
    private BitmapSource? PhotoImage(Photo photo,int width)
    {
        var path=photo.Approved?photo.OutputPath:photo.PreviewPath;if(path==null||!File.Exists(path))return null;
        var key=$"{path}|{width}|{(photo.Approved?photo.Hash:photo.PreviewKey)}";
        if(!imageCache.TryGetValue(key,out var image)){image=LoadBitmap(path,width);if(imageCache.Count>80)imageCache.Clear();imageCache[key]=image;}
        if(photo.Approved||photo.QuarterTurns%4==0)return image;
        var rotated=new TransformedBitmap(image,new System.Windows.Media.RotateTransform(photo.QuarterTurns*90));rotated.Freeze();return rotated;
    }
    private async void RedetectClicked(object sender,RoutedEventArgs e)
    {
        if(album==null || batch==null) return;
        await Run(async _=>{ await Task.Run(()=>engine.RefreshDetection(album,batch)); RefreshPhotos(); });
    }
    private void RotateClicked(object sender, RoutedEventArgs e)=>RotateSelected(int.Parse(((Button)sender).Tag.ToString()!));
    private void RotateSelected(int turns)
    {
        if(!CanEditSelected)return;
        try{var id=selected!.Id;engine.Rotate(batch!,id,turns);RefreshPhotos(id,false);StatusText.Text="Rotation ready · Ctrl+Z to undo.";}
        catch(Exception ex){ShowError(ex);}
    }
    private async void RemoveClicked(object sender, RoutedEventArgs e)
    {
        if (selected == null || batch == null) return;
        var photo = selected; await Run(async _ => { await Task.Run(() => engine.Remove(batch, photo)); RefreshPhotos(); });
    }
    private async void ApproveClicked(object sender, RoutedEventArgs e)
    {
        if (batch == null) return;
        await Run(async _ => { await Task.Run(() => engine.ApproveBatch(batch)); StatusText.Text = "Batch saved to your album · Ctrl+Z to undo confirmation."; });
    }
    private async void DiscardClicked(object sender, RoutedEventArgs e)
    {
        if (batch == null) return;
        await Run(async _ => {await Task.Run(() => engine.Discard(batch));batch=null;selected=null;RefreshBatches();StatusText.Text="Scan discarded · Ctrl+Z to restore.";});
    }
    private async void UndoClicked(object sender,RoutedEventArgs e)=>await UndoLast();
    private async Task UndoLast()
    {
        if(busy||album==null)return;var label=engine.NextUndo(album.Id)?.Label;if(label==null)return;
        await Run(async _=>{var restored=await Task.Run(()=>engine.Undo(album.Id));batch=restored?.Status=="Discarded"?null:restored;RefreshBatches(batch?.Id);StatusText.Text=$"Undid {label.ToLowerInvariant()}.";});
    }
    private void RenameClicked(object sender,RoutedEventArgs e)=>RenameSelected();
    private void PhotoRightClicked(object sender,MouseButtonEventArgs e){if(sender is ListBoxItem item)item.IsSelected=true;}
    private void RenameSelected(Window? dialogOwner=null)
    {
        if(busy||batch==null||selected==null)return;var dialog=new RenamePhotoDialog(Path.GetFileNameWithoutExtension(selected.OutputPath)){Owner=dialogOwner??this};
        if(dialog.ShowDialog()!=true)return;
        try{var id=selected.Id;engine.Rename(batch,id,dialog.PhotoName);RefreshPhotos(id,false);StatusText.Text="Photo renamed · Ctrl+Z to undo.";}catch(Exception ex){ShowError(ex);}
    }
    private void PreviewDoubleClicked(object sender,MouseButtonEventArgs e){if(e.ClickCount==2){e.Handled=true;OpenPhotoViewer();}}
    private void ThumbnailDoubleClicked(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject element&&ItemsControl.ContainerFromElement(PhotoPicker,element) is ListBoxItem){e.Handled=true;OpenPhotoViewer();}
    }
    private void OpenPhotoViewer()
    {
        if(busy||selected==null||batch==null||PhotoPreview.Source==null)return;
        CreatePhotoViewer().ShowDialog();
    }
    private PhotoViewerWindow CreatePhotoViewer()
    {
        var id=selected!.Id;var originalBatch=batch!.Id;
        PhotoViewerState? State()
        {
            if(selected?.Id!=id||batch?.Id!=originalBatch)return null;
            var preview=PhotoImage(selected,1200);if(preview==null)return null;
            var photo=JsonData.Read<Photo>(JsonData.Write(selected));var source=JsonData.Read<ScanBatch>(JsonData.Write(batch));
            return new PhotoViewerState
            {
                PhotoId=id,Name=Path.GetFileName(photo.OutputPath),Width=photo.Width,Height=photo.Height,Preview=preview,
                QuarterTurns=photo.Approved?0:photo.QuarterTurns,CanEdit=CanEditSelected,CanRename=!busy,
                CanUndo=!busy&&album!=null&&engine.NextUndo(album.Id)!=null,
                ImageKey=photo.Approved?$"{photo.Id}|saved|{photo.OutputPath}|{photo.Hash}":$"{photo.Id}|draft|{photo.PreviewKey}",
                LoadFullImage=token=>PhotoViewerState.LoadUnrotated(source,photo,token)
            };
        }
        return new PhotoViewerWindow(State,RotateSelected,owner=>RenameSelected(owner),UndoLast,RemoveSelected){Owner=this};
    }
    private Task RemoveSelected()=>selected==null||batch==null?Task.CompletedTask:Run(async _=>{var photo=selected;await Task.Run(()=>engine.Remove(batch,photo));RefreshPhotos();});
    private void PhotoMenuOpening(object sender,ContextMenuEventArgs e)
    {
        if(sender is not FrameworkElement element||element.ContextMenu==null)return;
        if(busy||selected==null){e.Handled=true;return;}
        BuildPhotoMenu(element.ContextMenu);
    }
    private void BuildPhotoMenu(ContextMenu menu)
    {
        menu.Items.Clear();void Add(string title,Action action,bool enabled=true,string shortcut=""){var item=new MenuItem{Header=title,IsEnabled=enabled,InputGestureText=shortcut};item.Click+=(_,_)=>action();menu.Items.Add(item);}
        Add("Enlarge photo…",OpenPhotoViewer,PhotoPreview.Source!=null,"Enter");menu.Items.Add(new Separator());
        Add("Rotate left",()=>RotateSelected(-1),CanEditSelected);Add("Rotate right",()=>RotateSelected(1),CanEditSelected);Add("Rotate 180°",()=>RotateSelected(2),CanEditSelected);menu.Items.Add(new Separator());
        Add("Rename photo…",()=>RenameSelected(),!busy&&selected!=null,"F2");
        Add("Undo last action",async()=>await UndoLast(),!busy&&album!=null&&engine.NextUndo(album.Id)!=null,"Ctrl+Z");
        Add("Remove photo",async()=>await RemoveSelected(),CanEditSelected);
    }
    private void ShowError(Exception ex){StatusText.Text=ex.Message;MessageBox.Show(this,ex.Message,"Album Scanner",MessageBoxButton.OK,MessageBoxImage.Information);}
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (busy) { e.Cancel = true; closeWhenDone = true; operation?.Cancel(); StatusText.Text = "Finishing the current transfer before closing. Pending work will be saved."; return; }
        engine.Dispose(); scanner.Dispose(); store.Dispose();
    }
    private sealed class SmokeScanner : IScannerService
    {
        public Task<List<ScanDevice>> Devices(Driver driver, CancellationToken token) => Task.FromResult(new List<ScanDevice>());
        public Task<ScanCaps> Capabilities(ScanDevice device, CancellationToken token) => Task.FromResult(new ScanCaps());
        public Task Capture(ScanDevice device,int dpi,string path,CancellationToken token) => throw new InvalidOperationException("UI smoke tests do not access scanner hardware.");
        public void Dispose() { }
    }
}
