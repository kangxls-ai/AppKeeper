using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AppKeeper;

internal sealed partial class MacWindow
{
    private int recentPage;
    private readonly StackPanel recentPager=new(){Orientation=Orientation.Horizontal,Spacing=4};
    private int RecentColumns=>Math.Clamp((int)(Math.Max(120,recentBar.Bounds.Width>0?recentBar.Bounds.Width:Bounds.Width-130)/120),1,8);
    private void RenderRecentBar()
    {
        var entries=QuickHistory.Entries(state.Data).ToArray();recentBar.Children.Clear();recentPager.Children.Clear();
        recentBar.Columns=RecentColumns;var capacity=recentBar.Columns*2;var pages=Math.Max(1,(entries.Length+capacity-1)/capacity);recentPage=Math.Clamp(recentPage,0,pages-1);
        var visible=entries.Skip(recentPage*capacity).Take(capacity).ToArray();recentBar.Rows=visible.Length>recentBar.Columns?2:1;recentBar.Height=visible.Length==0?0:recentBar.Rows*32;
        recentPager.IsVisible=pages>1;
        if(pages>1){var back=B("‹",()=>{recentPage--;RenderRecentBar();});back.IsEnabled=recentPage>0;var next=B("›",()=>{recentPage++;RenderRecentBar();});next.IsEnabled=recentPage<pages-1;recentPager.Children.Add(back);recentPager.Children.Add(T($"{recentPage+1} / {pages}",11));recentPager.Children.Add(next);}
        foreach(var entry in visible)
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
            var button=B("",()=>Open(entry));button.Tag=entry;button.Content=content;button.Padding=new Thickness(0);button.Margin=new Thickness(1);button.Height=28;button.HorizontalContentAlignment=HorizontalAlignment.Stretch;button.HorizontalAlignment=HorizontalAlignment.Stretch;button.Background=pinned?Soft:Brushes.Transparent;button.ContextMenu=EntryMenu(entry);
            ToolTip.SetTip(button,entry.Name+(pinned?" · 已锁定":"")+"\n"+entry.Target+"\n右键管理访问记录");
            Avalonia.Automation.AutomationProperties.SetName(button,entry.Name+(pinned?"，已锁定":""));
            icon.HorizontalAlignment=HorizontalAlignment.Left;
            recentBar.Children.Add(button);
        }
    }
}
