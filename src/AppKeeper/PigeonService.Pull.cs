using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Threading;
using System.Threading.Tasks;

namespace AppKeeper;

internal sealed partial class PigeonService
{
    private readonly ConcurrentDictionary<string,int> pullCursor=new();
    private async Task PullMessage(SslStream stream,PigeonPeer peer,CancellationTokenSource idle)
    {
        if(!peer.Pull){await PigeonWire.Send(stream,new("rejected"),idle.Token);return;}
        var pending=History(peer.Key).Where(i=>i.Outgoing&&i.State is "queued" or "cancelling").OrderBy(i=>i.At).ToArray();
        var item=pending.FirstOrDefault(i=>i.State=="cancelling"||i.Kind=="text");
        if(item==null&&pending.Length>0){var index=pullCursor.AddOrUpdate(peer.Key,0,(_,n)=>(n+1)%pending.Length);item=pending[index%pending.Length];}
        if(item==null){await PigeonWire.Send(stream,new("empty"),idle.Token);return;}
        if(item.State=="cancelling"||item.Kind=="text")
        {
            await PigeonWire.Send(stream,item.State=="cancelling"?new("cancel",item.Id):new("text",item.Id,item.Value),idle.Token);
            var ack=await PigeonWire.Read(stream,idle.Token);
            if(ack.Op=="ack"&&ack.Id==item.Id){SetState(item.Id,item.State=="cancelling"?"cancelled":"sent");if(item.State=="cancelling")CleanOutgoing(item);await PigeonWire.Send(stream,new("ok",item.Id),idle.Token);}
            return;
        }
        if(!transfers.TryAdd(item.Id,0)){await PigeonWire.Send(stream,new("empty"),idle.Token);return;}
        try
        {
            if(!File.Exists(item.Path)){SetState(item.Id,"failed");await PigeonWire.Send(stream,new("empty"),idle.Token);return;}
            using var file=new FileStream(item.Path!,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,true);
            if(file.Length!=item.Size||item.SourceModified.HasValue&&File.GetLastWriteTimeUtc(item.Path!)!=item.SourceModified){SetState(item.Id,"failed");await PigeonWire.Send(stream,new("empty"),idle.Token);return;}
            await PigeonWire.Send(stream,new("offer",item.Id,Name:item.Value,Size:item.Size,Digest:item.Digest),idle.Token);
            var answer=await PigeonWire.Read(stream,idle.Token);
            if(answer.Op=="resume"&&answer.Size>=0&&answer.Size<=item.Size)
            {
                file.Position=answer.Size;var buffer=new byte[128*1024];
                while(file.Position<file.Length)
                {
                    if(!History(peer.Key).Any(i=>i.Id==item.Id&&i.State=="queued"))return;
                    idle.CancelAfter(TimeSpan.FromSeconds(30));var count=await file.ReadAsync(buffer,idle.Token);if(count==0)throw new EndOfStreamException();
                    await stream.WriteAsync(buffer.AsMemory(0,count),idle.Token);progress[item.Id]=file.Position;
                }
                idle.CancelAfter(TimeSpan.FromMinutes(5));answer=await PigeonWire.Read(stream,idle.Token);
            }
            if(answer.Op=="ok")SetState(item.Id,"sent");
            else if(answer.Op=="rejected"){SetState(item.Id,"rejected");CleanOutgoing(item);}
            else if(answer.Op=="retry")SetState(item.Id,"failed");
        }
        finally{transfers.TryRemove(item.Id,out _);progress.TryRemove(item.Id,out _);}
    }
}
