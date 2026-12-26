using System;
using System.Buffers.Binary;
using System.Collections.Generic;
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
    enum ActionKind { Reset,Position,Key,Button,Vertical,Horizontal,CheckedPosition }
    enum Receipt:byte { Applied=1,Skipped,Refused }
    // A local write completing only puts bytes in the pipe. At an input
    // boundary wait for the desktop handler, never for a window's UI loop.
    static bool NeedsReceipt(ActionKind kind)=>kind is not (ActionKind.Reset or ActionKind.Position);
    readonly record struct Packet(ActionKind Kind,int A,int B,long Target,uint Owner,long Time){
        internal const int Size=32;
        internal void Write(Span<byte> b){
            BinaryPrimitives.WriteInt32LittleEndian(b,(int)Kind);
            BinaryPrimitives.WriteInt32LittleEndian(b[4..],A);
            BinaryPrimitives.WriteInt32LittleEndian(b[8..],B);
            BinaryPrimitives.WriteInt64LittleEndian(b[12..],Target);
            BinaryPrimitives.WriteUInt32LittleEndian(b[20..],Owner);
            BinaryPrimitives.WriteInt64LittleEndian(b[24..],Time);
        }
        internal static Packet Read(ReadOnlySpan<byte> b)=>new(
            (ActionKind)BinaryPrimitives.ReadInt32LittleEndian(b),
            BinaryPrimitives.ReadInt32LittleEndian(b[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(b[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(b[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[20..]),
            BinaryPrimitives.ReadInt64LittleEndian(b[24..]));
        internal bool Valid(long now){
            if(Kind==ActionKind.Reset)return Target==0&&Owner==0&&A==0&&B==0;
            if(Target==0||Owner==0||Time<0||Time>now||now-Time>180)return false;
            return Kind switch{
                ActionKind.Position or ActionKind.CheckedPosition=>A is >=-3000000 and <=3000000 && B is >=-3000000 and <=3000000,
                ActionKind.Key=>KeyMap.ToVk.ContainsValue(A)&&B is 0 or 1,
                ActionKind.Button=>A is >=1 and <=5 && B is 0 or 1,
                ActionKind.Vertical or ActionKind.Horizontal=>A is >=-12000 and <=12000 && A!=0 && B==0,
                _=>false
            };
        }
    }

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
    enum WindowAccess { Denied,Standard,Administrator }
    // Inspect only the process that Windows actually resolved. The account,
    // session, desktop and system-UI restrictions apply at both integrity levels.
    static WindowAccess InspectWindow(IntPtr w,uint expected){
        if(w==IntPtr.Zero||GetWindowThreadProcessId(w,out uint pid)==0
            ||pid!=expected||pid==Environment.ProcessId)return WindowAccess.Denied;
        try{
            using var target=Process.GetProcessById((int)pid);
            using var self=Process.GetCurrentProcess();
            if(target.SessionId!=self.SessionId)return WindowAccess.Denied;
            if(target.ProcessName.ToLowerInvariant() is "consent" or "logonui" or "winlogon" or "lockapp"
                or "credentialuibroker" or "credentialdialogbroker")return WindowAccess.Denied;
            var handle=OpenProcess(0x1000,false,pid);
            if(handle==IntPtr.Zero)return WindowAccess.Denied;
            try{
                if(!OpenProcessToken(handle,8,out var token))return WindowAccess.Denied;
                try{
                    using var user=new WindowsIdentity(token);
                    using var mine=WindowsIdentity.GetCurrent();
                    if(mine.User is not {} me||user.User is not {} owner||!me.Equals(owner)
                        ||!GetTokenInformation(token,20,out uint elevated,4,out _))return WindowAccess.Denied;
                    return elevated!=0?WindowAccess.Administrator:WindowAccess.Standard;
                }finally{CloseHandle(token);}
            }finally{CloseHandle(handle);}
        }catch{return WindowAccess.Denied;}
    }
    static bool SendNative(NativeInput input)=>SendInput(1,new[]{input},Marshal.SizeOf<NativeInput>())==1;
    static bool MatchesTarget(Packet msg,IntPtr window,uint pid,uint heldOwner,bool drag){
        if(!SameOwner(pid,msg.Owner)||window==IntPtr.Zero)return false;
        if(window.ToInt64()==msg.Target)return true;
        // A capture owner or title bar can change between the two checks.
        // Never redirect a fresh press, wheel or key to a different target.
        return drag&&SameOwner(heldOwner,pid)&&(msg.Kind==ActionKind.Position
            ||msg.Kind==ActionKind.Button&&msg.B==0);
    }
    readonly record struct WindowIdentity(IntPtr Window,uint Pid){
        internal bool Present=>Window!=IntPtr.Zero&&Pid!=0;
        internal static WindowIdentity Read(IntPtr w)=>w!=IntPtr.Zero&&GetWindowThreadProcessId(w,out var pid)!=0?new(w,pid):default;
    }
    interface IDesktop {
        bool Ready{get;}
        WindowIdentity Front{get;}
        WindowIdentity Target(ActionKind kind,bool drag);
        WindowAccess Inspect(WindowIdentity surface);
        bool Emit(ActionKind kind,int a,int b);
    }
    sealed class UserDesktop:IDesktop {
        public bool Ready=>OnUserDesktop();
        public WindowIdentity Front=>WindowIdentity.Read(GetForegroundWindow());
        public WindowIdentity Target(ActionKind kind,bool drag)=>WindowIdentity.Read(InputWindow(kind,drag));
        public WindowAccess Inspect(WindowIdentity surface)=>InspectWindow(surface.Window,surface.Pid);
        public bool Emit(ActionKind kind,int a,int b){
            switch(kind){
                case ActionKind.Position:
                    int left=GetSystemMetrics(76),top=GetSystemMetrics(77);
                    return a>=left&&a<left+GetSystemMetrics(78)&&b>=top
                        &&b<top+GetSystemMetrics(79)&&SendPosition(a,b);
                case ActionKind.Key:return SendNative(KeyPacket(a,b==1));
                case ActionKind.Button:return SendNative(ButtonPacket(a,b==1));
                case ActionKind.Horizontal:case ActionKind.Vertical:
                    return SendNative(WheelPacket(a,kind==ActionKind.Horizontal?0x1000u:0x800u));
                default:return false;
            }
        }
    }
    sealed class Receiver(IDesktop desktop) {
        readonly HashSet<int> pressed=new(),heldButtons=new();
        WindowIdentity last,front;
        internal Receipt Result{get;private set;}
        internal void Clear(){
            if((heldButtons.Count!=0||pressed.Count!=0)&&desktop.Ready){
                foreach(int code in heldButtons)desktop.Emit(ActionKind.Button,code,0);
                foreach(int key in pressed)desktop.Emit(ActionKind.Key,key,0);
            }
            heldButtons.Clear();pressed.Clear();last=front=default;
        }
        internal bool Apply(Packet msg){
            Result=Receipt.Skipped;
            if(msg.Kind==ActionKind.CheckedPosition)msg=msg with {Kind=ActionKind.Position};
            long now=Environment.TickCount64;
            if(!msg.Valid(now)){
                if(msg.Time>=0&&now-msg.Time>180&&msg.Valid(msg.Time)){Clear();return true;}
                return false;
            }
            if(msg.Kind==ActionKind.Reset||!desktop.Ready){Clear();return true;}
            bool drag=heldButtons.Count!=0;
            var focus=desktop.Front;
            var target=desktop.Target(msg.Kind,drag);
            if(!focus.Present||!target.Present||!MatchesTarget(msg,target.Window,target.Pid,last.Pid,drag)){
                Clear();return true;
            }
            if(!SameOwner(last.Pid,target.Pid))Clear();
            if(target!=last&&desktop.Inspect(target)==WindowAccess.Denied
                ||focus!=target&&focus!=front&&desktop.Inspect(focus)==WindowAccess.Denied){
                Clear();return true;
            }
            if(desktop.Front!=focus||desktop.Target(msg.Kind,drag)!=target){
                Clear();return true;
            }
            last=target;front=focus;
            bool down=msg.B==1;
            if(msg.Kind==ActionKind.Key){
                if(down)pressed.Add(msg.A);else if(!pressed.Remove(msg.A))return true;
            }else if(msg.Kind==ActionKind.Button){
                if(down?!heldButtons.Add(msg.A):!heldButtons.Remove(msg.A))return true;
            }
            if(desktop.Emit(msg.Kind,msg.A,msg.B))Result=Receipt.Applied;
            else{
                // A transient denial does not invalidate the authenticated
                // link. Clear held state and never retry a rejected click.
                Result=Receipt.Refused;
                Clear();
            }
            return true;
        }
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
            var receiver=new Receiver(new UserDesktop());
            byte[] buf=new byte[Packet.Size];
            try{
                while(!parent.HasExited){
                    pipe.ReadExactly(buf);
                    var msg=Packet.Read(buf);
                    if(parent.HasExited||!receiver.Apply(msg))break;
                    if(NeedsReceipt(msg.Kind))pipe.WriteByte((byte)receiver.Result);
                }
            }finally{receiver.Clear();}
            return 0;
        }catch(EndOfStreamException){return 0;}
        catch{return 5;}
    }

    sealed class AdminLink:IDisposable {
        readonly NamedPipeServerStream pipe;
        readonly byte[] buf=new byte[Packet.Size];
        readonly Process child;
        TaskCompletionSource<Receipt>? waiting;
        internal Receipt LastReceipt{get;private set;}
        internal async Task WaitForClose(CancellationToken stop){
            // One reader and one ordered writer. A late receipt belongs only to
            // its original request, even after the input thread timed out.
            byte[] one=new byte[1];
            try{
                while(await pipe.ReadAsync(one,stop).ConfigureAwait(false)!=0){
                    if(one[0] is <1 or >3)throw new InvalidDataException();
                    var reply=Interlocked.Exchange(ref waiting,null)??throw new InvalidDataException();
                    reply.TrySetResult((Receipt)one[0]);
                }
            }finally{Interlocked.Exchange(ref waiting,null)?.TrySetCanceled();}
        }
        internal static bool CheckLink(){
            try{
                using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var link=Task.Run(()=>Open(stop.Token,true)).GetAwaiter().GetResult();
                var close=link.WaitForClose(stop.Token);
                foreach(var step in PipeCases()){
                    if(!link.Write(step.packet with {Time=Environment.TickCount64},test:true)
                        ||NeedsReceipt(step.packet.Kind)&&link.LastReceipt!=step.expected)return false;
                }
                close.GetAwaiter().GetResult();
                return link.child.WaitForExit(3000)&&link.child.ExitCode==0;
            }catch{return false;}
        }
        AdminLink(NamedPipeServerStream pipe,Process child){this.pipe=pipe;this.child=child;}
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
        internal bool Write(Packet msg,bool test=false){
            TaskCompletionSource<Receipt>? reply=null;
            if(NeedsReceipt(msg.Kind)){
                reply=new(TaskCreationOptions.RunContinuationsAsynchronously);
                if(Interlocked.CompareExchange(ref waiting,reply,null)!=null)return false;
            }
            try{
                msg.Write(buf);
                var pending=pipe.WriteAsync(buf.AsMemory());
                if(!pending.IsCompletedSuccessfully&&!pending.AsTask().Wait(32)){
                    pipe.Dispose();return false;
                }
                if(reply==null)return true;
                // A busy helper cannot hold the input loop indefinitely. A
                // reset always remains writable and releases a partial drag.
                if(!reply.Task.Wait(test?3000:60))return false;
                LastReceipt=reply.Task.Result;
                return true;
            }catch(Exception){pipe.Dispose();return false;}
        }
        public void Dispose(){pipe.Dispose();child.Dispose();}
    }
}
