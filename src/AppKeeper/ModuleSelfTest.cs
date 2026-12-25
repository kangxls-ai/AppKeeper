using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace AppKeeper;

internal static class ModuleSelfTest
{
    internal static async Task Run(string root)
    {
        VerifyAgenda(root);
        await VerifyPigeon(root);
        await VerifyPigeonEndpointRecovery(root);
        await VerifyMobilePull(root);
        await AgendaSyncSelfTest.Run(root);
    }

    private static void VerifyAgenda(string root)
    {
        var original = Path.Combine(root, "original");
        var replacement = Path.Combine(root, "replacement");
        Directory.CreateDirectory(original);
        Directory.CreateDirectory(replacement);
        var first = new AgendaStore(original);
        var second = new AgendaStore(replacement);
        var id = Guid.NewGuid().ToString();
        var deadline = DateTimeOffset.Now.AddDays(1);
        first.Append("create", id, new { title = "原有事项", category = "工作", deadline = AgendaStore.Iso(deadline), deadlineHasTime = true });
        second.Connect(first.PathName);
        Assert(second.Tasks().Single().On(deadline.LocalDateTime.Date), "MarkDo existing task in calendar");
        second.Append("complete", id, new { completedAt = AgendaStore.Iso(DateTimeOffset.Now), effortSeconds = 1500, rating = 5, note = "完成" });
        Assert(first.Tasks().Single().Seconds == 1500 && first.Markdown(DateTime.Today, DateTime.Today).Contains("评分：5/5"),
            "MarkDo save and export");
        second.Connect(null);
        Assert(second.Tasks().Length == 0 && first.Tasks().Length == 1, "local and existing data remain distinct");
    }

    private static async Task VerifyPigeon(string root)
    {
        var aDir = Directory.CreateDirectory(Path.Combine(root, "pigeon-a")).FullName;
        var bDir = Directory.CreateDirectory(Path.Combine(root, "pigeon-b")).FullName;
        var aPort = Port();
        int bPort;
        do { bPort = Port(); } while (bPort == aPort);
        ModuleFiles.Write(Path.Combine(aDir, "AppKeeper.pigeon.json"), new PigeonData { Protocol=2, Port = aPort });
        ModuleFiles.Write(Path.Combine(bDir, "AppKeeper.pigeon.json"), new PigeonData { Protocol=2, Port = bPort });
        using var a = new PigeonService(aDir);
        string bKey;
        using (var b = new PigeonService(bDir))
        {
            var remote = await a.Pair("127.0.0.1", bPort, null, false);
            bKey = remote.Key;
            var incoming = b.Peers().Single();
            Assert(remote.State == "outgoing" && incoming.State == "incoming" &&
                a.Code(remote) == b.Code(incoming), "pair requires approval and matching codes");
            b.Allow(incoming.Key, true);
            await Wait(() => a.Peers().Single().State == "paired", "paired");
        }

        a.SendText(bKey, "离线排队一");
        a.SendText(bKey, "离线排队二");
        var longMessage = new string('传', 1994) + "\n🐦🐦结束。";
        Assert(PigeonService.MessageLength(longMessage) == 2000, "long message includes line break and emoji");
        a.SendText(bKey, longMessage);
        try
        {
            a.SendText(bKey, longMessage + "字");
            throw new InvalidOperationException("Overlong message should be rejected");
        }
        catch (ArgumentException) { }
        Assert(a.History(bKey).All(item => item.State == "queued"), "offline messages persisted");
        using var receiver = new PigeonService(bDir);
        var aKey = receiver.Peers().Single().Key;
        await Wait(() => receiver.History(aKey).Count(item => item.Kind == "text") == 3, "deliver on reconnect");
        Assert(receiver.History(aKey).Select(item => item.Value).SequenceEqual(new[] { "离线排队一", "离线排队二", longMessage }),
            "message order");
        Assert(receiver.UnreadCounts().GetValueOrDefault(aKey) == 3 && a.UnreadCounts().Count == 0, "received messages are unread but outgoing messages are not");
        var displayed = receiver.History(aKey).Select(value => value.Id).ToArray();

        var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "传书测试");
        await a.SendPath(bKey, folder);
        await Wait(() => receiver.History(aKey).Any(item => item.Kind == "file" && item.State == "saved"), "trusted auto receive");
        var item = receiver.History(aKey).Single(item => item.Kind == "file");
        using (var zip = ZipFile.OpenRead(item.Path!))
            Assert(zip.GetEntry("readme.txt") != null, "folder packed without extracting");
        Assert(receiver.UnreadCounts()[aKey] == 4, "file offer and completed transfer count once");
        receiver.MarkRead(aKey, displayed);
        Assert(receiver.UnreadCounts()[aKey] == 1, "a message arriving after the displayed snapshot remains unread");
        receiver.MarkRead(aKey, [item.Id]);
        receiver.SetReadingPeer(aKey);
        a.SendText(bKey, "正在前台查看");
        await Wait(() => receiver.History(aKey).Any(value => value.Value == "正在前台查看"), "deliver to foreground conversation");
        Assert(receiver.UnreadCounts().Count == 0, "foreground conversation does not accumulate unread");
        receiver.SetReadingPeer(null);
        a.SendText(bKey, "窗口隐藏后");
        await Wait(() => receiver.History(aKey).Any(value => value.Value == "窗口隐藏后"), "deliver after hiding");
        Assert(receiver.UnreadCounts()[aKey] == 1, "hidden or background conversation accumulates unread again");

