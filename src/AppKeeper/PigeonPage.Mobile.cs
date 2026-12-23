using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using QRCoder;

namespace AppKeeper;

internal sealed partial class PigeonPage
{
    private void MobilePairing()
    {
        var content=new StackPanel();content.Children.Add(ModuleUi.Text("手机 MarkDo → 飞鸽传书 → 扫码添加电脑。扫码后仍需在本机确认配对请求。"));
        var addresses=new ComboBox{ItemsSource=PigeonMobileQr.Addresses(),Margin=new Thickness(0,8,0,8)};content.Children.Add(addresses);
        var image=new Image{Width=250,Height=250};content.Children.Add(image);
        var details=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,8)};content.Children.Add(details);
        void Render(){if(addresses.SelectedItem is not string host)return;var text=service.MobilePairingOffer(host);details.Text=text;using var generator=new QRCodeGenerator();using var data=generator.CreateQrCode(text,QRCodeGenerator.ECCLevel.M);using var qr=new PngByteQRCode(data);using var bytes=new MemoryStream(qr.GetGraphic(6));var bitmap=new BitmapImage();bitmap.BeginInit();bitmap.CacheOption=BitmapCacheOption.OnLoad;bitmap.StreamSource=bytes;bitmap.EndInit();image.Source=bitmap;}
        addresses.SelectionChanged+=(_,_)=>Render();if(addresses.Items.Count>0)addresses.SelectedIndex=0;else details.Text="未找到局域网 IPv4 地址，请先连接 Wi-Fi 或有线网络。";
        var dialog=ModuleUi.Dialog(this,"手机扫码配对",content);content.Children.Add(ModuleUi.Button("关闭",()=>dialog.Close()));dialog.ShowDialog();
    }
}
