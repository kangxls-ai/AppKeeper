using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace AppKeeper;

internal sealed partial class PigeonMobileQr
{
    internal static string[] Addresses()=>NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
        .SelectMany(n=>n.GetIPProperties().UnicastAddresses).Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork&&!IPAddress.IsLoopback(a.Address)).Select(a=>a.Address.ToString()).Distinct().ToArray();
    internal static string Offer(string host,int port,string key)=>JsonSerializer.Serialize(new{app="appkeeper-pigeon",version=2,transport="pull-v1",host,hosts=new[]{host}.Concat(Addresses()).Distinct().Take(16).ToArray(),port,key,name=Environment.MachineName});
}
