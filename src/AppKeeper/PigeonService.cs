using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AppKeeper;

internal sealed partial class PigeonService : IDisposable
{
    private const int DiscoveryPort = 48619;
    internal const int MessageLimit = 2000;
    // Older versions could already send up to 12,000 UTF-16 units.
    private const int LegacyReceiveLimit = 12000;

    internal static int MessageLength(string text)
    {
        var count = 0;
        foreach (var rune in text.Trim().EnumerateRunes())
            count++;
        return count;
    }
    private readonly string root;
    private readonly string statePath;
    private readonly string staging;
    private readonly X509Certificate2 identity;
    private readonly CancellationTokenSource stop = new();
    private readonly object gate = new();
    private readonly PigeonData data;
    private readonly ConcurrentDictionary<string, DiscoveredPeer> discovered = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> online = new();
    private readonly ConcurrentDictionary<Guid, byte> transfers = new();
    private readonly ConcurrentDictionary<Guid, long> progress = new();
    private readonly ConcurrentDictionary<string, byte> working = new();
    private readonly ConcurrentDictionary<string, string> connectionIssues = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> failedHints = new();
    private readonly SemaphoreSlim connections = new(24);
    private TcpListener? listener;
    private string warning = "";
    private string receiveWarning = "";
    private readonly string key;
    private string? readingPeer;
    internal event Action? UnreadChanged;

    public PigeonService(string root, bool startNetworking = true, bool startDiscovery = true, string[]? advertisedAddresses = null)
    {
        this.root = root;
        relayAddresses = advertisedAddresses;
        statePath = Path.Combine(root, "AppKeeper.pigeon.json");
        staging = Path.Combine(root, "pigeon-transfer");
        data = ModuleFiles.Read<PigeonData>(statePath);
        NeedsReset = data.Protocol < 2 && (data.Peers.Count > 0 || data.Items.Count > 0);
        if (!NeedsReset && data.Protocol < 2) { data.Protocol = 2; ModuleFiles.Write(statePath, data); }
        identity = PigeonWire.Identity(Path.Combine(root, "AppKeeper.pigeon.pfx"));
        key = PigeonWire.Fingerprint(identity);
        networkRequested = startNetworking;
        discoveryRequested = startDiscovery;
        if (startNetworking && !NeedsReset)
        {
            StartListener();
            if (startDiscovery) _ = Task.Run(() => DiscoveryLoop(stop.Token));
            _ = Task.Run(() => DeliveryLoop(stop.Token));
            StartRelay();
        }
    }

    public string Warning => string.Join(" · ", new[] { warning, receiveWarning, RelayStatus, NeedsReset ? "飞鸽传书已升级，请确认清空旧配对和聊天记录后启用。已下载文件保留。" : "" }.Where(s => s.Length > 0));
    public string ConnectionIssue(string peer) => connectionIssues.GetValueOrDefault(peer, "");

    private void ConnectionFailed(string peer, Exception error)
    {
        if (stop.IsCancellationRequested) return;
        if(error is IOException { InnerException: not null })error=error.InnerException;
        connectionIssues[peer] = error switch
        {
            AuthenticationException or CryptographicException => "身份验证失败，请核对双方配对信息。",
            OperationCanceledException => "连接超时，请检查对方 IP、端口及局域网/防火墙权限；消息仍保留在队列。",
            SocketException => "无法连接对方，请检查 IP、端口及局域网/防火墙权限；消息仍保留在队列。",
            UnauthorizedAccessException => "无法保存消息，请检查数据目录权限。",
            _ => "通信或保存失败，消息仍保留在队列，将自动重试。"
        };
    }

    private void RememberEndpoint(string remote, IPEndPoint? endpoint, int advertisedPort)
    {
        if (endpoint?.Address.AddressFamily != AddressFamily.InterNetwork) return;
        lock (gate)
        {
            var peer = data.Peers.Find(p => p.Key == remote && p.State == "paired");
            if (peer == null) return;
            var address = endpoint.Address.ToString();
            var port = advertisedPort is > 0 and <= 65535 && advertisedPort != DiscoveryPort ? advertisedPort : peer.Port;
            if (peer.Address != address || peer.Port != port)
                Edit(d => Replace(d.Peers, p => p.Key == remote, peer with { Address = address, Port = port }));
        }
    }
    public (int Port, string Share, long Limit) Settings
    {
        get { lock (gate) return (data.Port, SharePath(), data.AutoLimit); }
    }

