using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QRCoder;

namespace AppKeeper;
internal sealed partial class MacWindow
{
    private async Task RelaySettings()
    {
        var state=pigeon.RelayConfig;var enabled=new CheckBox{Content="启用统一转发 · 直连优先",IsChecked=state.Enabled};
        var ip=new TextBox{Text=state.Host,Watermark="服务器 IPv4"};var port=new TextBox{Text=state.Port.ToString()};var secret=new TextBox{Text=state.Secret,PasswordChar='●'};var pin=new TextBox{Text=state.Pin};var code=new TextBox{AcceptsReturn=true,MaxHeight=90,Watermark="粘贴服务端接入配置"};
        PigeonRelayConfig Read()=>new(enabled.IsChecked==true,ip.Text?.Trim()??"",int.Parse(port.Text??""),secret.Text??"",pin.Text?.Trim().ToUpperInvariant()??"");
        var import=B("导入配置",()=>_=Safe(async()=>{var c=PigeonService.ParseRelayConfig(code.Text??"");ip.Text=c.Host;port.Text=c.Port.ToString();secret.Text=c.Secret;pin.Text=c.Pin;enabled.IsChecked=true;code.Clear();await Task.CompletedTask;}));
        var test=B("保存并测试",()=>_=Safe(async()=>{pigeon.ConfigureRelay(Read());if(enabled.IsChecked==true)await pigeon.TestRelay();await Alert(enabled.IsChecked==true?"服务器接入成功，直连优先。":"已关闭转发。");}));
        var qr=B("显示手机接入二维码",()=>_=Safe(async()=>{pigeon.ConfigureRelay(Read());if(!pigeon.RelayConfig.Enabled)throw new ArgumentException("请先启用服务器。");await RelayQr(pigeon.RelayConfigCode());}));
        if(await Dialog("转发服务器设置",[enabled,T("服务器 IPv4"),ip,T("端口"),port,T("通讯密钥"),secret,T("服务器证书指纹"),pin,code,import,test,qr,T("文字加密暂存最多7天；文件仅在线转发，不在服务器落盘。",12)]))pigeon.ConfigureRelay(Read());
    }
    private async Task RelayQr(string value)
    {
        using var generator=new QRCodeGenerator();using var data=generator.CreateQrCode(value,QRCodeGenerator.ECCLevel.M);using var qr=new PngByteQRCode(data);using var bytes=new MemoryStream(qr.GetGraphic(6));
        await Dialog("手机接入配置",[T("包含通讯密钥，仅分享给自己的设备；此二维码不是设备配对码。",12),new Border{Background=Brushes.White,Padding=new Avalonia.Thickness(12),Child=new Image{Source=new Bitmap(bytes),Width=280,Height=280}}],false);
    }
    private async Task RelayPair()
    {
        var code=new TextBox{Watermark="对方提供的6位临时配对码"};var auto=new CheckBox{Content="允许自动接收对方文件"};var show=B("显示本机临时配对码",()=>_=Safe(async()=>{var value=await pigeon.CreatePairCode();await Alert($"本机配对码：{value}\n5分钟有效，仅可使用一次。");}));
        if(await Dialog("跨网络配对",[T("双方先配置同一转发服务器；配对后仍需对方核对身份并确认。",12),code,auto,show])){var added=await pigeon.PairCode(code.Text??"",auto.IsChecked==true);await Alert("请核对身份校验码："+pigeon.Code(added)+"\n由对方确认配对。");RefreshChat();}
    }
}
