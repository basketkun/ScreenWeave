using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

// Explorer's per-user SendTo shortcut passes one command line per selection.
// Direct entries carry a live menu ticket. The generic shortcut has no ticket.
internal static class ExplorerSend {
    internal sealed record Request(string? Ticket,string[] Files);
    internal static Request? Parse(string[] values){
        if(values.Length>=3&&values[0]==ShellLinks.Direct&&ShellLinks.Ticket(values[1]))
            return Valid(values[2..])?new Request(values[1],values[2..]):null;
        return Valid(values)?new Request(null,values):null;
    }
    const int Limit=256*1024;
    static string PipeName {
        get {
            using var user=WindowsIdentity.GetCurrent();
            using var process=Process.GetCurrentProcess();
            return $"ScreenWeave.SendTo.{user.User!.Value}.{process.SessionId}";
        }
    }
    internal static bool Valid(string[]? paths)=>paths is {Length:>0 and <=128} &&
        paths.All(p=>!string.IsNullOrEmpty(p)&&Path.IsPathFullyQualified(p)&&Path.IsPathRooted(p)
            &&p.Length>3&&char.IsAsciiLetter(p[0])&&p[1]==':'&&p[2]=='\\'
            &&p.IndexOf(':',2)<0&&p.IndexOfAny(Path.GetInvalidPathChars())<0);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
    static bool SameDesktop(PipeStream pipe){
        uint pid;
        bool found=pipe is NamedPipeServerStream
            ?GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid)
            :GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid);
        if(!found||pid==0)return false;
        using var other=Process.GetProcessById(checked((int)pid));
        using var self=Process.GetCurrentProcess();
        return self.SessionId==other.SessionId&&Environment.ProcessPath is string path&&
            string.Equals(path,other.MainModule?.FileName,StringComparison.OrdinalIgnoreCase)&&!other.HasExited;
    }
    internal static void Listen(Func<Request,CancellationToken,Task<bool>> stage,CancellationToken stop)=>
        _=Task.Run(()=>Serve(PipeName,stage,stop));
    static async Task Serve(string name,Func<Request,CancellationToken,Task<bool>> stage,CancellationToken stop){
        while(!stop.IsCancellationRequested){
            try{
                using var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(stop);
                if(!SameDesktop(pipe))continue;
                using var timer=CancellationTokenSource.CreateLinkedTokenSource(stop);
                timer.CancelAfter(4000);
                var header=new byte[4];
                await pipe.ReadExactlyAsync(header,timer.Token);
                int count=BitConverter.ToInt32(header);
                if(count is <=0 or >Limit)continue;
                var data=new byte[count];
                await pipe.ReadExactlyAsync(data,timer.Token);
                var request=Parse(JsonSerializer.Deserialize<string[]>(data)??Array.Empty<string>());
                bool accepted=request!=null&&await stage(request,timer.Token);
                await pipe.WriteAsync(new byte[]{accepted?(byte)1:(byte)0},timer.Token);
            }catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
            catch(Exception){
                // A broken launcher must not stop the input or transfer loops.
                if(!stop.IsCancellationRequested)await Task.Delay(200);
            }
        }
    }
    internal static bool Forward(string[] paths){
        try{return Forward(PipeName,paths).GetAwaiter().GetResult();}
        catch{return false;}
    }
    static async Task<bool> Forward(string name,string[] paths){
        var data=JsonSerializer.SerializeToUtf8Bytes(paths);
        if(data.Length>Limit)return false;
        using var timer=new CancellationTokenSource(5000);
        using var pipe=new NamedPipeClientStream(".",name,PipeDirection.InOut,
            PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(timer.Token);
        if(!SameDesktop(pipe))return false;
        await pipe.WriteAsync(BitConverter.GetBytes(data.Length),timer.Token);
        await pipe.WriteAsync(data,timer.Token);
        var ack=new byte[1];
        await pipe.ReadExactlyAsync(ack,timer.Token);
        return ack[0]==1;
    }
    internal static bool SelfTest()=>Task.Run(async ()=>{
        string name="ScreenWeave.SendTo.Test."+Guid.NewGuid().ToString("N");
        string[] files={@"C:\论文 A\文献 (1).pdf",@"D:\材料\图表 & 附录",@"C:\资料\--request-update"};
        if(!Valid(files)||Valid(new string[0])||Valid(Enumerable.Repeat(files[0],129).ToArray()))return false;
        using var stop=new CancellationTokenSource(15000);
        int calls=0;
        var id=Guid.NewGuid().ToString("N");
        var direct=new[]{ShellLinks.Direct,id}.Concat(files).ToArray();
        var server=Serve(name,(p,_)=>{
            calls++;
            return Task.FromResult(p.Files.SequenceEqual(files)&&(calls==1?p.Ticket==null:calls==2&&p.Ticket==id));
        },stop.Token);
        try{
            return !await Forward(name,new[]{files[0],"--take-over"})
                &&!await Forward(name,new[]{@"\\host\doc\paper.pdf"})
                &&!await Forward(name,new[]{@"C:\paper.pdf:stream"})
                &&!await Forward(name,new[]{ShellLinks.Direct,"invalid",files[0]})
                &&!await Forward(name,new[]{ShellLinks.Direct,id,"--request-update"})
                &&await Forward(name,files)&&await Forward(name,direct)
                &&!await Forward(name,direct)&&calls==3;
        }finally{stop.Cancel();await server;}
    }).GetAwaiter().GetResult();
}

// Directory walks and file-provider calls share one worker. The bound includes
// the running job and applies to Explorer, drops and in-app file pickers.
internal sealed class FilePreparation {
    readonly SemaphoreSlim reader=new(1,1);
    int outstanding;
    internal bool Busy=>Volatile.Read(ref outstanding)>0;
    internal Task<T>? TryRead<T>(Func<T> read){
        if(Interlocked.Increment(ref outstanding)>4){
            Interlocked.Decrement(ref outstanding);
            return null;
        }
        return Run();
        async Task<T> Run(){
            await reader.WaitAsync().ConfigureAwait(false);
            try{return await Task.Run(read).ConfigureAwait(false);}
            finally{Interlocked.Decrement(ref outstanding);reader.Release();}
        }
    }
    internal static bool SelfTest(){
        var queue=new FilePreparation();
        using var gate=new ManualResetEventSlim();
        int active=0,finished=0;
        int Scan(){
            if(Interlocked.Increment(ref active)!=1)throw new InvalidOperationException("concurrent file scan");
            try{
                if(!gate.Wait(5000))throw new TimeoutException();
                return Interlocked.Increment(ref finished);
            }finally{Interlocked.Decrement(ref active);}
        }
        var batch=Enumerable.Range(0,4).Select(_=>queue.TryRead(Scan)!).ToArray();
        bool bounded=queue.Busy&&queue.TryRead(Scan)==null;
        gate.Set();
        if(!bounded||!Task.WaitAll(batch,8000)||queue.Busy||finished!=4)return false;
        var later=queue.TryRead(Scan);
        return later!=null&&later.Wait(5000)&&later.Result==5&&!queue.Busy;
    }
}
