using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AppKeeper;

internal sealed partial class MacWindow
{
    private void RenderRecentBar()
    {
        var entries=QuickHistory.Entries(state.Data).ToArray();recentBar.Children.Clear();recentBar.Rows=entries.Length>8?2:1;recentBar.Height=entries.Length==0?0:recentBar.Rows*32;
        foreach(var entry in entries)
        {
            var pinned=state.Data.PinnedEntries.Contains(entry.Id);var icon=new ContentControl{Width=16,Height=16,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
            try
            {
                var image=entry.Icon??icons.GetValueOrDefault(entry.Target);
                icon.Content=image!=null?new Image{Source=new Bitmap(new MemoryStream(Convert.FromBase64String(image))),Width=16,Height=16}:T(entry.Kind==EntryKind.Directory?"📁":entry.Kind==EntryKind.Web?"◎":"▣",14);
            }
            catch{icon.Content=T("▣",14);}
            var label=new TextBlock{Text=(pinned?"📌 ":"")+entry.Name,FontSize=12,TextTrimming=TextTrimming.CharacterEllipsis,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,0,0)};
            var content=new Grid{ColumnDefinitions=new ColumnDefinitions("Auto,*")};content.Children.Add(icon);Grid.SetColumn(label,1);content.Children.Add(label);
            var button=B("",()=>Open(entry));button.Tag=entry;button.Content=content;button.Padding=new Thickness(0);button.Margin=new Thickness(1);button.Height=28;button.HorizontalContentAlignment=HorizontalAlignment.Stretch;button.Background=pinned?Soft:Brushes.Transparent;button.ContextMenu=EntryMenu(entry);
            ToolTip.SetTip(button,entry.Name+(pinned?" · 已锁定":"")+"\n"+entry.Target+"\n右键管理访问记录");
            Avalonia.Automation.AutomationProperties.SetName(button,entry.Name+(pinned?"，已锁定":""));
            button.SizeChanged+=(_,_)=>{var compact=button.Bounds.Width<72;label.IsVisible=!compact;icon.HorizontalAlignment=compact?HorizontalAlignment.Center:HorizontalAlignment.Left;Grid.SetColumnSpan(icon,compact?2:1);};
            recentBar.Children.Add(button);
        }
    }
}