    public string Code(PigeonPeer peer) => PigeonWire.Code(key, peer.Key);
    internal string MobilePairingOffer(string host)=>PigeonMobileQr.Offer(host,Settings.Port,key);

    public PigeonPeer[] Peers()
    {
        lock (gate) return data.Peers.ToArray();
    }

    public DiscoveredPeer[] Discovered() => discovered.Values
        .Where(item => DateTimeOffset.UtcNow - item.LastSeen < TimeSpan.FromSeconds(12)).ToArray();

    public bool Online(string peer) => online.TryGetValue(peer, out var at) &&
        DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(10);

    public PigeonItem[] History(string peer)
    {
        lock (gate) return data.Items.Where(item => item.Peer == peer && !item.Archived)
            .Select(item => progress.TryGetValue(item.Id, out var count) && item.State is "queued" or "receiving"
                ? item with { Progress = count } : item).ToArray();
    }

    internal Dictionary<string, int> UnreadCounts()
    {
        lock (gate) return PigeonUnread.Counts(data);
    }

    // This foreground context is intentionally transient. A restart never reads existing messages implicitly.
    internal void SetReadingPeer(string? peer)
    {
        lock (gate) readingPeer = peer != null && data.Peers.Any(item => item.Key == peer && item.State == "paired") ? peer : null;
    }

    internal bool MarkRead(string peer, IEnumerable<Guid> displayed)
    {
        var ids = displayed.ToHashSet();
        lock (gate)
        {
            if (!data.Items.Any(item => item.Peer == peer && item.Unread && PigeonUnread.Incoming(item) && ids.Contains(item.Id)))
                return false;
            Edit(next =>
            {
                for (var i = 0; i < next.Items.Count; i++)
                {
                    var item = next.Items[i];
                    if (item.Peer == peer && item.Unread && PigeonUnread.Incoming(item) && ids.Contains(item.Id))
                        next.Items[i] = item with { Unread = false };
                }
            });
            return true;
        }
    }

    private string SharePath() => Path.GetFullPath(data.Share, root);

    public void Configure(int port, string share, long limit, PigeonPeer? peer = null)
    {
        if(peer!=null)directFailed.TryRemove(peer.Key,out _);
        if (port is < 1 or > 65535 or DiscoveryPort || limit < 0)
            throw new ArgumentException("通信端口或自动接收上限无效。");
        var directory = Path.GetFullPath(share, root);
        if (peer != null)
            peer = peer with { Address = Address(peer.Address, peer.Port).ToString() };
        void Save(PigeonData state)
        {
            state.Port = port;
            state.Share = directory;
            state.AutoLimit = limit;
            if (peer != null)
                Replace(state.Peers, item => item.Key == peer.Key, peer);
        }
        Directory.CreateDirectory(directory);
        lock (gate)
        {
            if (port != data.Port || listener == null)
            {
                var next = new TcpListener(IPAddress.Any, port);
                next.Start(24);
                try { Edit(Save); }
                catch { next.Stop(); throw; }
                listener?.Stop();
                listener = next;
                warning = "";
                _ = Task.Run(() => AcceptLoop(next, stop.Token));
            }
            else
                Edit(Save);
        }
    }

