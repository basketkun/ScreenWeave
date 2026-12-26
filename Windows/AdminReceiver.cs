using System;
#if !SW_INPUT_HOST
using System.Buffers.Binary;
#endif
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace ScreenWeave;

// Compiled into both receivers. The dedicated input component has no WPF,
// application profile, network, clipboard, file transfer or Agent dependencies.
sealed partial class Input {
    [DllImport("kernel32")]static extern long GetTickCount64();
    static readonly int ReceiverPid=CurrentPid();
    static int CurrentPid(){using var p=Process.GetCurrentProcess();return p.Id;}
    static void ReadPacket(Stream stream,byte[] bytes){
        for(int offset=0;offset<bytes.Length;){
            int n=stream.Read(bytes,offset,bytes.Length-offset);
            if(n==0)throw new EndOfStreamException();
            offset+=n;
        }
    }
    internal const ulong Signature=0x535745415645;
    [StructLayout(LayoutKind.Sequential)]struct Point{public int X,Y;}
    [StructLayout(LayoutKind.Sequential)]struct MouseInput{public int x,y;public uint data,flags,time;public UIntPtr extra;}
    [StructLayout(LayoutKind.Sequential)]struct KeyInput{public ushort vk,scan;public uint flags,time;public UIntPtr extra;}
    [StructLayout(LayoutKind.Explicit,Size=40)]struct NativeInput{[FieldOffset(0)]public uint type;[FieldOffset(8)]public MouseInput mouse;[FieldOffset(8)]public KeyInput key;}
    [DllImport("user32")]static extern bool GetCursorPos(out Point p);
    [DllImport("user32")]static extern int GetSystemMetrics(int which);
    [DllImport("user32")]static extern uint SendInput(uint count,NativeInput[] ev,int size);
    [DllImport("user32")]static extern uint MapVirtualKeyW(uint key,uint kind);
    [DllImport("user32")]static extern IntPtr GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)]struct ClipRect{public int left,top,right,bottom;}
    [DllImport("user32")]static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
    [DllImport("kernel32")]static extern IntPtr OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32")]static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32")]static extern bool OpenProcessToken(IntPtr p,uint access,out IntPtr token);
    [DllImport("advapi32")]static extern bool GetTokenInformation(IntPtr token,int info,out uint value,uint size,out uint used);
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformationW(IntPtr handle,int index,StringBuilder name,int length,out int needed);
    static bool OnUserDesktop(){
        var desktop=OpenInputDesktop(0,false,1); // DESKTOP_READOBJECTS
        if(desktop==IntPtr.Zero)return false;
        try{
            var name=new StringBuilder(64);
            return GetUserObjectInformationW(desktop,2,name,name.Capacity*2,out _)
                &&string.Equals(name.ToString(),"Default",StringComparison.OrdinalIgnoreCase);
        }finally{CloseDesktop(desktop);}
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiThreadInfo {
        public uint size,flags;
        public IntPtr active,focus,capture,menuOwner,moveSize,caret;
        public ClipRect caretRect;
    }
    [DllImport("user32")]static extern bool GetGUIThreadInfo(uint thread,ref GuiThreadInfo info);
    [DllImport("user32")]static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")]static extern IntPtr GetAncestor(IntPtr window,uint kind);

    static IntPtr ChooseWindow(ActionKind kind,bool drag,IntPtr foreground,IntPtr hit,IntPtr capture,IntPtr moveSize){
        if(foreground==IntPtr.Zero||kind==ActionKind.Reset)return IntPtr.Zero;
        if(kind==ActionKind.Key||kind==ActionKind.Position&&!drag)return foreground;
        if(drag){
            if(moveSize!=IntPtr.Zero)return moveSize;
            if(capture!=IntPtr.Zero)return capture;
        }
        return hit!=IntPtr.Zero?hit:foreground;
    }
    static IntPtr InputWindow(ActionKind kind,bool drag,Point? requested=null){
        var front=GetForegroundWindow();
        if(front==IntPtr.Zero||kind==ActionKind.Key||kind==ActionKind.Position&&!drag)return front;
        var gui=new GuiThreadInfo{size=(uint)Marshal.SizeOf<GuiThreadInfo>()};
        if(drag&&!GetGUIThreadInfo(0,ref gui))gui=default;
        // A queued move can still be in the pipe when the next click is
        // enqueued. Resolve the intended point on the sending side. The
        // receiver independently checks the actual cursor after that move.
        var hit=requested is {} aim?WindowFromPoint(aim):
            GetCursorPos(out var p)?WindowFromPoint(p):IntPtr.Zero;
        var chosen=ChooseWindow(kind,drag,front,hit,gui.capture,gui.moveSize);
        // Normalize child handles without crossing a process boundary.
        var root=GetAncestor(chosen,2); // GA_ROOT
        return root!=IntPtr.Zero&&root!=chosen&&GetWindowThreadProcessId(chosen,out var a)!=0
            &&GetWindowThreadProcessId(root,out var b)!=0&&a==b?root:chosen;
    }
    static bool SameOwner(uint before,uint after)=>before!=0&&before==after;

    static bool SendPosition(double x,double y){
        int ox=GetSystemMetrics(76),oy=GetSystemMetrics(77),cw=GetSystemMetrics(78),ch=GetSystemMetrics(79);
        if(cw<2||ch<2)return false;
        int norm(double value,int origin,int size)=>(int)Math.Min(65535,Math.Max(0,Math.Round((value-origin+0.5)*65536/size)));
        var move=new NativeInput{type=0,mouse=new(){x=norm(x,ox,cw),y=norm(y,oy,ch),flags=0x8000|0x4000|1,extra=new UIntPtr(Signature)}};
        return SendInput(1,new[]{move},Marshal.SizeOf<NativeInput>())==1;
    }
    static NativeInput KeyPacket(int vk,bool down){
        int key=vk==0x10d?13:vk;bool ext=vk==0x10d||vk is 91 or 92 or 93 or 111 or 144 or 163 or 165 or 44 or 45 or 46 || (vk>=33&&vk<=40);
        ushort scan=(ushort)MapVirtualKeyW((uint)key,0);
        uint flags=(down?0u:2u)|(ext?1u:0u);
        if(scan!=0&&key<166){flags|=8;key=0;}
        return new(){type=1,key=new(){vk=(ushort)key,scan=scan,flags=flags,extra=new UIntPtr(Signature)}};
    }
    static NativeInput ButtonPacket(int code,bool down){
        uint f=code switch{1=>down?2u:4u,2=>down?8u:16u,3=>down?32u:64u,_=>down?128u:256u};
        return new(){type=0,mouse=new(){flags=f,data=(uint)Math.Max(0,code-3),extra=new UIntPtr(Signature)}};
    }
    static NativeInput WheelPacket(int n,uint flag)=>new(){type=0,mouse=new(){flags=flag,data=unchecked((uint)n),extra=new UIntPtr(Signature)}};
    enum ActionKind { Reset,Position,Key,Button,Vertical,Horizontal,CheckedPosition }
    enum Receipt:byte { Applied=1,Skipped,Refused }
    // A local write completing only puts bytes in the pipe. At an input
    // boundary wait for the desktop handler, never for a window's UI loop.
    static bool NeedsReceipt(ActionKind kind)=>kind is not (ActionKind.Reset or ActionKind.Position);
    readonly record struct Packet(ActionKind Kind,int A,int B,long Target,uint Owner,long Time){
        internal const int Size=32;
#if !SW_INPUT_HOST
        internal void Write(Span<byte> b){
            BinaryPrimitives.WriteInt32LittleEndian(b,(int)Kind);
            BinaryPrimitives.WriteInt32LittleEndian(b[4..],A);
            BinaryPrimitives.WriteInt32LittleEndian(b[8..],B);
            BinaryPrimitives.WriteInt64LittleEndian(b[12..],Target);
            BinaryPrimitives.WriteUInt32LittleEndian(b[20..],Owner);
            BinaryPrimitives.WriteInt64LittleEndian(b[24..],Time);
        }
#endif
        internal static Packet Read(byte[] b)=>new(
            (ActionKind)BitConverter.ToInt32(b,0),BitConverter.ToInt32(b,4),BitConverter.ToInt32(b,8),
            BitConverter.ToInt64(b,12),BitConverter.ToUInt32(b,20),BitConverter.ToInt64(b,24));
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

    static void ReceivePackets(Stream pipe,Process parent){
        var receiver=new Receiver(new UserDesktop());
        byte[] buf=new byte[Packet.Size];
        try{
            while(!parent.HasExited){
                ReadPacket(pipe,buf);
                var msg=Packet.Read(buf);
                if(parent.HasExited||!receiver.Apply(msg))break;
                if(NeedsReceipt(msg.Kind))pipe.WriteByte((byte)receiver.Result);
            }
        }finally{receiver.Clear();}
    }
    enum WindowAccess { Denied,Standard,Administrator }
    // Inspect only the process that Windows actually resolved. The account,
    // session, desktop and system-UI restrictions apply at both integrity levels.
    static WindowAccess InspectWindow(IntPtr w,uint expected){
        if(w==IntPtr.Zero||GetWindowThreadProcessId(w,out uint pid)==0
            ||pid!=expected||pid==ReceiverPid)return WindowAccess.Denied;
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
            long now=GetTickCount64();
            if(!msg.Valid(now)){
                if(msg.Time>=0&&now-msg.Time>180&&msg.Valid(msg.Time)){Clear();return true;}
                return false;
            }
            if(msg.Kind==ActionKind.Reset||!desktop.Ready){Clear();return true;}
            bool drag=heldButtons.Count!=0;
            var focus=desktop.Front;
            var target=desktop.Target(msg.Kind,drag);
            // GetForegroundWindow may briefly return NULL on activation.
            // During an existing same-owner drag discard that motion only.
            // A real release, a changed owner or a desktop switch still clears.
            if(msg.Kind==ActionKind.Position&&drag&&!focus.Present&&SameOwner(last.Pid,msg.Owner)
                &&(!target.Present||SameOwner(target.Pid,last.Pid)))return true;
            if(!focus.Present||!target.Present||!MatchesTarget(msg,target.Window,target.Pid,last.Pid,drag)){
                Clear();return true;
            }
            if(!SameOwner(last.Pid,target.Pid))Clear();
            if(target!=last&&desktop.Inspect(target)==WindowAccess.Denied
                ||focus!=target&&focus!=front&&desktop.Inspect(focus)==WindowAccess.Denied){
                Clear();return true;
            }
            var current=desktop.Front;
            if(current!=focus||desktop.Target(msg.Kind,drag)!=target){
                if(!current.Present&&drag&&msg.Kind==ActionKind.Position&&SameOwner(last.Pid,msg.Owner))return true;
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
}
