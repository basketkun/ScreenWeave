using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace ScreenWeave;

// Same executable, separate entry point. This process never opens a profile,
// network listener, Agent, clipboard, updater, Explorer handler or WPF window.
// The OS consent dialog is always handled by the local Windows user.
sealed partial class Input {
    internal const string AdminMode="--paired-desktop-input";
    internal const string LinkTestMode="--check-paired-link";
    [DllImport("kernel32",SetLastError=true)]static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
    [DllImport("kernel32",SetLastError=true)]static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);
    // The normal process owns a one-use user-only pipe. Both sides check
    // kernel-reported PIDs. A pipe name or a command line is never authority.
    static string PipeName(Guid id)=>"ScreenWeave.PairedInput."+id.ToString("N");
    static bool SameApp(Process parent,int server,bool test){
        using var self=Process.GetCurrentProcess();
        if(parent.Id!=server||parent.Id==self.Id||parent.HasExited||parent.SessionId!=self.SessionId
            ||(!test&&self.SessionId==0)||!string.Equals(parent.MainModule?.FileName,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))return false;
        if(!OpenProcessToken(parent.Handle,8,out var token))return false;
        try{
            using var other=new WindowsIdentity(token);
            using var mine=WindowsIdentity.GetCurrent();
            return mine.User is {} me&&other.User is {} peer&&me.Equals(peer);
        }finally{CloseHandle(token);}
    }
    internal static int ServeAdmin(string[] args){
        try{
            if(args.Length!=3||!int.TryParse(args[1],out int id)||id<=0||!Guid.TryParseExact(args[2],"N",out var nonce))return 2;
            bool test=args[0]==LinkTestMode;
            if(!test&&args[0]!=AdminMode)return 2;
            using var identity=WindowsIdentity.GetCurrent();
            if(!test&&!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))return 3;
            using var parent=Process.GetProcessById(id);
            using var pipe=new NamedPipeClientStream(".",PipeName(nonce),PipeDirection.InOut,
                PipeOptions.None,TokenImpersonationLevel.Identification);
            pipe.Connect(5000);
            if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out uint server)||!SameApp(parent,(int)server,test))return 4;
            if(test){
                // No user desktop, hooks or native output in the package test.
                pipe.WriteByte(2);
                return CheckPipeReceiver(pipe)?0:6;
            }
            pipe.WriteByte(1);
            ReceivePackets(pipe,parent);
            return 0;
        }catch(EndOfStreamException){return 0;}
        catch{return 5;}
    }

    sealed class AdminLink:IDisposable {
        readonly NamedPipeServerStream pipe;
        readonly OrderedWriter writer;
        readonly CancellationTokenSource disconnected=new();
        int stopped,disposed;
        void Disconnect(){
            if(Interlocked.Exchange(ref stopped,1)!=0)return;
            disconnected.Cancel();
            pipe.Dispose();
        }
        readonly Process child;
        TaskCompletionSource<Receipt>? waiting;
        internal bool IsConnected=>Volatile.Read(ref stopped)==0&&pipe.IsConnected;
        internal Receipt LastReceipt{get;private set;}
        internal async Task WaitForClose(CancellationToken stop){
            // One reader and one ordered writer. A late receipt belongs only to
            // its original request, even after the input thread timed out.
            using var watch=CancellationTokenSource.CreateLinkedTokenSource(stop,disconnected.Token);
            byte[] one=new byte[1];
            try{
                while(await pipe.ReadAsync(one,watch.Token).ConfigureAwait(false)!=0){
                    if(one[0] is <1 or >3)throw new InvalidDataException();
                    var reply=Interlocked.Exchange(ref waiting,null)??throw new InvalidDataException();
                    reply.TrySetResult((Receipt)one[0]);
                }
            }finally{Interlocked.Exchange(ref waiting,null)?.TrySetCanceled();}
        }
        internal static bool CheckLink(bool component=false){
            try{
                using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var sample=component?new InputPackage():null;
                using var link=Task.Run(()=>component?OpenRegistered(stop.Token,sample):Open(stop.Token,true)).GetAwaiter().GetResult();
                var close=link.WaitForClose(stop.Token);
                foreach(var step in PipeCases()){
                    if(!link.Write(step.packet with {Time=GetTickCount64()},test:true)
                        ||NeedsReceipt(step.packet.Kind)&&link.LastReceipt!=step.expected)return false;
                }
                close.GetAwaiter().GetResult();
                return link.child.WaitForExit(3000)&&link.child.ExitCode==0;
            }catch{return false;}
        }
        AdminLink(NamedPipeServerStream pipe,Process child){
            this.pipe=pipe;this.child=child;
            writer=new OrderedWriter(pipe,Disconnect);
        }
        // This route cannot ask for elevation. A previously registered,
        // interactive-user task can only start its fixed input component.
        internal static async Task<AdminLink> OpenRegistered(CancellationToken stop,InputPackage? fixture=null){
            using var self=Process.GetCurrentProcess();
            var id=Guid.NewGuid();
            string name=fixture!=null?"ScreenWeave.InputCheck."+id.ToString("N"):InputRegistration.Pipe(self.SessionId);
            var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,256,4096);
            Process? child=null;
            try{
                stop.ThrowIfCancellationRequested();
                if(fixture!=null)child=Process.Start(new ProcessStartInfo{
                    FileName=fixture.Exe,UseShellExecute=false,WorkingDirectory=Environment.SystemDirectory,
                    Arguments="--check "+id.ToString("N")
                })??throw new IOException();
                else InputRegistration.Start();
                using var wait=CancellationTokenSource.CreateLinkedTokenSource(stop);
                wait.CancelAfter(TimeSpan.FromSeconds(fixture==null?6:10));
                await pipe.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
                if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint client))
                    throw new UnauthorizedAccessException();
                if(fixture==null){
                    if(!string.Equals(PeerImage(client,true),InputRegistration.Host,StringComparison.OrdinalIgnoreCase))
                        throw new UnauthorizedAccessException();
                    child=Process.GetProcessById((int)client);
                }else if(client!=child!.Id)throw new UnauthorizedAccessException();
                byte[] ready=new byte[1];
                await pipe.ReadExactlyAsync(ready,wait.Token).ConfigureAwait(false);
                if(ready[0]!=(fixture==null?3:4))throw new UnauthorizedAccessException();
                return new AdminLink(pipe,child!);
            }catch{pipe.Dispose();child?.Dispose();throw;}
        }
        internal static async Task<AdminLink> Open(CancellationToken stop,bool test=false){
            var id=Guid.NewGuid();
            var pipe=new NamedPipeServerStream(PipeName(id),PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly|PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,256,4096);
            Process? child=null;
            try{
                stop.ThrowIfCancellationRequested();
                child=Process.Start(new ProcessStartInfo{
                    FileName=Environment.ProcessPath!,UseShellExecute=!test,Verb=test?"":"runas",
                    WorkingDirectory=Environment.SystemDirectory,
                    Arguments=$"{(test?LinkTestMode:AdminMode)} {Environment.ProcessId} {id:N}"
                })??throw new IOException();
                using var wait=CancellationTokenSource.CreateLinkedTokenSource(stop);
                wait.CancelAfter(TimeSpan.FromSeconds(10));
                await pipe.WaitForConnectionAsync(wait.Token);
                if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint client)||client!=child.Id)
                    throw new UnauthorizedAccessException();
                byte[] ready=new byte[1];
                await pipe.ReadExactlyAsync(ready,wait.Token);
                if(ready[0]!=(test?2:1))throw new UnauthorizedAccessException();
                return new AdminLink(pipe,child);
            }catch{pipe.Dispose();child?.Dispose();throw;}
        }
        async Task GuardLateReply(TaskCompletionSource<Receipt> reply){
            // Leave the pending slot owned by the timed-out packet. Never
            // mistake a late acknowledgement for the next click.
            try{await reply.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);}
            catch(TimeoutException){if(Volatile.Read(ref waiting)==reply)Disconnect();}
            catch(OperationCanceledException){}
        }
        internal bool Write(Packet msg,bool test=false){
            if(Volatile.Read(ref stopped)!=0)return false;
            TaskCompletionSource<Receipt>? reply=null;
            if(NeedsReceipt(msg.Kind)){
                if(writer.Busy)return false;
                reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
                if(Interlocked.CompareExchange(ref waiting,reply,null)!=null)return false;
            }
            try{
                bool timely=writer.Send(msg);
                if(reply==null)return timely;
                if(!timely||!reply.Task.Wait(test?3000:60)){
                    _=GuardLateReply(reply);
                    return false;
                }
                LastReceipt=reply.Task.Result;
                return true;
            }catch(Exception){Disconnect();return false;}
        }
        public void Dispose(){
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            Disconnect();
            child.Dispose();
            disconnected.Dispose();
        }
    }
}