    public async Task<PigeonPeer> Pair(string address, int port, string? expected, bool auto)
    {
        var ip = Address(address, port);

        if (NeedsReset) throw new InvalidOperationException("请先确认升级清理。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var offer = new PigeonPeer(expected ?? "", "设备", ip.ToString(), port, "outgoing", auto);
        var connection = await Connect(offer, timeout.Token);
        using var client = connection.Client; using var stream = connection.Stream;
        var fingerprint = PigeonWire.Fingerprint(stream.RemoteCertificate!);
        if (fingerprint == key)
            throw new InvalidOperationException("无法与本机配对。");
        var previous=Peers().FirstOrDefault(p=>p.Key==fingerprint);
        var secret = ValidSecret(previous?.Secret) ? previous!.Secret! : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        if(previous==null)Edit(d=>d.Peers.Add(new(fingerprint,"设备",ip.ToString(),port,"outgoing",auto,Secret:secret)));
        var answer = await Exchange(stream, new("pair", Name: Environment.MachineName, Port: Settings.Port, Secret: secret), timeout.Token);
        if (answer.Op is not ("pending" or "paired"))
            throw new InvalidOperationException("对方未接受配对请求。");
        if(ValidSecret(answer.Secret))secret=answer.Secret!;
        var peer = new PigeonPeer(fingerprint, CleanName(answer.Name), ip.ToString(), port,
            answer.Op == "paired" ? "paired" : Peers().Any(p=>p.Key==fingerprint&&p.State=="incoming") ? "incoming" : "outgoing", previous?.Auto??auto, Secret: secret);
        Edit(d => Replace(d.Peers, p => p.Key == peer.Key, peer));
        return peer;
    }

    public void Allow(string fingerprint, bool auto) => ChangePeer(fingerprint,
        peer => peer with { State = "paired", Auto = auto });

    public void Reject(string fingerprint) => ChangePeer(fingerprint,
        peer => peer with { State = "rejected", Auto = false });

    private static IPAddress Address(string address, int port)
    {
        if (!IPAddress.TryParse(address.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.Any.Equals(ip) || port is < 1 or > 65535)
            throw new ArgumentException("请输入有效的 IPv4 地址和端口。");
        return ip;
    }

    private void ChangePeer(string fingerprint, Func<PigeonPeer, PigeonPeer> change)
    {
        Edit(d =>
        {
            var index = d.Peers.FindIndex(p => p.Key == fingerprint);
            if (index >= 0)
                d.Peers[index] = change(d.Peers[index]);
        });
    }

    public void SendText(string peer, string text)
    {
        text = text.Trim();
        if (MessageLength(text) is < 1 or > MessageLimit)
            throw new ArgumentException($"文字消息须在 1 至 {MessageLimit} 字符之间。");
        RequirePeer(peer);
        Edit(d => d.Items.Add(new(Guid.NewGuid(), peer, true, "text", text, DateTimeOffset.Now, "queued")));
    }

    public async Task SendPath(string peer, string path)
    {
        RequirePeer(peer);
        var id = Guid.NewGuid();
        var source = Path.GetFullPath(path);
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        var packaged = Directory.Exists(source);
        if (packaged && (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请选择原始文件夹。");
        if (packaged)
            name += ".zip";
        var item = await Task.Run(() =>
        {
            var input = packaged ? Path.Combine(staging, id.ToString("N") + ".zip") : source;
            try
            {
                if (packaged)
                    Pack(source, input);
                using var file = File.OpenRead(input);
                var hash = Convert.ToHexString(SHA256.HashData(file));
                return new PigeonItem(id, peer, true, "file", SafeName(name), DateTimeOffset.Now,
                    "queued", file.Length, input, hash, SourceModified: File.GetLastWriteTimeUtc(input),
                    OriginalFolder: packaged ? source : null);
            }
            catch
            {
                if (packaged)
                    File.Delete(input);
                throw;
            }
        });
        try { Edit(d => d.Items.Add(item)); }
        catch
        {
            CleanOutgoing(item);
            throw;
        }
    }

    private void Pack(string source, string destination)
    {
        Directory.CreateDirectory(staging);
        using var archive = ZipFile.Open(destination, ZipArchiveMode.Create);
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var entry in Directory.EnumerateFileSystemEntries(source, "*", options))
        {
            stop.Token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, entry).Replace('\\', '/');
            if (Directory.Exists(entry))
                archive.CreateEntry(relative + "/");
            else
                archive.CreateEntryFromFile(entry, relative, CompressionLevel.Fastest);
        }
    }

    public void Answer(Guid id, bool accept) => SetState(id, accept ? "receiving" : "rejected");
    public void Cancel(Guid id)
    {
        lock (gate)
        {
            var item = data.Items.Find(item => item.Id == id);
            if (item == null || item.State is "sent" or "saved")
                return;
            SetState(id, item.Outgoing ? "cancelling" : "cancelled");
        }
    }

    public void Retry(Guid id) { var old=HistoryAll().FirstOrDefault(i=>i.Id==id);if(old is { Kind:"text",State:"expired" }) { SendText(old.Peer,old.Value);return; } SetState(id,"queued"); }

    public void ClearHistory(string peer)
    {
        var removed = new List<PigeonItem>();
        Edit(d =>
        {
            for (var i = d.Items.Count - 1; i >= 0; i--)
            {
                var item = d.Items[i];
                if (item.Peer != peer || item.State is not ("sent" or "saved" or "rejected" or "cancelled"))
                    continue;
                if (item.Outgoing)
                {
                    d.Items.RemoveAt(i);
                    removed.Add(item);
                }
                else
                    d.Items[i] = item with { Archived = true, Value = "", Path = null, Unread = false };
            }
        });
        foreach (var item in removed)
            CleanOutgoing(item);
    }

    private void RequirePeer(string peer)
    {
        if (!Peers().Any(item => item.Key == peer && item.State == "paired"))
            throw new InvalidOperationException("请先完成配对。");
    }

    private void Edit(Action<PigeonData> action)
    {
        bool changed;
        lock (gate)
        {
            var previousUnread = PigeonUnread.Counts(data);
            var snapshot = new PigeonData { Protocol = data.Protocol, Relay = data.Relay, Port = data.Port, Share = data.Share,
                AutoLimit = data.AutoLimit, Peers = [..data.Peers], Items = [..data.Items] };
            action(snapshot);
            ModuleFiles.Write(statePath, snapshot);
            data.Port = snapshot.Port;
            data.Protocol = snapshot.Protocol; data.Relay = snapshot.Relay;
            data.Share = snapshot.Share;
            data.AutoLimit = snapshot.AutoLimit;
            data.Peers = snapshot.Peers;
            data.Items = snapshot.Items;
            var currentUnread = PigeonUnread.Counts(data);
            changed = previousUnread.Count != currentUnread.Count || previousUnread.Any(item => currentUnread.GetValueOrDefault(item.Key) != item.Value);
        }
        if (changed)
        {
            try { UnreadChanged?.Invoke(); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Unread badge observer failed: " + error.Message); }
        }
    }

    private void SetState(Guid id, string state) => Edit(d =>
    {
        var index = d.Items.FindIndex(item => item.Id == id);
        if (index >= 0)
            d.Items[index] = d.Items[index] with { State = state };
    });

    private static void Replace<T>(List<T> list, Predicate<T> match, T value)
    {
        var index = list.FindIndex(match);
        if (index < 0) list.Add(value);
        else list[index] = value;
    }

    private void StartListener()
    {
        var server = new TcpListener(IPAddress.Any, data.Port);
        try
        {
            server.Start(24);
            listener = server;
            warning = "";
            _ = Task.Run(() => AcceptLoop(server, stop.Token));
        }
        catch (SocketException error) { server.Stop(); warning = error.SocketErrorCode == SocketError.AddressAlreadyInUse
            ? "通信端口已被占用，请在传书设置中更改。"
            : "无法监听通信端口，请检查局域网权限和通信端口设置。"; }
    }

    private async Task AcceptLoop(TcpListener server, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await server.AcceptTcpClientAsync(token);
                if (!connections.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _ = Serve(client, token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            lock(gate)if(!token.IsCancellationRequested&&ReferenceEquals(listener,server)){server.Stop();listener=null;warning="通信监听中断，正在自动恢复。";}
        }
    }

    private async Task Serve(TcpClient client, CancellationToken token, Stream? transport = null, string? relaySender = null)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var abort = timeout.Token.Register(client.Dispose);
                using var stream = PigeonWire.Encrypted(transport ?? client.GetStream(), relaySender);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = PigeonWire.OwnIdentity(stream,ConnectionIdentity()), ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, timeout.Token);
                var remote = PigeonWire.Fingerprint(stream.RemoteCertificate!);
                var packet = await PigeonWire.Read(stream, timeout.Token);
                var peer = Peers().FirstOrDefault(item => item.Key == remote);
                if(packet.Op=="probe")await PigeonWire.Send(stream,new("ok",Name:Environment.MachineName),timeout.Token);
                else if (packet.Op == "pair")
                {
                    if(peer?.State=="outgoing"&&string.CompareOrdinal(remote,key)<0&&ValidSecret(packet.Secret)){
                        ChangePeer(remote,p=>p with{State="incoming",Secret=packet.Secret,Pull=packet.Transport=="pull-v1"});peer=Peers().First(p=>p.Key==remote);
                    }
                    if (peer == null && ValidSecret(packet.Secret) && packet.Port is > 0 and <= 65535 && Peers().Length < 256 &&
                        client.Client.RemoteEndPoint is IPEndPoint endpoint)
                    {
                        peer = new(remote, CleanName(packet.Name), relaySender == null ? endpoint.Address.ToString() : RelayAddress(remote), packet.Port, "incoming", false, packet.Transport=="pull-v1", packet.Secret);
                        var request = peer;
                        Edit(d => { if (!d.Peers.Any(item => item.Key == remote)) d.Peers.Add(request); });
                    }
                    await PigeonWire.Send(stream, new(peer?.State switch
                    {
                        "paired" => "paired", "incoming" or "outgoing" => "pending", _ => "rejected"
                    }, Name: Environment.MachineName, Secret: peer?.State is "incoming" or "outgoing" or "paired" ? peer.Secret : null), timeout.Token);
                }
                else if (peer?.State == "paired")
                {
                    if(packet.Transport=="pull-v1"&&!peer.Pull)
                    {
                        ChangePeer(remote,p=>p with{Pull=true});peer=peer with{Pull=true};
                    }
                    // Learn only after mutual TLS and pairing. Never trust a UDP announcement
                    // or a TCP source port as the peer's listening endpoint.
                    if(relaySender == null) RememberEndpoint(remote, client.Client.RemoteEndPoint as IPEndPoint, packet.Op == "ping" ? packet.Port : 0);
                    online[remote] = DateTimeOffset.UtcNow;
                    incomingRoute[remote] = relaySender == null ? "局域网直连" : "服务器转发";
                    if (packet.Op == "pull")
                        await PullMessage(stream,peer,timeout);
                    else if (packet.Op == "offer")
                        await ReceiveFile(stream, peer, packet, timeout);
                    else
                        await HandleMessage(stream, remote, packet, timeout.Token);
                }
                else
                    await PigeonWire.Send(stream, new("rejected"), timeout.Token);
                receiveWarning = "";
            }
            catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or
                OperationCanceledException or JsonException or UnauthorizedAccessException or CryptographicException or ArgumentException or InvalidOperationException or ObjectDisposedException)
            {
                ReceiveError?.Invoke(ex);
                if (ex is AuthenticationException or CryptographicException)
                    receiveWarning = "接收连接身份验证失败，请核对双方配对信息。";
                else if (ex is UnauthorizedAccessException)
                    receiveWarning = "无法保存接收到的消息，请检查数据目录权限。";
            }
            finally { connections.Release(); }
        }
    }

    private async Task HandleMessage(SslStream stream, string remote, PigeonPacket packet, CancellationToken token)
    {
        if (packet.Op == "text" && packet.Id != Guid.Empty && packet.Text is { Length: > 0 and <= LegacyReceiveLimit } text)
        {
            lock (gate)
            {
                if (!data.Items.Any(item => item.Id == packet.Id && item.Peer == remote && !item.Outgoing))
                    Edit(d => d.Items.Add(new(packet.Id, remote, false, "text", text, DateTimeOffset.Now, "saved", Unread: readingPeer != remote)));
            }
        }
        else if (packet.Op == "cancel")
        {
            lock (gate)
            {
                if (data.Items.Any(item => item.Id == packet.Id && item.Peer == remote &&
                    !item.Outgoing && item.State is "pending" or "receiving"))
                    SetState(packet.Id, "cancelled");
            }
        }
        else if (packet.Op != "ping")
        {
            await PigeonWire.Send(stream, new("rejected"), token);
            return;
        }
        await PigeonWire.Send(stream, new("ok"), token);
    }

    private async Task ReceiveFile(SslStream stream, PigeonPeer peer, PigeonPacket offer, CancellationTokenSource idle)
    {
        var token = idle.Token;
        if (offer.Id == Guid.Empty || offer.Size < 0 || offer.Digest?.Length != 64 || !offer.Digest.All(Uri.IsHexDigit) ||
            offer.Name is not { Length: > 0 and <= 240 })
        {
            await PigeonWire.Send(stream, new("rejected"), token);
            return;
        }
        PigeonItem item;
        lock (gate)
        {
            var existing = data.Items.Find(entry => entry.Id == offer.Id);
            item = existing ?? new(offer.Id, peer.Key, false, "file", SafeName(offer.Name),
                DateTimeOffset.Now, peer.Auto && offer.Size <= data.AutoLimit ? "receiving" : "pending",
                offer.Size, SharePath(), offer.Digest, Unread: readingPeer != peer.Key);
            if (existing == null)
                Edit(d => d.Items.Add(item));
        }

        if (item.Outgoing || item.Peer != peer.Key || item.Kind != "file" ||
            item.Digest != offer.Digest || item.Size != offer.Size ||
            item.State is "rejected" or "cancelled")
        {
            await PigeonWire.Send(stream, new("rejected"), token);
            return;
        }
        if (item.State != "receiving" || !transfers.TryAdd(item.Id, 0))
        {
            await PigeonWire.Send(stream, new(item.State == "saved" ? "ok" : "pending"), token);
            return;
        }

        var part = Path.Combine(item.Path!, ".appkeeper-" + item.Id.ToString("N") + ".partial");
        try
        {
            Directory.CreateDirectory(item.Path!);
            var name = SafeName(item.Value);
            using (var file = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 128 * 1024, true))
            {
                if (file.Length > item.Size) file.SetLength(0);
                file.Position = file.Length;
                await PigeonWire.Send(stream, new("resume", Size: file.Length), token);
                var buffer = new byte[128 * 1024];
                while (file.Position < item.Size)
                {
                    lock (gate)
                    {
                        if (!data.Items.Any(entry => entry.Id == item.Id && entry.State == "receiving"))
                            throw new OperationCanceledException();
                    }
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, item.Size - file.Position)), token);
                    if (read == 0) throw new EndOfStreamException();
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    progress[item.Id] = file.Position;
                }
                file.Flush(true);
                file.Position = 0;
                idle.CancelAfter(TimeSpan.FromMinutes(5));
                if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != item.Digest)
                {
                    file.SetLength(0);
                    await PigeonWire.Send(stream, new("retry"), token);
                    return;
                }
            }

            lock (gate)
            {
                if (!data.Items.Any(entry => entry.Id == item.Id && entry.State == "receiving"))
                    return;
                var path = Path.Combine(item.Path!, item.Id.ToString("N")[..8] + "-" + name);
                if (File.Exists(path))
                {
                    using var prior = File.OpenRead(path);
                    if (Convert.ToHexString(SHA256.HashData(prior)) != item.Digest)
                        path = Path.Combine(item.Path!, Guid.NewGuid().ToString("N")[..8] + "-" + name);
                }
                if (File.Exists(path))
                    File.Delete(part);
                else
                    File.Move(part, path);
                Edit(d =>
                {
                    var current = d.Items.Find(value => value.Id == item.Id)!;
                    Replace(d.Items, value => value.Id == item.Id, current with { Path = path, State = "saved" });
                });
            }
            await PigeonWire.Send(stream, new("ok"), token);
        }
        finally
        {
            transfers.TryRemove(item.Id, out _);
            progress.TryRemove(item.Id, out _);
            lock (gate)
                if (data.Items.Any(entry => entry.Id == item.Id && entry.State == "cancelled"))
                    File.Delete(part);
        }
    }

    private async Task DeliveryLoop(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                lock(gate)if(listener==null&&!token.IsCancellationRequested)StartListener();
                foreach (var peer in Peers().Where(item => (item.State is "paired" or "outgoing")&&!item.Pull))
                {
                    if (working.TryAdd(peer.Key, 0))
                        _ = Deliver(peer, token);
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
    }

    private async Task Deliver(PigeonPeer peer, CancellationToken token)
    {
        try
        {
            if (peer.State == "outgoing")
            {
                var answer = await Request(peer, new("pair", Name: Environment.MachineName, Port: Settings.Port, Secret: peer.Secret), token);
                if (answer.Op is "paired" or "rejected")
                    ChangePeer(peer.Key, p => p with { State = answer.Op, Secret=ValidSecret(answer.Secret)?answer.Secret:p.Secret });
                return;
            }

            var status = await Request(peer, new("ping", Port: Settings.Port), token);
            if (status.Op != "ok")
                return;
            online[peer.Key] = DateTimeOffset.UtcNow;
            foreach (var item in History(peer.Key).Where(item => item.Outgoing && item.State is "queued" or "cancelling")
                .OrderBy(item => item.Kind == "text" ? 0 : 1).ThenBy(item => item.At).Take(16))
            {
                if (item.Kind == "file" && item.State == "queued")
                {
                    if (transfers.TryAdd(item.Id, 0))
                        _ = SendFile(peer, item, token);
                    continue;
                }
                var answer = await Request(peer, item.State == "cancelling" ? new("cancel", item.Id) :
                    new("text", item.Id, item.Value), token);
                if (answer.Op == "ok")
                {
                    SetState(item.Id, item.State == "cancelling" ? "cancelled" : "sent");
                    if (item.State == "cancelling") CleanOutgoing(item);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or
            OperationCanceledException or JsonException or UnauthorizedAccessException or CryptographicException or ArgumentException or InvalidOperationException or ObjectDisposedException) { ConnectionFailed(peer.Key, ex); }
        finally { working.TryRemove(peer.Key, out _); }
    }

    private async Task SendFile(PigeonPeer peer, PigeonItem item, CancellationToken token)
    {
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (!File.Exists(item.Path))
            {
                SetState(item.Id, "failed");
                return;
            }
            var stamp = new FileInfo(item.Path!);
            if (stamp.Length != item.Size || item.SourceModified.HasValue && stamp.LastWriteTimeUtc != item.SourceModified)
            {
                SetState(item.Id, "failed");
                return;
            }
            idle.CancelAfter(TimeSpan.FromSeconds(10));
            var connection = await Connect(peer, idle.Token);
            using var client = connection.Client; using var stream = connection.Stream;
            using var abort = idle.Token.Register(client.Dispose);
            var answer = await Exchange(stream, new("offer", item.Id, Name: item.Value, Size: item.Size, Digest: item.Digest), idle.Token);
            if (answer.Op == "resume" && answer.Size >= 0 && answer.Size <= item.Size)
            {
                using var file = new FileStream(item.Path!, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
                if (file.Length != item.Size || item.SourceModified.HasValue && File.GetLastWriteTimeUtc(item.Path!) != item.SourceModified)
                {
                    SetState(item.Id, "failed");
                    return;
                }
                file.Position = answer.Size;
                var buffer = new byte[128 * 1024];
                while (file.Position < item.Size)
                {
                    lock (gate)
                    {
                        if (!data.Items.Any(entry => entry.Id == item.Id && entry.State == "queued"))
                            return;
                    }
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    var read = await file.ReadAsync(buffer, idle.Token);
                    if (read == 0) throw new EndOfStreamException();
                    await stream.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                    progress[item.Id] = file.Position;
                }
                idle.CancelAfter(TimeSpan.FromMinutes(5));
                answer = await PigeonWire.Read(stream, idle.Token);
            }
            if (answer.Op == "retry")
            {
                SetState(item.Id, "failed");
                return;
            }
            if (answer.Op is "rejected" or "ok")
            {
                SetState(item.Id, answer.Op == "ok" ? "sent" : "rejected");
                if (answer.Op == "rejected")
                    CleanOutgoing(item);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException or
            OperationCanceledException or JsonException or UnauthorizedAccessException or CryptographicException or ArgumentException or InvalidOperationException or ObjectDisposedException) { ConnectionFailed(peer.Key, ex); }
        finally { transfers.TryRemove(item.Id, out _); progress.TryRemove(item.Id, out _); }
    }

    private void CleanOutgoing(PigeonItem item)
    {
        if (item.Path == Path.Combine(staging, item.Id.ToString("N") + ".zip"))
            File.Delete(item.Path);
    }

    private async Task<PigeonPacket> Request(PigeonPeer peer, PigeonPacket packet, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(RelayConfig.Enabled ? 30 : 15));
        var connection = await Connect(peer, timeout.Token);
        using var client = connection.Client; using var stream = connection.Stream;
        using var abort = timeout.Token.Register(client.Dispose);
        var answer = await Exchange(stream, packet, timeout.Token);
        if (answer.Op == "rejected") connectionIssues[peer.Key] = "对方未认可当前配对，请核对双方的配对状态。";
        else connectionIssues.TryRemove(peer.Key, out _);
        return answer;
    }

    private async Task<(TcpClient Client, SslStream Stream)> Connect(PigeonPeer peer, CancellationToken token)
    {
        // Discovery is only a hint: a successful TCP connect does not prove this is
        // the paired app. Fall back after the complete TLS handshake fails too.
        var current = Peers().FirstOrDefault(p => p.Key == peer.Key) ?? peer;
        var known = Discovered().FirstOrDefault(p => p.Computer.Key == peer.Key);
        var targets = new[] { (current.Address, current.Port) }.ToList();
        if(relayDevices.TryGetValue(peer.Key,out var advertised)&&int.TryParse(advertised.GetValueOrDefault("port"),out var relayPort))
            targets.AddRange(advertised.GetValueOrDefault("hosts","").Split(',').Where(h=>IPAddress.TryParse(h,out var ip)&&!IPAddress.Any.Equals(ip)).Take(8).Select(h=>(h,relayPort)));
        targets=targets.Distinct().Take(8).ToList();
        var hintKey = peer.Key + "|" + known?.Address + "|" + known?.Computer.Port;
        if (known != null && (!failedHints.TryGetValue(hintKey, out var failedAt) || DateTimeOffset.UtcNow-failedAt>TimeSpan.FromSeconds(30)) && !targets.Contains((known.Address, known.Computer.Port)))
            targets.Insert(0, (known.Address, known.Computer.Port));
        Exception? failure = null;
        if(RelayConfig.Enabled&&directFailed.TryGetValue(peer.Key,out var failed)&&DateTimeOffset.UtcNow-failed<TimeSpan.FromSeconds(10))targets.Clear();
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            var client = new TcpClient(AddressFamily.InterNetwork);
            SslStream? stream = null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(RelayConfig.Enabled ? 2 : targets.Count > 1 ? 3 : 7));
            using var abort = attempt.Token.Register(client.Dispose);
            try
            {
                await client.ConnectAsync(target.Item1, target.Item2, attempt.Token);
                stream = PigeonWire.Encrypted(client.GetStream(), peer.Key.Length==64 ? peer.Key : null);
                await Authenticate(stream, attempt.Token);
                attempt.Token.ThrowIfCancellationRequested();
                if(known != null && target == (known.Address, known.Computer.Port))failedHints.TryRemove(hintKey,out _);
                directFailed.TryRemove(peer.Key,out _);route[peer.Key]="局域网直连";return (client, stream);
            }
            catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException)
            {
                stream?.Dispose(); client.Dispose(); failure = error;
                if(known != null && target == (known.Address, known.Computer.Port))failedHints[hintKey]=DateTimeOffset.UtcNow;
                foreach(var stale in failedHints.Where(p=>DateTimeOffset.UtcNow-p.Value>TimeSpan.FromSeconds(30)))failedHints.TryRemove(stale.Key,out _);
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            }
        }
        if(RelayConfig.Enabled && peer.Key.Length==64) {
            if(targets.Count>0)directFailed[peer.Key]=DateTimeOffset.UtcNow;
            var connection=await RelayTunnel(peer.Key,token);
            try { var stream=PigeonWire.Encrypted(connection.Stream,peer.Key); await Authenticate(stream,token); route[peer.Key]="服务器转发";return(connection.Client,stream); }
            catch { connection.Stream.Dispose();connection.Client.Dispose();throw; }
        }
        throw new IOException("无法连接对方的 IP / 端口。请检查 Windows 防火墙专用网络权限，以及 Wi-Fi 与有线网络是否互通。", failure);
    }
    private X509Certificate2 ConnectionIdentity(){lock(gate){stop.Token.ThrowIfCancellationRequested();return new X509Certificate2(identity);}}
    private Task Authenticate(SslStream stream, CancellationToken token) => stream.AuthenticateAsClientAsync(PigeonWire.ClientOptions(PigeonWire.OwnIdentity(stream,ConnectionIdentity())), token);

    private static async Task<PigeonPacket> Exchange(SslStream stream, PigeonPacket packet, CancellationToken token)
    {
        await PigeonWire.Send(stream, packet, token);
        return await PigeonWire.Read(stream, token);
    }

    private async Task DiscoveryLoop(CancellationToken token)
    {
        try
        {
            using var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.EnableBroadcast = true;
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            var receive = ListenForPeers(socket, token);
            do
            {
                try
                {
                    if (warning.Length == 0)
                        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new Discovery(key, Environment.MachineName, Settings.Port)),
                            new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), token);
                }
                catch (SocketException) { }
            } while (!receive.IsCompleted && await timer.WaitForNextTickAsync(token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
    }

    private async Task ListenForPeers(UdpClient socket, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var packet = await socket.ReceiveAsync(token);
                if (packet.Buffer.Length > 512) continue;
                try
                {
                    var ping = JsonSerializer.Deserialize<Discovery>(packet.Buffer);
                    if (ping?.Key is { Length: 64 } && ping.Key != key && ping.Key.All(Uri.IsHexDigit) &&
                        ping.Port is > 0 and <= 65535 && ping.Name is { Length: > 0 and <= 100 })
                    {
                        if (discovered.Count >= 256)
                        {
                            foreach (var stale in discovered.Where(pair => DateTimeOffset.UtcNow - pair.Value.LastSeen > TimeSpan.FromSeconds(12)))
                                discovered.TryRemove(stale.Key, out _);
                        }
                        if (discovered.Count < 256 || discovered.ContainsKey(ping.Key))
                            discovered[ping.Key] = new(ping, packet.RemoteEndPoint.Address.ToString(), DateTimeOffset.UtcNow);
                    }
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private static string CleanName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "未命名电脑" : string.Concat(name.Where(character => !char.IsControl(character)).Take(100));

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).Take(180).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? "文件" : clean;
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        SetReadingPeer(null);
        stop.Cancel();
        listener?.Stop();
        lock(gate)identity.Dispose();
    }
}
