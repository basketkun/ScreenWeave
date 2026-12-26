using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

sealed partial class Input {
    // One writer (the native input loop), at most one in-flight frame plus
    // one release fence. Never reuse a buffer still owned by Windows. A busy
    // frame ends the current crossing, not the whole authenticated session.
    sealed class OrderedWriter(Stream stream,Action disconnect){
        readonly byte[] buffer=new byte[Packet.Size];
        Task prior=Task.CompletedTask;
        bool resetQueued;
        volatile bool broken;
        internal bool Busy=>!prior.IsCompleted;
        async Task Complete(Task write,bool reset){
            try{
                await write.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if(reset&&!broken)await stream.WriteAsync(new byte[Packet.Size]).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }catch{broken=true;disconnect();}
        }
        internal bool Send(Packet packet,int budget=32){
            try{
                if(broken)return false;
                if(Busy){
                    if(packet.Kind!=ActionKind.Reset)return false;
                    if(!resetQueued){resetQueued=true;prior=Complete(prior,true);}
                    return true;
                }
                resetQueued=false;
                packet.Write(buffer);
                var write=stream.WriteAsync(buffer.AsMemory());
                if(write.IsCompletedSuccessfully)return true;
                prior=Complete(write.AsTask(),false);
                return prior.Wait(budget)&&!broken;
            }catch{broken=true;disconnect();return false;}
        }
    }

    // Hold a real serialized frame past the old 32 ms cut-off. A reset must
    // follow exactly once, and the next operation still uses the same link.
    sealed class DelayedSink:MemoryStream {
        internal readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool delay=true;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data,CancellationToken stop=default){
            if(delay){delay=false;await ready.Task.WaitAsync(stop).ConfigureAwait(false);}
            await base.WriteAsync(data,stop).ConfigureAwait(false);
        }
    }
    internal static bool AdminBackpressureTest(){
        using var sink=new DelayedSink();
        int lost=0;
        var writer=new OrderedWriter(sink,()=>Interlocked.Increment(ref lost));
        var down=new Packet(ActionKind.Button,1,1,14,10,100);
        var next=new Packet(ActionKind.Vertical,120,0,14,10,150);
        if(writer.Send(down)||!writer.Busy||writer.Send(next)||!writer.Send(default)||!writer.Send(default))return false;
        sink.ready.SetResult();
        if(!SpinWait.SpinUntil(()=>!writer.Busy,2000)||lost!=0||!writer.Send(next))return false;
        sink.Position=0;
        var buf=new byte[Packet.Size];
        foreach(var expected in new[]{down,default,next}){
            ReadPacket(sink,buf);
            if(Packet.Read(buf)!=expected)return false;
        }
        if(sink.Position!=sink.Length)return false;
        using var failed=new DelayedSink();
        var broken=new OrderedWriter(failed,()=>Interlocked.Increment(ref lost));
        if(broken.Send(down,0))return false;
        failed.ready.SetException(new IOException());
        return SpinWait.SpinUntil(()=>!broken.Busy,2000)&&lost==1&&!broken.Send(next)&&failed.Length==0;
    }
}
