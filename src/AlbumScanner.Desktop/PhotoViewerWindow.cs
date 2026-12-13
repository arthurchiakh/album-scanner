using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AlbumScanner.Desktop;

public sealed class PhotoViewerWindow : Window
{
    private readonly Func<PhotoViewerState?> getState;
    private readonly Action<int> rotate;
    private readonly Action<Window> rename;
    private readonly Func<Task> undo,remove;
    private readonly ScrollViewer viewport=new(){HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Background=new SolidColorBrush(Color.FromRgb(22,34,29)),CanContentScroll=false};
    private readonly Grid surface=new();
    private readonly Image photoImage=new(){Stretch=Stretch.Fill,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
    private readonly TextBlock caption=new(){FontSize=20,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.NoWrap,TextTrimming=TextTrimming.CharacterEllipsis};
    private readonly TextBlock details=new(){FontSize=12,Foreground=Brushes.DarkSlateGray,Margin=new Thickness(0,4,0,0)};
    private readonly TextBlock zoomLabel=new(){Width=64,TextAlignment=TextAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
    private readonly TextBlock status=new(){FontSize=12,Margin=new Thickness(0,12,0,0)};
    private readonly List<Button> editButtons=[];
    private readonly Button undoButton,renameButton;
    private static readonly SemaphoreSlim imageLoad=new(1);
    private CancellationTokenSource? load;
    private PhotoViewerState? state;
    private BitmapSource? fullImage;
    private bool fit=true,closed,working;
    private double zoom=1;
    private Point? panStart;
    private Point panOffsets;
    public double Zoom=>zoom;
    public bool IsFit=>fit;
    public bool FullResolutionReady=>fullImage!=null;

    public PhotoViewerWindow(Func<PhotoViewerState?> getState,Action<int> rotate,Action<Window> rename,Func<Task> undo,Func<Task> remove)
    {
        this.getState=getState;this.rotate=rotate;this.rename=rename;this.undo=undo;this.remove=remove;
        Title="Photo viewer";Width=Math.Min(1240,SystemParameters.WorkArea.Width-60);Height=Math.Min(880,SystemParameters.WorkArea.Height-60);
        MinWidth=760;MinHeight=520;WindowStartupLocation=WindowStartupLocation.CenterOwner;ShowInTaskbar=false;
        Background=new SolidColorBrush(Color.FromRgb(244,243,237));Foreground=new SolidColorBrush(Color.FromRgb(36,60,52));FontFamily=new FontFamily("Segoe UI");FontSize=14;
        var root=new Grid{Margin=new Thickness(20)};
        root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=GridLength.Auto});root.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});root.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var header=new DockPanel{Margin=new Thickness(0,0,0,16)};
        var close=Button("Close  Esc",()=>Close());DockPanel.SetDock(close,Dock.Right);header.Children.Add(close);
        var title=new StackPanel{Margin=new Thickness(0,0,20,0)};title.Children.Add(caption);title.Children.Add(details);header.Children.Add(title);root.Children.Add(header);
        var toolbar=new WrapPanel{Margin=new Thickness(0,0,0,8)};Grid.SetRow(toolbar,1);
        var turns=new StackPanel{Orientation=Orientation.Horizontal};
        foreach(var item in new[]{("↶ Left",-1),("Right ↷",1),("180°",2)}){var turnsValue=item.Item2;var b=Button(item.Item1,()=>ApplyRotation(turnsValue));editButtons.Add(b);turns.Children.Add(b);}
        toolbar.Children.Add(new Border{Background=new SolidColorBrush(Color.FromRgb(229,235,228)),CornerRadius=new CornerRadius(8),Padding=new Thickness(4),Margin=new Thickness(0,0,12,4),Child=turns});
        renameButton=Button("Rename  F2",()=>{rename(this);RefreshPhoto();});toolbar.Children.Add(renameButton);
        undoButton=AsyncButton("Undo  Ctrl+Z",undo);toolbar.Children.Add(undoButton);
        var removeButton=AsyncButton("Remove photo",remove);editButtons.Add(removeButton);toolbar.Children.Add(removeButton);
        toolbar.Children.Add(Button("−",()=>ZoomBy(1/1.25)));toolbar.Children.Add(zoomLabel);toolbar.Children.Add(Button("+",()=>ZoomBy(1.25)));
        toolbar.Children.Add(Button("Fit",FitPhoto));toolbar.Children.Add(Button("100%",()=>SetZoom(1)));
        root.Children.Add(toolbar);
        surface.Children.Add(photoImage);viewport.Content=surface;Grid.SetRow(viewport,2);root.Children.Add(viewport);
        Grid.SetRow(status,3);root.Children.Add(status);Content=root;
        RenderOptions.SetBitmapScalingMode(photoImage,BitmapScalingMode.HighQuality);
        viewport.SizeChanged+=(_,_)=>{if(fit)FitPhoto();else ResizeSurface();};
        viewport.PreviewMouseWheel+=(_,e)=>{if(state==null)return;ZoomBy(e.Delta>0?1.25:1/1.25,e.GetPosition(viewport));e.Handled=true;};
        surface.MouseLeftButtonDown+=(_,e)=>
        {
            if(e.ClickCount==2){if(fit)SetZoom(1);else FitPhoto();e.Handled=true;return;}
            panStart=e.GetPosition(viewport);panOffsets=new(viewport.HorizontalOffset,viewport.VerticalOffset);surface.CaptureMouse();surface.Cursor=Cursors.Hand;e.Handled=true;
        };
        surface.MouseMove+=(_,e)=>{if(panStart is not Point origin)return;var current=e.GetPosition(viewport);viewport.ScrollToHorizontalOffset(panOffsets.X+origin.X-current.X);viewport.ScrollToVerticalOffset(panOffsets.Y+origin.Y-current.Y);};
        surface.MouseLeftButtonUp+=(_,_)=>EndPan();surface.LostMouseCapture+=(_,_)=>{panStart=null;surface.Cursor=Cursors.Arrow;};
        surface.ContextMenu=new ContextMenu();surface.ContextMenuOpening+=(_,_)=>BuildMenu(surface.ContextMenu);
        PreviewKeyDown+=async(_,e)=>
        {
            if(e.Key==Key.Escape){EndPan();Close();e.Handled=true;}
            else if(e.Key==Key.Add||e.Key==Key.OemPlus){ZoomBy(1.25);e.Handled=true;}
            else if(e.Key==Key.Subtract||e.Key==Key.OemMinus){ZoomBy(1/1.25);e.Handled=true;}
            else if(e.Key==Key.D0||e.Key==Key.NumPad0){FitPhoto();e.Handled=true;}
            else if(e.Key==Key.D1||e.Key==Key.NumPad1){SetZoom(1);e.Handled=true;}
            else if ((e.Key is Key.Left or Key.Right) && Keyboard.Modifiers == ModifierKeys.None && !working && state?.CanEdit == true)
            {
                e.Handled = true;
                ApplyRotation(e.Key == Key.Left ? -1 : 1);
            }
            else if(e.Key==Key.F2&&!working){rename(this);RefreshPhoto();e.Handled=true;}
            else if(e.Key==Key.Z&&Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){await RunAction(undo);e.Handled=true;}
        };
        Loaded+=(_,_)=>RefreshPhoto();
        Closed+=(_,_)=>{closed=true;load?.Cancel();load?.Dispose();EndPan();photoImage.Source=null;fullImage=null;};
    }
    private static Button Button(string text,Action action){var b=new Button{Content=text,VerticalAlignment=VerticalAlignment.Center};b.Click+=(_,_)=>action();return b;}
    private Button AsyncButton(string text,Func<Task> action){var b=new Button{Content=text,VerticalAlignment=VerticalAlignment.Center};b.Click+=async(_,_)=>await RunAction(action);return b;}
    private async Task RunAction(Func<Task> action)
    {
        if(working)return;working=true;UpdateActions();
        try{await action();}catch(Exception ex){MessageBox.Show(this,ex.Message,"Photo viewer",MessageBoxButton.OK,MessageBoxImage.Information);}
        finally{working=false;if(!closed)RefreshPhoto();}
    }
    internal void ApplyRotation(int turns){if(working||state?.CanEdit!=true)return;rotate(turns);RefreshPhoto();}
    internal void RefreshPhoto()
    {
        if(closed)return;var next=getState();if(next==null){Close();return;}
        var changed=state?.ImageKey!=next.ImageKey;state=next;Title=next.Name+" · Photo viewer";caption.Text=next.Name;details.Text=$"{next.Width:N0} × {next.Height:N0} pixels · {(next.CanEdit?"Pending confirmation":"Saved photo")}";
        if(changed)
        {
            fullImage=null;photoImage.Source=next.Preview;
            load?.Cancel();load?.Dispose();load=new CancellationTokenSource();_ = LoadFull(next,load.Token);
        }
        else UpdateImage();
        UpdateActions();if(fit)FitPhoto();else ResizeSurface();
    }
    private async Task LoadFull(PhotoViewerState requested,CancellationToken token)
    {
        status.Text="Loading full-resolution photo…";
        try
        {
            await imageLoad.WaitAsync(token);BitmapSource bitmap;
            try{bitmap=await Task.Run(()=>requested.LoadFullImage(token),token);}finally{imageLoad.Release();}
            if(closed||token.IsCancellationRequested||state?.ImageKey!=requested.ImageKey)return;
            fullImage=bitmap;UpdateImage();status.Text="Scroll to zoom · Drag to pan · Double-click for Fit / 100% · Esc to close";
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!closed&&!token.IsCancellationRequested)status.Text=$"Showing the quick preview. Full-resolution view unavailable: {ex.Message}";}
    }
    private void UpdateImage()
    {
        if(state==null)return;
        if(fullImage==null){photoImage.Source=state.Preview;return;}
        if(state.QuarterTurns%4==0){photoImage.Source=fullImage;return;}
        var rotated=new TransformedBitmap(fullImage,new RotateTransform(state.QuarterTurns*90));rotated.Freeze();photoImage.Source=rotated;
    }
    private void UpdateActions()
    {
        foreach(var b in editButtons)b.IsEnabled=!working&&state?.CanEdit==true;
        renameButton.IsEnabled=!working&&state?.CanRename==true;undoButton.IsEnabled=!working&&state?.CanUndo==true;
    }
    public void FitPhoto(){if(state==null)return;fit=true;zoom=ViewerZoom.Fit(state.Width,state.Height,Math.Max(1,viewport.ViewportWidth-24),Math.Max(1,viewport.ViewportHeight-24));ResizeSurface();viewport.ScrollToHorizontalOffset(0);viewport.ScrollToVerticalOffset(0);}
    public void ZoomBy(double factor,Point? pointer=null)=>SetZoom(zoom*factor,pointer);
    public void SetZoom(double value,Point? pointer=null)
    {
        if(state==null)return;EndPan();var old=zoom;var oldWidth=viewport.ViewportWidth;var oldHeight=viewport.ViewportHeight;
        var point=pointer??new Point(oldWidth/2,oldHeight/2);var offsetX=viewport.HorizontalOffset;var offsetY=viewport.VerticalOffset;
        fit=false;zoom=ViewerZoom.Clamp(value);ResizeSurface();viewport.UpdateLayout();ResizeSurface();viewport.UpdateLayout();
        viewport.ScrollToHorizontalOffset(ViewerZoom.AnchoredOffset(offsetX,point.X,oldWidth,state.Width,old,zoom));
        viewport.ScrollToVerticalOffset(ViewerZoom.AnchoredOffset(offsetY,point.Y,oldHeight,state.Height,old,zoom));
    }
    private void ResizeSurface()
    {
        if(state==null)return;photoImage.Width=state.Width*zoom;photoImage.Height=state.Height*zoom;
        surface.Width=Math.Max(viewport.ViewportWidth,photoImage.Width);surface.Height=Math.Max(viewport.ViewportHeight,photoImage.Height);zoomLabel.Text=$"{zoom:P0}";
    }
    private void EndPan(){panStart=null;if(surface.IsMouseCaptured)surface.ReleaseMouseCapture();surface.Cursor=Cursors.Arrow;}
    private void BuildMenu(ContextMenu menu)
    {
        menu.Items.Clear();void Add(string text,Action action,bool enabled=true,string gesture=""){var item=new MenuItem{Header=text,IsEnabled=enabled,InputGestureText=gesture};item.Click+=(_,_)=>action();menu.Items.Add(item);}
        Add("Zoom in",()=>ZoomBy(1.25),gesture:"+");Add("Zoom out",()=>ZoomBy(1/1.25),gesture:"−");Add("Fit to window",FitPhoto,gesture:"0");Add("Actual size (100%)",()=>SetZoom(1),gesture:"1");menu.Items.Add(new Separator());
        Add("Rotate left",()=>ApplyRotation(-1),!working&&state?.CanEdit==true,"←");Add("Rotate right",()=>ApplyRotation(1),!working&&state?.CanEdit==true,"→");Add("Rotate 180°",()=>ApplyRotation(2),!working&&state?.CanEdit==true);menu.Items.Add(new Separator());
        Add("Rename photo…",()=>{rename(this);RefreshPhoto();},!working&&state?.CanRename==true,"F2");Add("Undo last action",async()=>await RunAction(undo),!working&&state?.CanUndo==true,"Ctrl+Z");Add("Remove photo",async()=>await RunAction(remove),!working&&state?.CanEdit==true);menu.Items.Add(new Separator());Add("Close viewer",()=>Close(),gesture:"Esc");
    }
}
