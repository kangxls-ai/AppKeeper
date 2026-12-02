using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace AppKeeper;

internal sealed partial class MacWindow
{
    private async Task RecentBarSmoke()
    {
        var visits=state.Data.RecentEntries.ToList();var pins=state.Data.PinnedEntries.ToList();
        var entries=Enumerable.Range(1,20).Select(n=>new Entry{Name=$"最近打开的长文件名称 {n}",Kind=EntryKind.Web,Target="https://example.com/recent/"+n}).ToArray();
        state.Data.Entries.AddRange(entries);state.Data.PinnedEntries=entries.Take(3).Select(e=>e.Id).ToList();state.Data.RecentEntries=entries.Reverse().Select(e=>e.Id).ToList();
        Navigate("快捷应用");
        foreach(var width in new[]{1000,360,300})
        {
            Width=width;Height=720;Apps();await Task.Delay(120);
            if(recentBar.Children.Count!=16||recentBar.Rows!=2||recentBar.Columns!=8||recentBar.Bounds.Height!=64)throw new Exception("最近入口未按两行最多 16 项展示。");
            if(!recentBar.Children.OfType<Button>().Take(3).Select(b=>((Entry)b.Tag!).Id).SequenceEqual(state.Data.PinnedEntries))throw new Exception("锁定项未包含在 16 项内并优先展示。");
            foreach(var button in recentBar.Children.OfType<Button>())
                if(button.Bounds.Right>recentBar.Bounds.Width+.1||button.Bounds.Bottom>recentBar.Bounds.Height+.1||button.Bounds.Width<16)throw new Exception("最近入口超出可见双行区域。");
            var output=Environment.GetEnvironmentVariable("APPKEEPER_MAC_UI_DIR");
            if(!string.IsNullOrEmpty(output)){using var image=new RenderTargetBitmap(new PixelSize((int)Bounds.Width,(int)Bounds.Height));image.Render(this);image.Save(Path.Combine(output,$"最近打开双行-{width}.png"));}
        }
        state.Data.Entries.RemoveAll(e=>entries.Any(f=>f.Id==e.Id));state.Data.RecentEntries=visits;state.Data.PinnedEntries=pins;state.Save();Apps();
        Console.WriteLine("PASS: recent strip two rows/eight columns, sixteen entries including locked priority, no overflow at 300/360/1000 widths");
    }
}
