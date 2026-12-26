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
    enum ActionKind { Reset,Position,Key,Button,Vertical,Horizontal }
    readonly record struct Packet(ActionKind Kind,int A,int B,long Target,long Time){
        internal const int Size=28;
        internal void Write(Span<byte> b){
            BinaryPrimitives.WriteInt32LittleEndian(b,(int)Kind);
            BinaryPrimitives.WriteInt32LittleEndian(b[4..],A);
            BinaryPrimitives.WriteInt32LittleEndian(b[8..],B);
            BinaryPrimitives.WriteInt64LittleEndian(b[12..],Target);
            BinaryPrimitives.WriteInt64LittleEndian(b[20..],Time);
        }
        internal static Packet Read(ReadOnlySpan<byte> b)=>new(
            (ActionKind)BinaryPrimitives.ReadInt32LittleEndian(b),
            BinaryPrimitives.ReadInt32LittleEndian(b[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(b[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(b[12..]),
            BinaryPrimitives.ReadInt64LittleEndian(b[20..]));
        internal bool Valid(long now){
            if(Kind==ActionKind.Reset)return Target==0&&A==0&&B==0;
            if(Target==0||Time<0||Time>now||now-Time>180)return false;
            return Kind switch{
                ActionKind.Position=>A is >=-3000000 and <=3000000 && B is >=-3000000 and <=3000000,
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
    static bool EligibleWindow(IntPtr w){
        if(w==IntPtr.Zero||GetWindowThreadProcessId(w,out uint pid)==0||pid==Environment.ProcessId)return false;
        try{
            using var target=Process.GetProcessById((int)pid);
            using var self=Process.GetCurrentProcess();
            if(target.SessionId!=self.SessionId)return false;
            if(target.ProcessName.ToLowerInvariant() is "consent" or "logonui" or "winlogon" or "lockapp"
                or "credentialuibroker" or "credentialdialogbroker")return false;
            var handle=OpenProcess(0x1000,false,pid);
            if(handle==IntPtr.Zero)return false;
            try{
                if(!OpenProcessToken(handle,8,out var token))return false;
                try{
                    using var user=new WindowsIdentity(token);
                    using var mine=WindowsIdentity.GetCurrent();
                    return mine.User is {} me&&user.User is {} owner&&me.Equals(owner)
                        &&GetTokenInformation(token,20,out uint elevated,4,out _)&&elevated!=0;
                }finally{CloseHandle(token);}
            }finally{CloseHandle(handle);}
        }catch{return false;}
    }
    static bool SendNative(NativeInput input)=>SendInput(1,new[]{input},Marshal.SizeOf<NativeInput>())==1;
    sealed class Receiver {
        readonly HashSet<int> pressed=new(),heldButtons=new();
        IntPtr last;
        uint lastPid;
        internal void Clear(){
            if(OnUserDesktop()){
                foreach(int code in heldButtons)SendNative(ButtonPacket(code,false));
                foreach(int key in pressed)SendNative(KeyPacket(key,false));
            }
            heldButtons.Clear();pressed.Clear();last=IntPtr.Zero;lastPid=0;
        }
        internal bool Apply(Packet msg){
            if(!msg.Valid(Environment.TickCount64))return false;
            if(msg.Kind==ActionKind.Reset){Clear();return true;}
            var window=GetForegroundWindow();
            if(window==IntPtr.Zero||window.ToInt64()!=msg.Target||!OnUserDesktop()){
                Clear();return true;
            }
            if(GetWindowThreadProcessId(window,out uint pid)==0)return false;
            if(last!=window||lastPid!=pid){
                Clear();
                if(!EligibleWindow(window))return true;
                last=window;lastPid=pid;
            }
            if(GetForegroundWindow()!=window)return true;
            bool down=msg.B==1;
            switch(msg.Kind){
                case ActionKind.Position:
                    int left=GetSystemMetrics(76),top=GetSystemMetrics(77);
                    return msg.A>=left&&msg.A<left+GetSystemMetrics(78)&&msg.B>=top
                        &&msg.B<top+GetSystemMetrics(79)&&SendPosition(msg.A,msg.B);
                case ActionKind.Key:
                    if(down)pressed.Add(msg.A);else if(!pressed.Remove(msg.A))return true;
                    return SendNative(KeyPacket(msg.A,down));
                case ActionKind.Button:
                    if(down?!heldButtons.Add(msg.A):!heldButtons.Remove(msg.A))return true;
                    return SendNative(ButtonPacket(msg.A,down));
                case ActionKind.Horizontal:case ActionKind.Vertical:
                    return SendNative(WheelPacket(msg.A,msg.Kind==ActionKind.Horizontal?0x1000u:0x800u));
                default:return false;
            }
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
                // A non-elevating, non-input build check, never accepted by a
                // real session. It cannot reach the receiver below.
                pipe.WriteByte(2);
                return pipe.ReadByte()==83?0:6;
            }
            pipe.WriteByte(1);
            var receiver=new Receiver();
            byte[] buf=new byte[Packet.Size];
            try{
                while(!parent.HasExited){
                    pipe.ReadExactly(buf);
                    if(parent.HasExited||!receiver.Apply(Packet.Read(buf)))break;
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
        internal async Task WaitForClose(CancellationToken stop){
            // Observe EOF on the authenticated pipe. Waiting on a higher
            // integrity process can itself be denied after successful consent.
            byte[] one=new byte[1];
            await pipe.ReadAsync(one,stop).ConfigureAwait(false);
        }
        internal static bool CheckLink(){
            try{
                using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var link=Task.Run(()=>Open(stop.Token,true)).GetAwaiter().GetResult();
                link.pipe.WriteByte(83);
                link.WaitForClose(stop.Token).GetAwaiter().GetResult();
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
        internal bool Write(Packet msg){
            try{
                msg.Write(buf);
                var pending=pipe.WriteAsync(buf.AsMemory());
                // Never leave the native input dispatcher waiting on a helper.
                if(pending.IsCompletedSuccessfully||pending.AsTask().Wait(32))return true;
            }catch(Exception){}
            pipe.Dispose();
            return false;
        }
        public void Dispose(){pipe.Dispose();child.Dispose();}
    }
}