        await Wait(() => a.History(bKey).Any(value => value.Id == item.Id && value.State == "sent"), "archive sent");
        var outgoingFolder = a.History(bKey).Single(value => value.Id == item.Id);
        var sentZip = outgoingFolder.LocalFile;
        Assert(outgoingFolder.OriginalFolder == folder && sentZip != null && File.Exists(sentZip) &&
            item.LocalFile == item.Path, "sent and saved zip files can both be opened");
        using (var zip = ZipFile.OpenRead(sentZip!))
            Assert(zip.GetEntry("readme.txt") != null, "retain a valid outgoing ZIP");

        receiver.Configure(bPort, Path.Combine(bDir, "share"), 1);
        var path = Path.Combine(root, "resume.txt");
        File.WriteAllText(path, "0123456789");
        await a.SendPath(bKey, path);
        await Wait(() => receiver.History(aKey).Any(item => item.Value == "resume.txt"), "file offer arrives");
        item = receiver.History(aKey).Single(item => item.Value == "resume.txt");
        Assert(item.State == "pending" && item.LocalFile == null, "pending file cannot be opened");
        receiver.MarkRead(aKey, receiver.History(aKey).Select(value => value.Id));
        var partial = Path.Combine(item.Path!, ".appkeeper-" + item.Id.ToString("N") + ".partial");
        File.WriteAllText(partial, "0123");
        receiver.Answer(item.Id, true);
        await Wait(() => receiver.History(aKey).Any(value => value.Id == item.Id && value.State == "saved"), "resume from partial file");
        var received = receiver.History(aKey).Single(value => value.Id == item.Id);
        Assert(File.ReadAllText(received.Path!) == "0123456789", "resumed file contents");
        Assert(receiver.UnreadCounts().Count == 0, "resume does not add a second file notification");
        await Wait(() => a.History(bKey).Any(value => value.Id == received.Id && value.State == "sent"), "ordinary file sent");
        Assert(a.History(bKey).Single(value => value.Id == received.Id).LocalFile == path &&
            received.LocalFile == received.Path, "ordinary files can be opened at either end");
        receiver.Configure(bPort, Path.Combine(bDir, "share"), 100);
        await ReadDuringTransfer(receiver, aKey, bKey, aDir, bPort);
        receiver.ClearHistory(aKey);
        a.ClearHistory(bKey);
        Assert(File.Exists(received.Path) && File.Exists(path) && Directory.Exists(folder) &&
            !File.Exists(sentZip), "clear history removes generated outgoing zip only");
    }

    private static async Task ReadDuringTransfer(PigeonService receiver, string peer, string expected, string senderDirectory, int port)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("transfer");
        var id = Guid.NewGuid();
        var packet = new PigeonPacket("offer", id, Name: "read-during-transfer.txt", Size: bytes.Length,
            Digest: Convert.ToHexString(SHA256.HashData(bytes)));
        using var identity = PigeonWire.Identity(Path.Combine(senderDirectory, "AppKeeper.pigeon.pfx"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            using var stream = PigeonWire.Encrypted(client.GetStream(), expected);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "appkeeper-pigeon.local", ClientCertificates = new X509CertificateCollection { identity },
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, timeout.Token);
            await PigeonWire.Send(stream, packet, timeout.Token);
            var answer = await PigeonWire.Read(stream, timeout.Token);
            if (attempt == 0)
            {
                Assert(answer.Op == "resume" && receiver.UnreadCounts()[peer] == 1, "receiving file has exactly one unread notification");
                receiver.MarkRead(peer, [id]);
                Assert(receiver.UnreadCounts().Count == 0, "open conversation while the transfer is still blocked awaiting bytes");
                await stream.WriteAsync(bytes, timeout.Token);
                answer = await PigeonWire.Read(stream, timeout.Token);
            }
            Assert(answer.Op == "ok" && receiver.UnreadCounts().Count == 0 &&
                receiver.History(peer).Single(value => value.Id == id) is { State: "saved", Unread: false },
                "completion and duplicate offers cannot resurrect an already-read file notification");
        }
    }

    private static async Task VerifyPigeonEndpointRecovery(string root)
    {
        var aDir = Directory.CreateDirectory(Path.Combine(root, "endpoint-a")).FullName;
        var bDir = Directory.CreateDirectory(Path.Combine(root, "endpoint-b")).FullName;
        using var aIdentity = PigeonWire.Identity(Path.Combine(aDir, "AppKeeper.pigeon.pfx"));
        using var bIdentity = PigeonWire.Identity(Path.Combine(bDir, "AppKeeper.pigeon.pfx"));
        var aKey = PigeonWire.Fingerprint(aIdentity); var bKey = PigeonWire.Fingerprint(bIdentity);
        var aPort = Port(); int bPort; do { bPort = Port(); } while (bPort == aPort);
        int oldPort; do { oldPort = Port(); } while (oldPort == aPort || oldPort == bPort);
        ModuleFiles.Write(Path.Combine(aDir, "AppKeeper.pigeon.json"), new PigeonData { Protocol=2, Port = aPort,
            Peers = [new(bKey, "移动后的 Mac", "127.0.0.2", oldPort, "paired", true)] });
        ModuleFiles.Write(Path.Combine(bDir, "AppKeeper.pigeon.json"), new PigeonData { Protocol=2, Port = bPort,
            Peers = [new(aKey, "Windows", "127.0.0.1", aPort, "paired", true)] });
        using var a = new PigeonService(aDir, startDiscovery: false);
        a.SendText(bKey, "旧地址上的排队消息");
        await Wait(() => a.ConnectionIssue(bKey).Length > 0, "unreachable peer exposes connection reason");
        using var b = new PigeonService(bDir, startDiscovery: false);
        b.SendText(aKey, "反向连接仍然可用");
        await Wait(() => b.History(aKey).Any(i => !i.Outgoing && i.Value == "旧地址上的排队消息"), "authenticated reverse ping repairs address and listening port without UDP discovery");
        await Wait(() => a.History(bKey).Any(i => !i.Outgoing && i.Value == "反向连接仍然可用") && a.ConnectionIssue(bKey).Length == 0, "both directions recover and clear connection warning");
        var saved = ModuleFiles.Read<PigeonData>(Path.Combine(aDir, "AppKeeper.pigeon.json"));
        Assert(saved.Peers.Single() is { Address: "127.0.0.1" } p && p.Port == bPort && p.Key == bKey && p.Auto,
            "endpoint repair persists without replacing identity or auto-receive consent");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        async Task<string> Ping(X509Certificate2 identity)
        {
            using var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, aPort, timeout.Token);
            using var stream = PigeonWire.Encrypted(client.GetStream(), aKey);
            await stream.AuthenticateAsClientAsync(PigeonWire.ClientOptions(identity), timeout.Token);
            await PigeonWire.Send(stream, new("ping"), timeout.Token); // Older versions omit their port.
            return (await PigeonWire.Read(stream, timeout.Token)).Op;
        }
        Assert(await Ping(bIdentity) == "ok" && a.Peers().Single().Port == bPort, "legacy ping does not use ephemeral source port");
        var unknownDir = Directory.CreateDirectory(Path.Combine(root, "endpoint-unpaired")).FullName;
        using var unknown = PigeonWire.Identity(Path.Combine(unknownDir, "AppKeeper.pigeon.pfx"));
        Assert(await Ping(unknown) == "rejected" && a.Peers().Single().Key == bKey && a.Peers().Single().Port == bPort,
            "unpaired certificate cannot rewrite a paired endpoint");
        var options = PigeonWire.ClientOptions(bIdentity);
        // A stale discovery endpoint accepts TCP but never completes TLS. Keep
        // advertising it so merely waiting for UDP expiry cannot make the test pass.
        var trap = new TcpListener(IPAddress.Loopback, 0);trap.Start();
        using var trapStop = new CancellationTokenSource();
        var trapped = new System.Collections.Concurrent.ConcurrentBag<TcpClient>();
        var accept = Task.Run(async()=>{try{while(!trapStop.IsCancellationRequested)trapped.Add(await trap.AcceptTcpClientAsync(trapStop.Token));}catch(Exception e) when(trapStop.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException){} });
        var trapPort = ((IPEndPoint)trap.LocalEndpoint).Port;
        var field = typeof(PigeonService).GetField("discovered", System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        var hintsA = (System.Collections.Concurrent.ConcurrentDictionary<string,DiscoveredPeer>)field.GetValue(a)!;
        var hintsB = (System.Collections.Concurrent.ConcurrentDictionary<string,DiscoveredPeer>)field.GetValue(b)!;
        var advertise=Task.Run(async()=>{try{while(!trapStop.IsCancellationRequested){hintsA[bKey]=new(new(bKey,"stale Mac",trapPort),"127.0.0.1",DateTimeOffset.UtcNow);hintsB[aKey]=new(new(aKey,"stale Windows",trapPort),"127.0.0.1",DateTimeOffset.UtcNow);await Task.Delay(100,trapStop.Token);}}catch(OperationCanceledException){} });
        try
        {
            await Task.Delay(120);
            for(var i=0;i<3;i++){a.SendText(bKey,"不中断恢复 A "+i);b.SendText(aKey,"不中断恢复 B "+i);}
            await Wait(()=>a.History(bKey).Count(i=>!i.Outgoing&&i.Value.StartsWith("不中断恢复 B "))==3&&b.History(aKey).Count(i=>!i.Outgoing&&i.Value.StartsWith("不中断恢复 A "))==3,"stalled discovery TLS falls back and drains both queues without restarting either service");
            await Wait(()=>a.History(bKey).Where(i=>i.Value.StartsWith("不中断恢复 A ")).All(i=>i.State=="sent")&&b.History(aKey).Where(i=>i.Value.StartsWith("不中断恢复 B ")).All(i=>i.State=="sent"),"both queues acknowledged");
            Assert(a.History(bKey).Count(i=>!i.Outgoing&&i.Value.StartsWith("不中断恢复 B "))==3,"fallback does not duplicate messages");
            Console.WriteLine("PASS: continuously advertised TCP blackhole cannot block TLS fallback, bidirectional queues recover without restart");
        }
        finally{trapStop.Cancel();trap.Stop();await Task.WhenAll(accept,advertise);foreach(var client in trapped)client.Dispose();}
        var listenerField=typeof(PigeonService).GetField("listener",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
        ((TcpListener)listenerField.GetValue(b)!).Stop();
        a.SendText(bKey,"监听中断后自动送达");
        await Wait(()=>b.History(aKey).Any(i=>i.Value=="监听中断后自动送达"),"listener recovers after interruption without restart");
        var resumedFile=Path.Combine(aDir,"recovered.txt");File.WriteAllText(resumedFile,"连接恢复后的文件");await a.SendPath(bKey,resumedFile);
        await Wait(()=>b.History(aKey).Any(i=>i.Kind=="file"&&i.Value=="recovered.txt"&&i.State=="saved"),"file delivery after connection recovery");
        Console.WriteLine("PASS: interrupted listener restarts automatically and both text/file delivery continue in the same processes");
        Assert(ReferenceEquals(options.LocalCertificateSelectionCallback!(null!, "host", new(), aIdentity, ["CN=unrelated system CA"]), bIdentity),
            "self-signed paired identity is selected regardless of OS issuer hints");
        Console.WriteLine("PASS: Pigeon bidirectional delivery recovers from stale IP/port without discovery; queue, identity, legacy ping and authentication guards preserved");
    }

    private static async Task VerifyMobilePull(string root)
    {
        var serverRoot=Directory.CreateDirectory(Path.Combine(root,"pull-server")).FullName;var phoneRoot=Directory.CreateDirectory(Path.Combine(root,"pull-phone")).FullName;
        using var serverIdentity=PigeonWire.Identity(Path.Combine(serverRoot,"AppKeeper.pigeon.pfx"));using var phoneIdentity=PigeonWire.Identity(Path.Combine(phoneRoot,"phone.pfx"));
        var serverKey=PigeonWire.Fingerprint(serverIdentity);var phoneKey=PigeonWire.Fingerprint(phoneIdentity);var port=Port();
        ModuleFiles.Write(Path.Combine(serverRoot,"AppKeeper.pigeon.json"),new PigeonData{Protocol=2,Port=port,Peers=[new(phoneKey,"手机","127.0.0.1",1,"paired",false)]});
        using var service=new PigeonService(serverRoot,startDiscovery:false);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using(var qr=System.Text.Json.JsonDocument.Parse(service.MobilePairingOffer("127.0.0.1")))
        {
            var offer=qr.RootElement;
            Assert(offer.GetProperty("app").GetString()=="appkeeper-pigeon"&&offer.GetProperty("transport").GetString()=="pull-v1"&&offer.GetProperty("key").GetString()==serverKey&&offer.GetProperty("port").GetInt32()==port,"mobile QR carries the authenticated desktop endpoint and transport");
        }
        async Task<(TcpClient,SslStream)> Connect()
        {
            var client=new TcpClient();await client.ConnectAsync(IPAddress.Loopback,port,timeout.Token);var stream=PigeonWire.Encrypted(client.GetStream(),serverKey);await stream.AuthenticateAsClientAsync(PigeonWire.ClientOptions(phoneIdentity),timeout.Token);await PigeonWire.Send(stream,new("pull",Transport:"pull-v1"),timeout.Token);return(client,stream);
        }
        service.SendText(phoneKey,"手机主动连接收取");Guid id;
        {var(client,stream)=await Connect();using(client)using(stream){var item=await PigeonWire.Read(stream,timeout.Token);id=item.Id;Assert(item.Op=="text"&&item.Text=="手机主动连接收取","mobile pulls text");}}
        Assert(service.History(phoneKey).Single().State=="queued","lost mobile acknowledgment retains queued text");
        {var(client,stream)=await Connect();using(client)using(stream){var item=await PigeonWire.Read(stream,timeout.Token);Assert(item.Id==id,"mobile retry preserves message id");await PigeonWire.Send(stream,new("ack",item.Id),timeout.Token);Assert((await PigeonWire.Read(stream,timeout.Token)).Op=="ok","mobile acknowledgment persisted");}}
        Assert(service.History(phoneKey).Single().State=="sent","mobile text delivered without inbound phone port");
        Assert(service.Peers().Single() is{Pull:true,Auto:false},"paired mobile transport upgrade preserves receive consent");
        var path=Path.Combine(serverRoot,"mobile-resume.txt");await File.WriteAllTextAsync(path,"0123456789");await service.SendPath(phoneKey,path);
        {var(client,stream)=await Connect();using(client)using(stream){var offer=await PigeonWire.Read(stream,timeout.Token);Assert(offer.Op=="offer","mobile pulls file offer");await PigeonWire.Send(stream,new("resume",Size:4),timeout.Token);var bytes=new byte[6];await stream.ReadExactlyAsync(bytes,timeout.Token);Assert(System.Text.Encoding.UTF8.GetString(bytes)=="456789","mobile file resumes from correct offset");await PigeonWire.Send(stream,new("ok"),timeout.Token);}}
        await Wait(()=>service.History(phoneKey).Any(i=>i.Kind=="file"&&i.State=="sent"),"mobile file delivery acknowledged");
        Console.WriteLine("PASS: mobile outbound-only transport, durable text acknowledgments, retry IDs and resumed file delivery");
    }

    private static int Port()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task Wait(Func<bool> ready, string description)
    {
        for (var i = 0; i < 160; i++)
        {
            if (ready()) return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Timed out: " + description);
    }

    private static void Assert(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException("Test failed: " + description);
    }
}
