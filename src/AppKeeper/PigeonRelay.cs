using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AppKeeper;

internal static class PigeonRelayWire
{
    internal static async Task Write(Stream stream, Dictionary<string,string> fields, CancellationToken token)
    {
        using var body=new MemoryStream();
        void Number(int n){var b=new byte[4];BinaryPrimitives.WriteInt32BigEndian(b,n);body.Write(b);}
        Number(fields.Count);
        foreach(var entry in fields) foreach(var text in new[]{entry.Key,entry.Value}){var bytes=Encoding.UTF8.GetBytes(text);Number(bytes.Length);body.Write(bytes);}
        if(body.Length>128*1024)throw new IOException("转发帧过大。");
        var prefix=new byte[4];BinaryPrimitives.WriteInt32BigEndian(prefix,(int)body.Length);
        await stream.WriteAsync(prefix,token);await stream.WriteAsync(body.ToArray(),token);await stream.FlushAsync(token);
    }
    internal static async Task<Dictionary<string,string>> Read(Stream stream,CancellationToken token)
    {
        var prefix=new byte[4];await stream.ReadExactlyAsync(prefix,token);var size=BinaryPrimitives.ReadInt32BigEndian(prefix);
        if(size<4||size>128*1024)throw new IOException("转发帧无效。");
        var bytes=new byte[size];await stream.ReadExactlyAsync(bytes,token);var offset=0;
        int Number(){if(offset+4>size)throw new IOException("转发帧截断。");var n=BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(offset,4));offset+=4;return n;}
        string Text(){var n=Number();if(n<0||n>size-offset)throw new IOException("转发字段无效。");var s=Encoding.UTF8.GetString(bytes,offset,n);offset+=n;return s;}
        var count=Number();if(count<1||count>32)throw new IOException("转发字段过多。");var fields=new Dictionary<string,string>();
        for(var i=0;i<count;i++){var key=Text();if(key.Length>64||!fields.TryAdd(key,Text()))throw new IOException("转发字段重复。");}
        if(offset!=size)throw new IOException("转发帧包含额外数据。");return fields;
    }
}

