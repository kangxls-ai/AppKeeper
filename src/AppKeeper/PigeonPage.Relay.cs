using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using QRCoder;

namespace AppKeeper;
internal sealed partial class PigeonPage
{
    private void RelaySettings()
    {
        var state=service.RelayConfig;var rows=new StackPanel{Margin=new(12)};
        var enabled=new CheckBox{Content="启用统一转发 · 直连优先",IsChecked=state.Enabled};var ip=ModuleUi.Input(state.Host);var port=ModuleUi.Input(state.Port.ToString());
        var secret=new PasswordBox{Password=state.Secret,Margin=new(0,5,0,5)};var pin=ModuleUi.Input(state.Pin);var code=ModuleUi.Input();code.AcceptsReturn=true;code.MaxHeight=90;
        var window=ModuleUi.Dialog(this,"转发服务器设置",rows);
        window.MaxHeight=Math.Min(720,SystemParameters.WorkArea.Height-60);window.Content=null;window.Content=new ScrollViewer{Content=rows,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        rows.Children.Add(enabled);rows.Children.Add(ModuleUi.Text("服务器 IPv4"));rows.Children.Add(ip);rows.Children.Add(ModuleUi.Text("端口"));rows.Children.Add(port);rows.Children.Add(ModuleUi.Text("通讯密钥"));rows.Children.Add(secret);rows.Children.Add(ModuleUi.Text("服务器证书指纹"));rows.Children.Add(pin);
        rows.Children.Add(ModuleUi.Text("也可粘贴服务端 --config-code 生成的接入配置"));rows.Children.Add(code);
        rows.Children.Add(ModuleUi.Button("导入配置",()=>Action(()=>{var c=PigeonService.ParseRelayConfig(code.Text);ip.Text=c.Host;port.Text=c.Port.ToString();secret.Password=c.Secret;pin.Text=c.Pin;enabled.IsChecked=true;code.Clear();})));
        PigeonRelayConfig Read()=>new(enabled.IsChecked==true,ip.Text.Trim(),int.Parse(port.Text),secret.Password,pin.Text.Trim().ToUpperInvariant());
        rows.Children.Add(ModuleUi.Button("保存并测试",async()=>{try{service.ConfigureRelay(Read());if(enabled.IsChecked==true)await service.TestRelay();MessageBox.Show(window,enabled.IsChecked==true?"服务器接入成功，直连优先。":"已关闭转发。");}catch(Exception e){ModuleUi.Error(rows,e);}},true));
        rows.Children.Add(ModuleUi.Button("显示手机接入二维码",()=>Action(()=>{service.ConfigureRelay(Read());if(!service.RelayConfig.Enabled)throw new ArgumentException("请先启用服务器。");ShowRelayQr(service.RelayConfigCode(),"服务器接入配置","包含通讯密钥，仅分享给自己的设备。此二维码不是设备配对码。");})));
        rows.Children.Add(ModuleUi.Text("文字加密暂存最多7天；文件不在服务器落盘。接收端确认保存后删除暂存副本。"));rows.Children.Add(ModuleUi.Button("关闭",()=>window.Close()));window.ShowDialog();
    }
    private void ShowRelayQr(string value,string title,string help)
    {
        var rows=new StackPanel();rows.Children.Add(ModuleUi.Text(help));using var generator=new QRCodeGenerator();using var data=generator.CreateQrCode(value,QRCodeGenerator.ECCLevel.M);using var qr=new PngByteQRCode(data);using var bytes=new MemoryStream(qr.GetGraphic(6));var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.StreamSource=bytes;bitmap.EndInit();rows.Children.Add(new Image{Source=bitmap,Width=280,Height=280});
        rows.Children.Add(new TextBox{Text=value,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,MaxHeight=100});var window=ModuleUi.Dialog(this,title,rows);rows.Children.Add(ModuleUi.Button("关闭",()=>window.Close()));window.ShowDialog();
    }
    private void RelayPair()
    {
        var rows=new StackPanel();var code=ModuleUi.Input();rows.Children.Add(ModuleUi.Text("双方配置同一转发服务器后，输入对方提供的6位临时配对码。成功后仍需对方确认。"));rows.Children.Add(code);var auto=new CheckBox{Content="允许自动接收对方文件"};rows.Children.Add(auto);var window=ModuleUi.Dialog(this,"跨网络配对",rows);
        rows.Children.Add(ModuleUi.Button("显示本机临时配对码",async()=>{try{var value=await service.CreatePairCode();MessageBox.Show(window,$"本机配对码：{value}\n5分钟有效，仅可使用一次。请将此码交给发起配对的设备。");}catch(Exception e){ModuleUi.Error(rows,e);}}));
        rows.Children.Add(ModuleUi.Button("请求配对",async()=>{try{var peer=await service.PairCode(code.Text,auto.IsChecked==true);MessageBox.Show(window,"核对身份校验码："+service.Code(peer)+"\n请在对方确认。");window.Close();Refresh();}catch(Exception e){ModuleUi.Error(rows,e);}},true));window.ShowDialog();
    }
    private void ResetPigeon()
    {
        if(!service.NeedsReset){MessageBox.Show("当前已经使用新版通信协议。");return;}
        if(MessageBox.Show("新版需要清空旧配对关系及全部聊天记录，随后重新配对。已下载文件保留。确认继续？","升级飞鸽传书",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
        Action(()=>{service.ResetProtocol();selected=null;OpenList();Refresh();});
    }
}
