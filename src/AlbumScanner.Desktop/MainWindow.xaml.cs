using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Media;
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
    private WindowState reviewWindowState;
    private double edgeZoom = 1;
    private (Point Pointer, Point Offset)? edgePan;
    private const double EdgeZoomStep = 1.25;
    private string? displayedSource;
    private readonly Dictionary<string,BitmapSource> imageCache = [];
    private readonly string settingsPath;
    private readonly string? smokeFolder;
    private bool CanEditSelected=>!busy&&selected!=null&&batch!=null&&batch.Status is not("Complete" or "Discarded" or "Confirming")&&File.Exists(selected.SourceFor(batch));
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
        SourceCanvas.Selection += photo =>
        {
            PhotoPicker.SelectedItem = PhotoPicker.Items.Cast<PhotoItem>().FirstOrDefault(i => i.Photo.Id == photo.Id);
            if (ReviewLayout.IsVisible) PhotoPicker.Focus();
        };
        SourceCanvas.Edited += async photo => await Run(async _ => { await Task.Run(() => engine.Edit(batch!, photo)); RefreshPhotos(photo.Id); });
        OutputFolder.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Scanned Albums", "Family");
        PreviewKeyDown += async (_, e) =>
        {
            if(e.OriginalSource is TextBox)return;
            if(e.Key==Key.Z&&Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){e.Handled=true;await UndoLast();}
            else if (MaximizedEdges.IsVisible)
            {
                if (e.Key == Key.Space && (SourceCanvas.IsMouseOver || edgePan != null))
                {
                    e.Handled = true;
                    Mouse.UpdateCursor();
                }
                else if (e.Key == Key.Escape && !SourceCanvas.IsMouseCaptured)
                {
                    e.Handled = true;
                    SetEdgeEditorMaximized(false);
                }
                else if (e.Key is Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus or Key.D0 or Key.NumPad0)
                {
                    e.Handled = true;
                    SetEdgeZoom(e.Key switch
                    {
                        Key.Add or Key.OemPlus => edgeZoom * EdgeZoomStep,
                        Key.Subtract or Key.OemMinus => edgeZoom / EdgeZoomStep,
                        _ => 1
                    });
                }
            }
            else if(e.Key==Key.F2){e.Handled=true;RenameSelected();}
            else if(e.Key==Key.F5&&!busy){e.Handled=true;await StartScan();}
            else if(e.Key==Key.Enter&&PhotoPicker.IsKeyboardFocusWithin){e.Handled=true;OpenPhotoViewer();}
            else if (Keyboard.Modifiers == ModifierKeys.None && !SourceCanvas.IsMouseCaptured)
            {
                if (e.Key == Key.Tab && !busy && PhotoPicker.IsKeyboardFocusWithin && PhotoPicker.Items.Count > 1)
                {
                    e.Handled = true;
                    SelectNextPhoto();
                }
                else if ((e.Key is Key.Left or Key.Right) && e.OriginalSource is not ComboBox && CanEditSelected)
                {
                    e.Handled = true;
                    var keepPhotoFocus = PhotoPicker.IsKeyboardFocusWithin;
                    RotateSelected(e.Key == Key.Left ? -1 : 1);
                    if (keepPhotoFocus) PhotoPicker.Focus();
                }
            }
        };
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key != Key.Space || !MaximizedEdges.IsVisible) return;
            if (edgePan != null) e.Handled = true;
            EndEdgePan();
        };
        Deactivated += (_, _) => EndEdgePan();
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
            PhotoPicker.SelectedIndex = PhotoPicker.Items.Count - 1;
            SelectNextPhoto();
            if (PhotoPicker.SelectedIndex != 0) throw new InvalidOperationException("Photo selection did not wrap to the first photo.");
            SelectNextPhoto();
            if (PhotoPicker.SelectedIndex != 1) throw new InvalidOperationException("Photo selection did not advance to the next photo.");
            var photoId=selected!.Id; var existingSource=SourceCanvas.Source;
            UpdateLayout();
            var reviewHeight = SourceCanvas.ActualHeight;
            if (!MaximizeEdgesButton.IsVisible || MaximizeEdgesButton.Parent != ReviewEdgeHost.Parent)
                throw new InvalidOperationException("The maximize button was not overlaid on the scan preview.");
            SetEdgeEditorMaximized(true);
            await Dispatcher.InvokeAsync(UpdateLayout, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (MaximizedEdgeHost.Content != EdgePane || SourceCanvas.ActualHeight <= reviewHeight ||
                SourceCanvas.Selected?.Id != photoId || !ReferenceEquals(existingSource, SourceCanvas.Source))
                throw new InvalidOperationException("The maximized edge editor did not enlarge the selected scan.");
            var fitScale = SourceCanvas.Scale;
            SetEdgeZoom(2);
            UpdateLayout();
            if (Math.Abs(SourceCanvas.Scale / fitScale - 2) > .01 || MaximizedEdgeHost.VerticalOffset <= 0 ||
                SourceCanvas.Selected?.Id != photoId)
                throw new InvalidOperationException("Edge zoom did not magnify the selected scan around the viewport center.");
            var corners = selected!.Corners.ToArray();
            var offset = MaximizedEdgeHost.VerticalOffset;
            edgePan = (new Point(100, 100), new Point(MaximizedEdgeHost.HorizontalOffset, offset));
            PanEdgesTo(new Point(100, 60));
            UpdateLayout();
            if (Math.Abs(MaximizedEdgeHost.VerticalOffset - offset - 40) > .01 || !corners.SequenceEqual(selected.Corners))
                throw new InvalidOperationException("Panning did not move the zoomed scan independently of its crop corners.");
            EndEdgePan();
            SetEdgeZoom(1);
            UpdateLayout();
            if (Math.Abs(SourceCanvas.Scale / fitScale - 1) > .01 || MaximizedEdgeHost.VerticalOffset != 0)
                throw new InvalidOperationException("Fit did not reset edge zoom and scrolling.");
            SetEdgeEditorMaximized(false);
            if (ReviewEdgeHost.Child != EdgePane || !ReviewLayout.IsVisible)
                throw new InvalidOperationException("The edge editor did not return to the review layout.");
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
            if (!ResumeButton.IsEnabled || ReleaseOriginalButton.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Completed batch controls were unavailable.");
            var completed = batch!;
            await ResumeSelected();
            if (batch?.PublishedPhotos == null || !FindEdgesButton.IsEnabled || !ReviewTools.IsEnabled)
                throw new InvalidOperationException("The completed batch did not reopen with its full scan.");
            var resumedPhoto = selected!.Id;
            RotateSelected(1);
            if (selected?.Id != resumedPhoto || Directory.GetFiles(album.Folder, "*.jpg").Length != 3)
                throw new InvalidOperationException("Revised rotation changed saved files before confirmation.");
            await UndoLast();
            await UndoLast();
            if (batch?.Status != "Complete" || batch.Id != completed.Id)
                throw new InvalidOperationException("Undo did not restore the completed batch.");
            await UndoLast();PhotoPicker.SelectedItem=PhotoPicker.Items.Cast<PhotoItem>().First(i=>i.Photo.Id==photoId);
            if(Directory.GetFiles(album.Folder,"*.jpg").Length!=0)throw new InvalidOperationException("Undo confirmation left exported JPEGs behind.");
            await CheckPhotoViewer(folder,photoId);
            var checkAlert = Dispatcher.InvokeAsync(() =>
            {
                var alert = OwnedWindows.OfType<Window>().Single(window => window.Title == "Scan complete");
                try
                {
                    if (!alert.IsVisible || !alert.Topmost || alert.IsEnabled == false)
                        throw new InvalidOperationException("The scan-complete alert was not visible above other windows.");
                }
                finally { alert.Close(); }
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            ShowScanCompleteAlert();
            await checkAlert;
            await Dispatcher.InvokeAsync(() => {},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            UpdateLayout();
            var bitmap=new RenderTargetBitmap((int)ActualWidth,(int)ActualHeight,96,96,System.Windows.Media.PixelFormats.Pbgra32); bitmap.Render(this);
            var encoder=new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using(var output=File.Create(Path.Combine(folder,"desktop.png"))) encoder.Save(output);
            File.WriteAllText(Path.Combine(folder,"desktop-check.txt"),$"Scanner: isolated UI test\nSaved: {SavedCount.Text}\nReview: {ReviewCount.Text}\nSource: {SourceCanvas.SourceWidth}x{SourceCanvas.SourceHeight}\nPreview: {PhotoPreview.Source != null}\nRapid double rotation and undo: passed\nRename, discard/undo, confirm/undo, draft-folder isolation: passed\nResume completed batch, rotate draft, restore completed state: passed\nModal viewer, full-resolution load, zoom/fit, live rotation/undo and context-menu states: passed\nFloating maximize button, edge zoom and pan, and scan-complete alert: passed\n");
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
        bool complete = batch?.Status == "Complete";
        bool revising = batch?.PublishedPhotos != null;
        ReviewTools.Visibility = complete ? Visibility.Collapsed : Visibility.Visible;
        CompletedTools.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
        ReviewTools.IsEnabled = !busy && batch != null && (batch.HasFullScan || revising) && batch.Status is not ("Discarded" or "Complete" or "Confirming");
        ResumeButton.IsEnabled = !busy && complete && engine.CanResume(batch!);
        ReleaseOriginalButton.Visibility = complete && engine.RetainedOriginalBytes(batch!) > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReleaseOriginalButton.IsEnabled = !busy;
        FindEdgesButton.IsEnabled = batch?.HasFullScan == true;
        ConfirmButton.Content = revising ? "Confirm edits" : "Confirm batch";
        DiscardButton.Content = revising ? "Discard edits" : "Discard scan";
        SaveCopyButton.Visibility = revising ? Visibility.Visible : Visibility.Collapsed;
        SaveCopyButton.IsEnabled = CanEditSelected;
        UndoButton.IsEnabled=!busy&&album!=null&&engine.NextUndo(album.Id)!=null;
        UndoButton.ToolTip=album==null?"Ctrl+Z":$"Undo {engine.NextUndo(album.Id)?.Label ?? "last action"} · Ctrl+Z";
        PhotoPicker.IsEnabled = !busy; BatchPicker.IsEnabled = !busy;
        SourceCanvas.Editable = CanEditSelected;
        MaximizeEdgesButton.IsEnabled = SourceCanvas.Editable && SourceCanvas.Source != null;
        MaximizeEdgesButton.Visibility = SourceCanvas.Source == null ? Visibility.Collapsed : Visibility.Visible;
        if (MaximizedEdges.IsVisible && SourceCanvas.Source == null) SetEdgeEditorMaximized(false);
        BusyProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
    private void MaximizeEdgesClicked(object sender, RoutedEventArgs e) => SetEdgeEditorMaximized(true);
    private void RestoreEdgesClicked(object sender, RoutedEventArgs e) => SetEdgeEditorMaximized(false);
    private void SetEdgeEditorMaximized(bool maximized)
    {
        if (maximized)
        {
            reviewWindowState = WindowState;
            ReviewEdgeHost.Child = null;
            MaximizedEdgeHost.Content = EdgePane;
            ReviewLayout.Visibility = Visibility.Collapsed;
            MaximizedEdges.Visibility = Visibility.Visible;
            WindowState = WindowState.Maximized;
            MaximizedEdgeHost.Focus();
        }
        else
        {
            EndEdgePan();
            MaximizedEdgeHost.Content = null;
            edgeZoom = 1;
            EdgePane.ClearValue(WidthProperty);
            EdgePane.ClearValue(HeightProperty);
            ReviewEdgeHost.Child = EdgePane;
            MaximizedEdges.Visibility = Visibility.Collapsed;
            ReviewLayout.Visibility = Visibility.Visible;
            WindowState = reviewWindowState;
            MaximizeEdgesButton.Focus();
        }
    }
    private void EdgeZoomClicked(object sender, RoutedEventArgs e) =>
        SetEdgeZoom(((Button)sender).Tag switch
        {
            "In" => edgeZoom * EdgeZoomStep,
            "Out" => edgeZoom / EdgeZoomStep,
            _ => 1
        });

    private void EdgeMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!EdgePane.IsMouseOver) return;
        e.Handled = true;
        SetEdgeZoom(e.Delta > 0 ? edgeZoom * EdgeZoomStep : edgeZoom / EdgeZoomStep, e.GetPosition(MaximizedEdgeHost));
    }

    private void EdgeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!SourceCanvas.IsMouseOver || SourceCanvas.IsMouseCaptured || !Keyboard.IsKeyDown(Key.Space)) return;
        e.Handled = true;
        var viewport = MaximizedEdgeHost;
        if (!viewport.CaptureMouse()) return;
        edgePan = (e.GetPosition(viewport), new Point(viewport.HorizontalOffset, viewport.VerticalOffset));
        Mouse.UpdateCursor();
    }

    private void EdgeMouseMove(object sender, MouseEventArgs e)
    {
        if (edgePan == null) return;
        e.Handled = true;
        if (e.LeftButton == MouseButtonState.Pressed && Keyboard.IsKeyDown(Key.Space))
            PanEdgesTo(e.GetPosition(MaximizedEdgeHost));
        else
            EndEdgePan();
    }

    private void PanEdgesTo(Point pointer)
    {
        if (edgePan is not { } start) return;
        var offset = start.Offset + (start.Pointer - pointer);
        MaximizedEdgeHost.ScrollToHorizontalOffset(offset.X);
        MaximizedEdgeHost.ScrollToVerticalOffset(offset.Y);
    }

    private void EdgeMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (edgePan == null) return;
        e.Handled = true;
        EndEdgePan();
    }

    private void EdgeLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (e.OriginalSource == MaximizedEdgeHost) edgePan = null;
    }

    private void EndEdgePan()
    {
        edgePan = null;
        if (MaximizedEdgeHost.IsMouseCaptured) MaximizedEdgeHost.ReleaseMouseCapture();
        Mouse.UpdateCursor();
    }

    private void EdgeQueryCursor(object sender, QueryCursorEventArgs e)
    {
        if (edgePan == null && (!SourceCanvas.IsMouseOver || SourceCanvas.IsMouseCaptured || !Keyboard.IsKeyDown(Key.Space))) return;
        e.Cursor = Cursors.Hand;
        e.Handled = true;
    }

    private void EdgeViewportChanged(object sender, ScrollChangedEventArgs e)
    {
        if (MaximizedEdges.IsVisible && (e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0))
            ResizeEdgePane();
    }

    private void ResizeEdgePane()
    {
        if (SourceCanvas.Source == null) return;
        var width = MaximizedEdgeHost.ViewportWidth;
        var height = MaximizedEdgeHost.ViewportHeight;
        var scale = SourceCanvas.FitScale(width, height) * edgeZoom;
        EdgePane.Width = Math.Max(width, SourceCanvas.SourceWidth * scale + 2 * CropCanvas.ImageMargin);
        EdgePane.Height = Math.Max(height, SourceCanvas.SourceHeight * scale + 2 * CropCanvas.ImageMargin);
    }

    private void SetEdgeZoom(double zoom, Point? pointer = null)
    {
        if (SourceCanvas.Source == null || SourceCanvas.IsMouseCaptured || edgePan != null) return;
        var viewport = MaximizedEdgeHost;
        var width = viewport.ViewportWidth;
        var height = viewport.ViewportHeight;
        var anchor = pointer ?? new Point(width / 2, height / 2);
        var previousScale = SourceCanvas.FitScale(width, height) * edgeZoom;
        edgeZoom = Math.Max(1, ViewerZoom.Clamp(zoom));
        var scale = SourceCanvas.FitScale(width, height) * edgeZoom;
        var margin = CropCanvas.ImageMargin;
        var x = ViewerZoom.AnchoredOffset(viewport.HorizontalOffset, anchor.X - margin, width - 2 * margin,
            SourceCanvas.SourceWidth, previousScale, scale);
        var y = ViewerZoom.AnchoredOffset(viewport.VerticalOffset, anchor.Y - margin, height - 2 * margin,
            SourceCanvas.SourceHeight, previousScale, scale);
        ResizeEdgePane();
        viewport.ScrollToHorizontalOffset(x);
        viewport.ScrollToVerticalOffset(y);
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
        SavePreferences();
        var scanReady = false;
        await Run(async token =>
        {
            batch = await engine.Scan(album, device, token);
            RefreshBatches(batch.Id);
            scanReady = true;
        });
        if (!scanReady || closeWhenDone) return;
        ShowScanCompleteAlert();
        if (PhotoPicker.Items.Count > 0) PhotoPicker.Focus();
    }
    private void ShowScanCompleteAlert()
    {
        var alert = new Window
        {
            Owner = this,
            Title = "Scan complete",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Topmost = true
        };
        var content = new StackPanel { Margin = new Thickness(24) };
        content.Children.Add(new TextBlock { Text = "The scan is ready for review.", Margin = new Thickness(0, 0, 0, 16) });
        var review = new Button { Content = "Review scan", IsDefault = true, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        review.Click += (_, _) => alert.Close();
        content.Children.Add(review);
        alert.Content = content;

        using var sound = Application.GetResourceStream(new Uri("Sounds/ScanComplete.wav", UriKind.Relative)).Stream;
        using var chime = new SoundPlayer(sound);
        alert.Loaded += (_, _) =>
        {
            review.Focus();
            chime.Play();
        };
        alert.ShowDialog();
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
        DisplaySource(batch.SourcePath);
        RefreshPhotos(preferredPhoto); SetBusy();
    }
    private void DisplaySource(string path)
    {
        if (displayedSource == path && File.Exists(path)) return;
        displayedSource = null;
        SourceCanvas.Source = null;
        if (!File.Exists(path)) return;
        var (width, height) = ReviewPreviews.Dimensions(path);
        SourceCanvas.SourceWidth = width;
        SourceCanvas.SourceHeight = height;
        SourceCanvas.Source = LoadBitmap(path, Math.Min(1800, width));
        displayedSource = path;
        if (MaximizedEdges.IsVisible) SetEdgeZoom(1);
    }
    private void RefreshPhotos(string? preferred = null,bool refreshCounts=true)
    {
        if (batch == null) return;
        var photos = store.Photos(batch.Id).Where(p => !p.Deleted).ToList();
        SourceCanvas.Photos = photos; SourceCanvas.Selected = null; SourceCanvas.InvalidateVisual();
        var items = photos.Select(p => new PhotoItem(p, PhotoImage(p,250))).ToList(); PhotoPicker.ItemsSource = items;
        PhotoPicker.SelectedItem = items.FirstOrDefault(i => i.Photo.Id == preferred) ?? items.FirstOrDefault();
        if (items.Count == 0) { selected = null; PhotoPreview.Source = null; PhotoDetails.Text = "No photos detected. Reposition your photos and scan again."; UpdateReasons(); }
        PlacementGuide.Visibility = SourceCanvas.Source == null && batch.Status != "Complete" && batch.PublishedPhotos == null ? Visibility.Visible : Visibility.Collapsed;
        if(refreshCounts)RefreshCounts();else SetBusy();
    }
    private void PhotoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || PhotoPicker.SelectedItem is not PhotoItem item) return;
        selected = item.Photo; SourceCanvas.Selected = selected; SourceCanvas.InvalidateVisual();
        if (batch?.PublishedPhotos != null && !batch.HasFullScan)
        {
            DisplaySource(selected.SourceFor(batch));
            SourceCanvas.Photos = File.Exists(selected.SourceFor(batch)) ? [selected] : [];
            SourceCanvas.InvalidateVisual();
        }
        PhotoPreview.Source = PhotoImage(selected,1200);
        PhotoDetails.Text = $"{Path.GetFileName(selected.OutputPath)}\n{selected.Width:N0} × {selected.Height:N0} pixels · {(selected.Approved ? "Saved to album" : "Not saved to album yet")}";
        UpdateReasons(); SetBusy();
    }
    private void SelectNextPhoto()
    {
        PhotoPicker.SelectedIndex = (PhotoPicker.SelectedIndex + 1) % PhotoPicker.Items.Count;
        PhotoPicker.ScrollIntoView(PhotoPicker.SelectedItem);
    }
    private void UpdateReasons()
    {
        if (batch == null) return;
        ReviewReasons.Text = batch.Status switch
        {
            "Complete" when batch.HasFullScan => "Original scan available. Resume editing to adjust crops and rotations.",
            "Complete" => "Full scan unavailable. Available JPEGs can be rotated or cropped further.",
            _ when batch.PublishedPhotos != null && !batch.HasFullScan => "Editing saved JPEG pixels. Drag the crop corners inward or rotate. The full scan is unavailable.",
            _ => string.Join("  •  ", batch.Reasons.Concat(selected?.Reasons ?? []).Distinct())
        };
        EditorHint.Text = batch.Status == "Complete"
            ? "Tab in thumbnails selects the next photo. Right-click or F2 to rename. Undo history clears when the app closes."
            : "Tab in thumbnails selects the next photo. ←/→ rotate. Drag corners to adjust. F2 renames. Ctrl+Z undoes. Photos save only when you confirm.";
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
        await RemoveSelected();
    }
    private async void ApproveClicked(object sender, RoutedEventArgs e)
    {
        if (batch == null) return;
        await Run(async _ => { await Task.Run(() => engine.ApproveBatch(batch)); StatusText.Text = "Batch saved to your album · Ctrl+Z to undo confirmation."; });
    }
    private async void DiscardClicked(object sender, RoutedEventArgs e)
    {
        if (batch == null) return;
        var current = batch;
        bool revising = current.PublishedPhotos != null;
        await Run(async _ =>
        {
            await Task.Run(() => engine.Discard(current));
            batch = revising ? store.Batch(current.Id) : null;
            selected = null;
            RefreshBatches(batch?.Id);
            StatusText.Text = revising ? "Edits discarded. Your saved JPEGs are unchanged." : "Scan discarded · Ctrl+Z to restore.";
        });
    }
    private async void ResumeClicked(object sender, RoutedEventArgs e) => await ResumeSelected();
    private async Task ResumeSelected()
    {
        if (batch is not { Status: "Complete" } completed) return;
        await Run(async _ =>
        {
            batch = await Task.Run(() => engine.ResumeEditing(completed));
            StatusText.Text = "Editing draft. Saved JPEGs stay in place until you confirm edits.";
        });
    }
    private async void ReleaseOriginalClicked(object sender, RoutedEventArgs e)
    {
        if (batch is not { Status: "Complete" } completed) return;
        var size = engine.RetainedOriginalBytes(completed) / (1024d * 1024);
        if (MessageBox.Show(this, $"Remove retained originals for this batch ({size:F1} MB)? Future edits will start from the saved album JPEGs. This also clears undo for this batch.",
            "Remove local originals", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        await Run(async _ => { await Task.Run(() => engine.ReleaseOriginal(completed)); StatusText.Text = "Local originals removed."; });
    }
    private async void UndoClicked(object sender,RoutedEventArgs e)=>await UndoLast();
    private async Task UndoLast()
    {
        if(busy||album==null)return;var label=engine.NextUndo(album.Id)?.Label;if(label==null)return;
        await Run(async _=>{var restored=await Task.Run(()=>engine.Undo(album.Id));batch=restored?.Status=="Discarded"?null:restored;RefreshBatches(batch?.Id);StatusText.Text=$"Undid {label.ToLowerInvariant()}.";});
    }
    private void RenameClicked(object sender,RoutedEventArgs e)=>RenameSelected();
    private void PhotoRightClicked(object sender,MouseButtonEventArgs e){if(sender is ListBoxItem item)item.IsSelected=true;}
    private void RenameSelected(Window? dialogOwner=null, bool saveCopy=false)
    {
        if(busy||batch==null||selected==null)return;
        var name = Path.GetFileNameWithoutExtension(selected.OutputPath);
        var dialog=new RenamePhotoDialog(saveCopy ? name + " - edited" : name){Owner=dialogOwner??this};
        if (saveCopy) dialog.Title = "Save photo as copy";
        if(dialog.ShowDialog()!=true)return;
        try{var id=selected.Id;engine.Rename(batch,id,dialog.PhotoName);RefreshPhotos(id,false);StatusText.Text=saveCopy?"Copy will be saved when you confirm edits.":"Photo renamed · Ctrl+Z to undo.";}catch(Exception ex){ShowError(ex);}
    }
    private void SaveCopyClicked(object sender, RoutedEventArgs e) => RenameSelected(saveCopy: true);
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
    private Task RemoveSelected()=>!CanEditSelected?Task.CompletedTask:Run(async _=>{var photo=selected!;await Task.Run(()=>engine.Remove(batch!,photo));RefreshPhotos();});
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
        Add("Rotate left",()=>RotateSelected(-1),CanEditSelected,"←");Add("Rotate right",()=>RotateSelected(1),CanEditSelected,"→");Add("Rotate 180°",()=>RotateSelected(2),CanEditSelected);menu.Items.Add(new Separator());
        Add("Rename photo…",()=>RenameSelected(),!busy&&selected!=null,"F2");
        if (batch?.PublishedPhotos != null) Add("Save as copy…", () => RenameSelected(saveCopy: true), CanEditSelected);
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