internal sealed partial class PigeonService
{
    private readonly bool networkRequested, discoveryRequested;
    private readonly string[]? relayAddresses;
    private int relayStarted, disposed;
    private readonly ConcurrentDictionary<string,Dictionary<string,string>> relayDevices=new();
    private readonly ConcurrentDictionary<string,string> route=new();
    private readonly ConcurrentDictionary<string,string> incomingRoute=new();
    private readonly ConcurrentDictionary<string,DateTimeOffset> directFailed=new();
    public bool NeedsReset { get; private set; }
    public string RelayStatus { get; private set; } = "";
    internal Action<Exception>? ReceiveError { get; set; }
    public PigeonRelayConfig RelayConfig { get { lock(gate)return data.Relay; } }
    public string Route(string peer)=>route.GetValueOrDefault(peer,incomingRoute.GetValueOrDefault(peer,"等待连接"));
    private PigeonItem[] HistoryAll(){lock(gate)return data.Items.ToArray();}
    private void QueuedState(Guid id,string state)=>Edit(d=>{var current=d.Items.FirstOrDefault(i=>i.Id==id&&i.Outgoing&&i.State=="queued");if(current!=null)Replace(d.Items,i=>i.Id==id,current with{State=state});});
    internal static bool ValidSecret(string? value){try{return value!=null&&Convert.FromBase64String(value).Length==32;}catch(FormatException){return false;}}
    public void ResetProtocol()
    {
        if(!NeedsReset)return;
        Edit(d=>{d.Peers.Clear();d.Items.Clear();d.Protocol=2;});NeedsReset=false;
        if(networkRequested){StartListener();if(discoveryRequested)_=Task.Run(()=>DiscoveryLoop(stop.Token));_=Task.Run(()=>DeliveryLoop(stop.Token));StartRelay();}
    }
    public void ConfigureRelay(PigeonRelayConfig config)
    {
        if(config.Enabled){Address(config.Host,config.Port);if(config.Secret.Length<32||Encoding.UTF8.GetByteCount(config.Secret)>256||config.Pin.Length!=64||!config.Pin.All(Uri.IsHexDigit))throw new ArgumentException("请输入服务器 IPv4、端口、至少32字节通讯密钥和64位证书指纹。");}
        Edit(d=>d.Relay=config with{Host=config.Host.Trim(),Pin=config.Pin.Trim().ToUpperInvariant()});relayDevices.Clear();directFailed.Clear();RelayStatus=config.Enabled?"正在连接转发服务器":"";StartRelay();
    }
    public static PigeonRelayConfig ParseRelayConfig(string text)
    {
        using var json=JsonDocument.Parse(text);var v=json.RootElement;
        if(v.GetProperty("app").GetString()!="pigeon-relay"||v.GetProperty("version").GetInt32()!=2)throw new ArgumentException("请使用服务器接入配置码。");
        return new(true,v.GetProperty("host").GetString()!,v.GetProperty("port").GetInt32(),v.GetProperty("secret").GetString()!,v.GetProperty("pin").GetString()!);
    }
    public string RelayConfigCode(){var c=RelayConfig;return JsonSerializer.Serialize(new{app="pigeon-relay",version=2,host=c.Host,port=c.Port,secret=c.Secret,pin=c.Pin});}
    private void StartRelay(){if(!networkRequested||NeedsReset||Interlocked.CompareExchange(ref relayStarted,1,0)!=0)return;_=Task.Run(()=>RelayLoop(stop.Token));for(var i=0;i<3;i++)_=Task.Run(()=>RelayAcceptLoop(stop.Token));}
    private async Task<(TcpClient Client,SslStream Stream)> OpenRelay(CancellationToken token)
    {
        var config=RelayConfig;if(!config.Enabled)throw new IOException("未启用转发服务器。");
        var client=new TcpClient(AddressFamily.InterNetwork);SslStream? stream=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(10));using var abort=timeout.Token.Register(client.Dispose);
        try{await client.ConnectAsync(config.Host,config.Port,timeout.Token);stream=PigeonWire.Encrypted(client.GetStream(),config.Pin);await Authenticate(stream,timeout.Token);
            await PigeonRelayWire.Write(stream,new(){{"op","hello"},{"secret",config.Secret}},timeout.Token);var hello=await PigeonRelayWire.Read(stream,timeout.Token);
            if(hello.GetValueOrDefault("op")!="ok"||hello.GetValueOrDefault("key")!=key)throw new IOException("服务器接入验证失败。");
            return(client,stream);
        }catch{stream?.Dispose();client.Dispose();throw;}
    }
    private Dictionary<string,string> Presence(string op)=>new(){{"op",op},{"name",Environment.MachineName},{"hosts",string.Join(',',relayAddresses??PigeonMobileQr.Addresses())},{"port",Settings.Port.ToString()}};
    private async Task<List<Dictionary<string,string>>> RelayQuery(Dictionary<string,string> request,bool sequence,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var c=await OpenRelay(timeout.Token);using var client=c.Client;using var stream=c.Stream;using var abort=timeout.Token.Register(client.Dispose);
        await PigeonRelayWire.Write(stream,request,timeout.Token);var values=new List<Dictionary<string,string>>();
        do{var item=await PigeonRelayWire.Read(stream,timeout.Token);if(item.GetValueOrDefault("op")=="end")break;values.Add(item);if(values.Count>256)throw new IOException("服务器记录过多。");}while(sequence);
        return values;
    }
    public async Task TestRelay(){var values=await RelayQuery(Presence("presence"),false,stop.Token);if(values[0].GetValueOrDefault("op")!="ok")throw new IOException("服务器连接失败。");RelayStatus="转发服务器已连接 · 直连优先";}
    private async Task<(TcpClient Client,SslStream Stream)> RelayTunnel(string remote,CancellationToken token)
    {
        var c=await OpenRelay(token);
        try{await PigeonRelayWire.Write(c.Stream,new(){{"op","connect"},{"peer",remote}},token);var answer=await PigeonRelayWire.Read(c.Stream,token);if(answer.GetValueOrDefault("op")!="ready"||answer.GetValueOrDefault("peer")!=remote)throw new IOException("对方暂不在线，文字将加密暂存，文件等待双方在线。");return c;}
        catch{c.Stream.Dispose();c.Client.Dispose();throw;}
    }
    private async Task RelayAcceptLoop(CancellationToken token)
    {
        while(!token.IsCancellationRequested)try{
            if(!RelayConfig.Enabled){await Task.Delay(2000,token);continue;}
            var c=await OpenRelay(token);var handed=false;
            try{using var wait=CancellationTokenSource.CreateLinkedTokenSource(token);wait.CancelAfter(TimeSpan.FromSeconds(35));using var abort=wait.Token.Register(c.Client.Dispose);
                await PigeonRelayWire.Write(c.Stream,Presence("wait"),wait.Token);var response=await PigeonRelayWire.Read(c.Stream,wait.Token);
                if(response.GetValueOrDefault("op")=="ready"&&response.GetValueOrDefault("peer") is { Length:64 } sender&&connections.Wait(0)){
                    handed=true;_=Serve(c.Client,token,c.Stream,sender);
                }
            }finally{if(!handed){c.Stream.Dispose();c.Client.Dispose();}}
        }catch(Exception e)when(e is not OutOfMemoryException){if(token.IsCancellationRequested)break;await Task.Delay(2000,token);}
    }
    private async Task RelayLoop(CancellationToken token)
    {
        while(!token.IsCancellationRequested){try{
            if(RelayConfig.Enabled){
                await TestRelay();
                var devices=await RelayQuery(new(){{"op","list"}},true,token);relayDevices.Clear();foreach(var d in devices)if(d.GetValueOrDefault("key") is {Length:64} id)relayDevices[id]=d;
                foreach(var mail in await RelayQuery(new(){{"op","fetch"}},true,token)){
                    if(mail.GetValueOrDefault("op")!="mail"||!Guid.TryParse(mail.GetValueOrDefault("id"),out var id))continue;
                    var from=mail.GetValueOrDefault("from");var peer=Peers().FirstOrDefault(p=>p.Key==from&&p.State=="paired"&&ValidSecret(p.Secret));if(peer==null)continue;
                    var text=OpenText(peer.Secret!,from!,key,id,mail["body"]);
                    lock(gate)if(!data.Items.Any(i=>i.Id==id&&i.Peer==from&&!i.Outgoing))Edit(d=>d.Items.Add(new(id,from!,false,"text",text,DateTimeOffset.Now,"saved",Unread:readingPeer!=from)));
                    await RelayQuery(new(){{"op","ack"},{"from",from!},{"id",id.ToString()}},false,token);
                }
                foreach(var receipt in await RelayQuery(new(){{"op","receipts"}},true,token)){
                    if(!Guid.TryParse(receipt.GetValueOrDefault("id"),out var id))continue;var state=receipt.GetValueOrDefault("state");
                    if(state is "delivered" or "expired"){if(HistoryAll().Any(i=>i.Id==id&&i.Outgoing&&i.Kind=="text"&&i.State=="queued"))QueuedState(id,state=="delivered"?"sent":"expired");await RelayQuery(new(){{"op","forget"},{"id",id.ToString()}},false,token);}
                }
                foreach(var item in HistoryAll().Where(i=>i.Outgoing&&i.State=="sent"&&i.Envelope!=null).Take(32)){
                    await RelayQuery(new(){{"op","discard"},{"id",item.Id.ToString()}},false,token);
                    Edit(d=>{var current=d.Items.FirstOrDefault(i=>i.Id==item.Id);if(current!=null)Replace(d.Items,i=>i.Id==item.Id,current with{Envelope=null});});
                }
                foreach(var item in HistoryAll().Where(i=>i.Outgoing&&i.Kind=="text"&&i.State=="queued").Take(32)){
                    var peer=Peers().FirstOrDefault(p=>p.Key==item.Peer&&p.State=="paired"&&ValidSecret(p.Secret));if(peer==null||Online(peer.Key)&&Route(peer.Key)=="局域网直连"||!peer.Pull&&!directFailed.ContainsKey(peer.Key)||peer.Pull&&DateTimeOffset.UtcNow-item.At<TimeSpan.FromSeconds(6))continue;
                    var expiry=item.At.AddDays(7);if(expiry<=DateTimeOffset.UtcNow){QueuedState(item.Id,"expired");continue;}
                    var envelope=item.Envelope;if(envelope==null){envelope=SealText(peer.Secret!,key,peer.Key,item.Id,item.Value);Edit(d=>{var current=d.Items.FirstOrDefault(i=>i.Id==item.Id);if(current!=null)Replace(d.Items,i=>i.Id==item.Id,current with{Envelope=envelope});});}
                    var result=await RelayQuery(new(){{"op","put"},{"to",peer.Key},{"id",item.Id.ToString()},{"body",envelope},{"expires",expiry.ToUnixTimeMilliseconds().ToString()}},false,token);
                    var state=result[0].GetValueOrDefault("op");if(state=="delivered")QueuedState(item.Id,"sent");else if(state=="expired")QueuedState(item.Id,"expired");else if(state!="queued")throw new IOException("服务器未确认暂存。");
                }
            }
        }catch(Exception e)when(e is not OutOfMemoryException){if(token.IsCancellationRequested)break;RelayStatus="转发暂不可用，请检查服务器地址、端口、密钥和证书指纹；本地消息保留。";}
        try{await Task.Delay(4000,token);}catch(OperationCanceledException){break;}}
    }
    public Dictionary<string,string>[] RelayDiscovered()=>relayDevices.Values.ToArray();
    private string RelayAddress(string remote)=>relayDevices.TryGetValue(remote,out var d)?d.GetValueOrDefault("hosts","").Split(',').FirstOrDefault(h=>IPAddress.TryParse(h,out _))??"127.0.0.1":"127.0.0.1";
    public async Task<string> CreatePairCode(){await TestRelay();return(await RelayQuery(new(){{"op","invite"}},false,stop.Token))[0]["code"];}
    public async Task<PigeonPeer> PairCode(string code,bool auto=false){var result=(await RelayQuery(new(){{"op","resolve"},{"code",code.Trim()}},false,stop.Token))[0];if(result.GetValueOrDefault("op")!="device")throw new ArgumentException("配对码无效、已使用或已过期。");relayDevices[result["key"]]=result;return await Pair(RelayAddress(result["key"]),int.Parse(result["port"]),result["key"],auto);}
    public static string SealText(string secret,string from,string to,Guid id,string text)
    {
        var nonce=RandomNumberGenerator.GetBytes(12);var plain=Encoding.UTF8.GetBytes(text);var cipher=new byte[plain.Length];var tag=new byte[16];
        using var aes=new AesGcm(Convert.FromBase64String(secret),16);aes.Encrypt(nonce,plain,cipher,tag,Encoding.ASCII.GetBytes($"pigeon-v2|{from}|{to}|{id}"));return Convert.ToBase64String(nonce.Concat(cipher).Concat(tag).ToArray());
    }
    public static string OpenText(string secret,string from,string to,Guid id,string envelope)
    {
        var bytes=Convert.FromBase64String(envelope);if(bytes.Length<28||bytes.Length>18000)throw new CryptographicException("密文长度无效。");var plain=new byte[bytes.Length-28];
        using var aes=new AesGcm(Convert.FromBase64String(secret),16);aes.Decrypt(bytes.AsSpan(0,12),bytes.AsSpan(12,plain.Length),bytes.AsSpan(bytes.Length-16),plain,Encoding.ASCII.GetBytes($"pigeon-v2|{from}|{to}|{id}"));var text=new UTF8Encoding(false,true).GetString(plain);if(MessageLength(text) is <1 or >MessageLimit)throw new IOException("文字长度无效。");return text;
    }
}
