using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace AppKeeper;

internal sealed partial class MacWindow
{
    private async Task ChatInputSmoke()
    {
        Navigate("飞鸽传书");var chosen=pigeon.Peers().First(p=>p.State=="paired");await ChoosePeer(chosen);await Task.Delay(80);
        var editor=(PigeonComposer)composer!;
        int Count()=>pigeon.History(chosen.Key).Count(item=>item.Outgoing&&item.Kind=="text");
        void Enter(KeyModifiers modifiers=KeyModifiers.None)=>editor.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Enter,KeyModifiers=modifiers});
        var before=Count();editor.Text="回车直接发送";Enter();
        if(Count()!=before+1||!string.IsNullOrEmpty(editor.Text)||pigeon.History(chosen.Key).Last(item=>item.Outgoing).Value!="回车直接发送")throw new Exception("Enter 未发送消息或意外换行。");
        editor.Text="甲乙丙丁";editor.SelectionStart=1;editor.SelectionEnd=3;Enter(KeyModifiers.Control);
        if(Count()!=before+1||editor.Text!="甲"+editor.NewLine+"丁")throw new Exception("Ctrl+Enter 未按选区换行或误发消息。");
        Enter();if(Count()!=before+2||pigeon.History(chosen.Key).Last(item=>item.Outgoing).Value!="甲"+editor.NewLine+"丁")throw new Exception("多行消息发送失败。");
        Enter();editor.Text="  ";Enter();if(Count()!=before+2)throw new Exception("空消息被发送。");
        editor.Text="选词中的草稿";var presenter=editor.GetVisualDescendants().OfType<TextPresenter>().Single();presenter.PreeditText="zhong";Enter();
        if(Count()!=before+2||editor.Text!="选词中的草稿")throw new Exception("输入法组字时误发或改变草稿。");
        presenter.PreeditText=null;Enter();if(Count()!=before+3)throw new Exception("组字完成后无法发送。");
        Console.WriteLine("PASS: Mac chat routed Enter sends once, Ctrl+Enter replaces selection with newline, multiline queue, empty suppression and IME preedit protection");
        for(var i=0;i<32;i++)pigeon.SendText(chosen.Key,$"历史对话 {i}\n用于验证较长会话默认显示末尾。");
        foreach(var width in new[]{1000,300})
        {
            Width=width;Height=600;Navigate("飞鸽传书");await ChoosePeer(chosen);await Task.Delay(220);
            var history=chatHistoryScroll!;
            if(history.Extent.Height<=history.Viewport.Height||history.Extent.Height-history.Viewport.Height-history.Offset.Y>2)throw new Exception("打开长会话未停留在最新消息。");
            var position=composer!.TranslatePoint(default,this)??throw new Exception("输入框未挂载。");
            if(position.Y<0||position.Y+composer.Bounds.Height>Bounds.Height-20||composer.Bounds.Height<60)throw new Exception("长会话遮挡输入框。");
            history.Offset=default;await Task.Delay(80);
            pigeon.SendText(chosen.Key,"查看旧消息时追加的消息");RefreshChat();await Task.Delay(160);
            if(history.Offset.Y>2)throw new Exception("查看旧消息时被强制滚回底部。");
            await ChoosePeer(chosen);await Task.Delay(160);
            if(chatHistoryScroll!.Extent.Height-chatHistoryScroll.Viewport.Height-chatHistoryScroll.Offset.Y>2)throw new Exception("重新打开会话未回到最新消息。");
        }
        Console.WriteLine("PASS: Mac long conversation opens at latest message, composer stays visible at 300/1000 widths, reading older messages preserves scroll position");
    }
}
