using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace AppKeeper;

internal sealed partial class MacWindow
{
    private async Task RecentBarSmoke()
    {
        var visits=state.Data.RecentEntries.ToList();var pins=state.Data.PinnedEntries.ToList();
        var entries=Enumerable.Range(1,20).Select(n=>new Entry{Name=n switch{1=>"照片",2=>"电话",3=>"汽水音乐",_=>$"最近打开的长文件名称 {n}"},Kind=EntryKind.Web,Target="https://example.com/recent/"+n}).ToArray();
        state.Data.Entries.AddRange(entries);state.Data.PinnedEntries=entries.Take(3).Select(e=>e.Id).ToList();state.Data.RecentEntries=entries.Reverse().Select(e=>e.Id).ToList();
        Navigate("快捷应用");
        foreach(var width in new[]{1000,360,300})
        {
            Width=width;Height=720;recentPage=0;Apps();await Task.Delay(180);
            var expected=QuickHistory.Entries(state.Data).Select(e=>e.Id).ToArray();var seen=new List<Guid>();
            var pages=(16+recentBar.Columns*2-1)/(recentBar.Columns*2);
            for(var index=0;index<pages;index++)
            {
                recentPage=index;RenderRecentBar();await Task.Delay(80);
                var probe=Environment.GetEnvironmentVariable("APPKEEPER_MAC_UI_DIR");if(!string.IsNullOrEmpty(probe)){using var bitmap=new RenderTargetBitmap(new PixelSize((int)Bounds.Width,(int)Bounds.Height));bitmap.Render(this);bitmap.Save(Path.Combine(probe,$"recent-probe-{width}-{index}.png"));}
                if(recentBar.Rows>2||recentBar.Children.Count>recentBar.Columns*2)throw new Exception("最近打开区域超过两行。");
                foreach(var button in recentBar.Children.OfType<Button>())
                {
                    seen.Add(((Entry)button.Tag!).Id);
                    var label=((Grid)button.Content!).Children.OfType<TextBlock>().Single();
                    if(!label.IsVisible||label.Bounds.Width<40||string.IsNullOrWhiteSpace(label.Text))throw new Exception("最近打开入口没有可见名称。");
                    if(button.Bounds.Right>recentBar.Bounds.Width+.1||button.Bounds.Bottom>recentBar.Bounds.Height+.1)throw new Exception($"最近打开区域溢出 width={width} page={index} grid={recentBar.Bounds} columns={recentBar.Columns} rows={recentBar.Rows} button={button.Bounds} desired={button.DesiredSize}");
                }
            }
            if(!seen.SequenceEqual(expected)||seen.Count!=16)throw new Exception("最近打开分组遗漏或重复入口，或锁定顺序改变。");
            recentPage=0;RenderRecentBar();await Task.Delay(80);            var output=Environment.GetEnvironmentVariable("APPKEEPER_MAC_UI_DIR");
            if(!string.IsNullOrEmpty(output)){using var image=new RenderTargetBitmap(new PixelSize((int)Bounds.Width,(int)Bounds.Height));image.Render(this);image.Save(Path.Combine(output,$"最近打开双行-{width}.png"));}
        }
        state.Data.Entries.RemoveAll(e=>entries.Any(f=>f.Id==e.Id));state.Data.RecentEntries=visits;state.Data.PinnedEntries=pins;state.Save();Apps();
        Console.WriteLine("PASS: recent strip always shows app names, responsive two-row pages cover all sixteen locked/recent entries without overflow at 300/360/1000 widths");
    }
}
