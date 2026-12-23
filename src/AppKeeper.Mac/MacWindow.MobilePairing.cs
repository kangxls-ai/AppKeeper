using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QRCoder;

namespace AppKeeper;

internal sealed partial class MacWindow
{
    private async Task MobilePairing()
    {
        var addresses=new ComboBox{ItemsSource=PigeonMobileQr.Addresses()};var image=new Image{Width=250,Height=250};var text=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap};
        void Render(){if(addresses.SelectedItem is not string host)return;text.Text=pigeon.MobilePairingOffer(host);using var generator=new QRCodeGenerator();using var data=generator.CreateQrCode(text.Text,QRCodeGenerator.ECCLevel.M);using var qr=new PngByteQRCode(data);image.Source=new Bitmap(new MemoryStream(qr.GetGraphic(6)));}
        addresses.SelectionChanged+=(_,_)=>Render();if(addresses.ItemCount>0)addresses.SelectedIndex=0;else text.Text="未找到局域网 IPv4 地址，请连接网络后重试。";
        await Dialog("手机扫码配对",[T("手机 MarkDo → 飞鸽传书 → 扫码添加电脑；扫码后仍需在本机确认配对。",12),addresses,new Border{Background=Brushes.White,Padding=new Thickness(12),Child=image},text],false);
    }
}
