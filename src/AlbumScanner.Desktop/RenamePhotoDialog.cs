using System.Windows;
using System.Windows.Controls;

namespace AlbumScanner.Desktop;
public sealed class RenamePhotoDialog : Window
{
    private readonly TextBox name;
    public string PhotoName=>name.Text;
    public RenamePhotoDialog(string current)
    {
        Title="Rename photo";Width=420;SizeToContent=SizeToContent.Height;WindowStartupLocation=WindowStartupLocation.CenterOwner;ResizeMode=ResizeMode.NoResize;
        var content=new StackPanel{Margin=new Thickness(22)};content.Children.Add(new TextBlock{Text="Photo filename"});
        name=new TextBox{Text=current,Margin=new Thickness(0,10,0,8)};content.Children.Add(name);
        content.Children.Add(new TextBlock{Text=".jpg is added automatically. Photo names must be unique.",FontSize=12,Margin=new Thickness(0,0,0,16)});
        var buttons=new StackPanel{Orientation=Orientation.Horizontal};var save=new Button{Content="Rename",IsDefault=true};var cancel=new Button{Content="Cancel",IsCancel=true};
        save.Click+=(_,_)=>{try{Core.ScanEngine.PhotoFilename(PhotoName);DialogResult=true;}catch(Exception ex){MessageBox.Show(this,ex.Message,"Rename photo");}};
        buttons.Children.Add(save);buttons.Children.Add(cancel);content.Children.Add(buttons);Content=content;Loaded+=(_,_)=>{name.Focus();name.SelectAll();};
    }
}
