using AppKeeper;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

var classes=Path.GetFullPath(args[0]);var root=Path.GetFullPath(args[1]);Directory.CreateDirectory(root);
async Task<string> Java(params string[] arguments){using var p=new Process{StartInfo=new("java"){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false}};foreach(var arg in new[]{"-cp",classes,"PigeonRelay"}.Concat(arguments))p.StartInfo.ArgumentList.Add(arg);p.Start();var output=p.StandardOutput.ReadToEndAsync();var error=p.StandardError.ReadToEndAsync();await p.WaitForExitAsync();if(p.ExitCode!=0)throw new Exception(await error);return await output;}
int Port(){var socket=new TcpListener(IPAddress.Loopback,0);socket.Start();var port=((IPEndPoint)socket.LocalEndpoint).Port;socket.Stop();return port;}
async Task Wait(Func<bool> ok,string label,int seconds=50){for(var i=0;i<seconds*10;i++){if(ok())return;await Task.Delay(100);}throw new Exception("Timed out: "+label);}
void Assert(bool ok,string label){if(!ok)throw new Exception(label);}
var home=Path.Combine(root,"server");var init=await Java(home,"--init");var pin=Regex.Match(init,"certificate=([A-F0-9]{64})").Groups[1].Value;Assert(pin.Length==64,"server certificate initialized");
var properties=Path.Combine(home,"relay.properties");var content=await File.ReadAllTextAsync(properties);var relayPort=Port();content=Regex.Replace(content,@"(?m)^port=.*$","port="+relayPort);await File.WriteAllTextAsync(properties,content);
var secret=Regex.Match(content,@"(?m)^secret=(.*)$").Groups[1].Value.Trim();var relay=new PigeonRelayConfig(true,"127.0.0.1",relayPort,secret,pin);
Process StartServer(){var p=new Process{StartInfo=new("java"){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false}};foreach(var arg in new[]{"-cp",classes,"PigeonRelay",home})p.StartInfo.ArgumentList.Add(arg);p.OutputDataReceived+=(_,e)=>{if(e.Data!=null)Console.WriteLine(e.Data);};p.ErrorDataReceived+=(_,e)=>{if(e.Data!=null)Console.WriteLine(e.Data);};p.Start();p.BeginOutputReadLine();p.BeginErrorReadLine();return p;}
var server=StartServer();PigeonService? a=null,b=null;
try{
    var ar=Path.Combine(root,"a");var br=Path.Combine(root,"b");Directory.CreateDirectory(ar);Directory.CreateDirectory(br);
    var ap=Port();var bp=Port();ModuleFiles.Write(Path.Combine(ar,"AppKeeper.pigeon.json"),new PigeonData{Protocol=2,Port=ap});ModuleFiles.Write(Path.Combine(br,"AppKeeper.pigeon.json"),new PigeonData{Protocol=2,Port=bp});
    string[] advertisedA=["192.0.2.1"],advertisedB=["192.0.2.2"];a=new PigeonService(ar,startDiscovery:false,advertisedAddresses:advertisedA);b=new PigeonService(br,startDiscovery:false,advertisedAddresses:advertisedB);
    a.ReceiveError=e=>Console.Error.WriteLine("A receive: "+e);b.ReceiveError=e=>Console.Error.WriteLine("B receive: "+e);a.ConfigureRelay(relay);b.ConfigureRelay(relay);await Wait(()=>a.RelayStatus.Contains("已连接")&&b.RelayStatus.Contains("已连接"),"relay access");await Task.Delay(1000);
    var code=await b.CreatePairCode();var peer=await a.PairCode(code);await Wait(()=>b.Peers().Any(p=>p.State=="incoming"),"paired relay offer");var ak=b.Peers().Single().Key;var bk=peer.Key;b.Allow(ak,false);await Wait(()=>a.Peers().Single().State=="paired","remote confirmation");
    Assert(a.Peers().Single().Secret==b.Peers().Single().Secret,"pair key exchanged over inner TLS");
    a.SendText(bk,"跨网络消息 🐦");await Wait(()=>b.History(ak).Any(i=>i.Value=="跨网络消息 🐦"),"relay text delivery");Assert(a.Route(bk)=="服务器转发","isolated peers use relay");
    var file=Path.Combine(ar,"relay-file.bin");await File.WriteAllBytesAsync(file,RandomNumberGenerator.GetBytes(200000));await a.SendPath(bk,file);await Wait(()=>b.History(ak).Any(i=>i.Kind=="file"),"relay file consent");var incoming=b.History(ak).Single(i=>i.Kind=="file");Assert(incoming.State=="pending","consent remains required");b.Answer(incoming.Id,true);await Wait(()=>b.History(ak).Any(i=>i.Id==incoming.Id&&i.State=="saved"),"relay file bytes");var expectedHash=SHA256.HashData(await File.ReadAllBytesAsync(file));var receivedHash=SHA256.HashData(await File.ReadAllBytesAsync(b.History(ak).Single(i=>i.Id==incoming.Id).Path!));Assert(expectedHash.SequenceEqual(receivedHash),"relayed file hash");
    Console.WriteLine("PASS: real Java relay, confirmed pairing, nested peer TLS, bidirectional protocol and file consent");
    b.Dispose();b=null;var offline="服务器不能读取的离线文字 "+Guid.NewGuid();a.SendText(bk,offline);a.SendText(bk,offline+" second");var id=a.History(bk).Single(i=>i.Value==offline).Id;var secondId=a.History(bk).Single(i=>i.Value==offline+" second").Id;
    await Wait(()=>Directory.GetFiles(Path.Combine(home,"data"),"*"+id+".properties").Length==1&&Directory.GetFiles(Path.Combine(home,"data"),"*"+secondId+".properties").Length==1,"durable encrypted mail");var record=Directory.GetFiles(Path.Combine(home,"data"),"*"+id+".properties").Single();Assert(!(await File.ReadAllTextAsync(record)).Contains(offline),"server stores no plaintext");
    server.Kill(true);await server.WaitForExitAsync();server.Dispose();server=StartServer();
    b=new PigeonService(br,startDiscovery:false,advertisedAddresses:advertisedB);await Wait(()=>b.History(ak).Any(i=>i.Id==id),"offline text after server and receiver restart",80);await Wait(()=>a.History(bk).Single(i=>i.Id==id).State=="sent","durable receipt",80);await Wait(()=>b.History(ak).Any(i=>i.Id==secondId),"ordered second offline message");Assert(b.History(ak).Count(i=>i.Id==id)==1,"no duplicates");Assert(b.History(ak).Where(i=>i.Id==id||i.Id==secondId).Select(i=>i.Id).SequenceEqual(new[]{id,secondId}),"offline messages preserve enqueue order after restart");
    await Wait(()=>!File.Exists(record)||!File.ReadAllText(record).Contains("body="),"ciphertext deleted after durable receiver acknowledgment");
    Console.WriteLine("PASS: offline ciphertext survives restart in enqueue order, deduplicates and deletes after receiver acknowledgment");
    advertisedB[0]="127.0.0.1";await Wait(()=>a.Route(bk)=="局域网直连","automatic LAN probe recovery");a.SendText(bk,"优先直连");await Wait(()=>b.History(ak).Any(i=>i.Value=="优先直连"),"LAN recovery");Assert(a.Route(bk)=="局域网直连","LAN bypasses relay");Console.WriteLine("PASS: direct route resumes automatically and bypasses relay");
    var saved=relay;a.ConfigureRelay(relay with{Secret=new string('x',40)});try{await a.TestRelay();throw new Exception("bad key accepted");}catch(Exception e)when(e is IOException or System.Security.Authentication.AuthenticationException){}a.ConfigureRelay(saved);
    var sk=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));var encrypted=PigeonService.SealText(sk,ak,bk,id,"完整性校验");Assert(PigeonService.OpenText(sk,ak,bk,id,encrypted)=="完整性校验","standard AEAD interoperability");
    try{PigeonService.OpenText(sk,bk,ak,id,encrypted);throw new Exception("wrong recipient accepted");}catch(CryptographicException){}
    var old=Path.Combine(root,"old");Directory.CreateDirectory(old);var retained=Path.Combine(old,"download.txt");await File.WriteAllTextAsync(retained,"keep");ModuleFiles.Write(Path.Combine(old,"AppKeeper.pigeon.json"),new PigeonData{Peers=[peer],Items=[new(Guid.NewGuid(),bk,false,"text","old",DateTimeOffset.Now,"saved")]});using var migration=new PigeonService(old,startNetworking:false);Assert(migration.NeedsReset,"legacy requires explicit reset");migration.ResetProtocol();Assert(migration.Peers().Length==0&&migration.History(bk).Length==0&&File.Exists(retained),"history clears without deleting received files");
    Console.WriteLine("PASS: wrong deployment key rejected, AEAD identity binding and explicit destructive migration");
}finally{a?.Dispose();b?.Dispose();if(!server.HasExited){server.Kill(true);await server.WaitForExitAsync();}server.Dispose();}
