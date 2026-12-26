using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

// A successful SendInput return only means the packet was queued. A higher
// integrity foreground can still leave the cursor exactly where it was.
sealed partial class Input {
    ulong routeToken;
    long lastVerified;
    (double x,double y)? initialLanding;

    // native_enter already verified this position. Rust can coalesce the next
    // motion with a newer sample. Drop only an exact first repeat, never a
    // nearby changed point, and never suppress a later deliberate return.
    static bool LandedAlready(ref (double x,double y)? landing,double x,double y){
        var prior=landing;
        landing=null;
        return prior is {} p&&p.x==x&&p.y==y;
    }
    long lastRecovery=-1;
    IntPtr lastRecoveryWindow;
    internal Func<bool>? ShowForRecovery;
    internal volatile bool RecoveryEnabled;
    static string RecoveryFile=>Path.Combine(Engine.Folder,"pointer-recovery.on");
    internal static bool LoadRecovery(){
        try{return !File.Exists(RecoveryFile)||File.ReadAllText(RecoveryFile)=="enabled-v1";}catch{return false;}
    }
    internal bool SetRecovery(bool value){
        try{
            File.WriteAllText(RecoveryFile,value?"enabled-v1":"disabled-v1");
            RecoveryEnabled=LoadRecovery();
            return RecoveryEnabled==value;
        }catch{return false;}
    }

    [DllImport("user32")]static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
    [DllImport("kernel32")]static extern IntPtr OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32")]static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32")]static extern bool OpenProcessToken(IntPtr p,uint access,out IntPtr token);
    [DllImport("advapi32")]static extern bool GetTokenInformation(IntPtr token,int info,out uint value,uint size,out uint used);
    static bool HigherForeground(IntPtr window){
        if(window==IntPtr.Zero||GetWindowThreadProcessId(window,out uint pid)==0||pid==Environment.ProcessId)return false;
        return HigherProcess(pid);
    }
    internal static bool HigherProcess(uint pid){
        var p=OpenProcess(0x1000,false,pid); // query only, never open a window for input
        if(p==IntPtr.Zero)return false;
        try{
            if(!OpenProcessToken(p,8,out var token))return false;
            try{return GetTokenInformation(token,20,out uint elevated,4,out _)&&elevated!=0;}
            finally{CloseHandle(token);}
        }finally{CloseHandle(p);}
    }
    static bool AnyHeld(){
        for(int i=1;i<255;i++)if(Held(i))return true;
        return false;
    }
    static bool At(Point p,double x,double y)=>Math.Abs(p.X-x)<=1&&Math.Abs(p.Y-y)<=1;
    static bool Same(Point a,Point b)=>a.X==b.X&&a.Y==b.Y;
    static bool Ours(){
        var w=GetForegroundWindow();
        return w!=IntPtr.Zero&&GetWindowThreadProcessId(w,out uint pid)!=0&&pid==Environment.ProcessId;
    }

    // The first check happens on the input thread. Opening a window, waiting
    // for activation and verifying it all happen asynchronously on the UI.
    static string? Gate(bool enabled,bool edge,bool held,bool stationary){
        if(!enabled)return "disabled";
        if(!edge)return "not_edge";
        if(held)return "held";
        return stationary?null:"moved";
    }
    static string? Recheck(bool same,bool held,bool free,bool higher,bool ready,long age,long since){
        if(!same)return "changed";
        if(held)return "held";
        if(!free)return "restricted";
        if(!higher)return "ordinary";
        if(!ready)return "busy";
        if(age<0||age>1100)return "expired";
        return since<8000?"cooldown":null;
    }
    void Report(string result){
        if(!closing)engine.Send(new{op="pointer_recovery",result});
    }
    void RejectPointer(ulong token,IntPtr window,bool stationary,Point before,long started){
        bool held=buttons.Count!=0||keyboard.Busy;
        accepted=false;
        var denied=engine.Send(new{op="native_reject",token});
        ReleaseAll();
        if(!denied.B("ok"))return;
        string? skipped=Gate(RecoveryEnabled,denied.B("edge"),held,stationary);
        if(skipped!=null){Report(skipped);return;}
        string epoch=receiveEpoch;
        OnUI(()=>Recover(window,before,epoch,started));
    }

    // Windows can decline Activate() even when Show() succeeded. Give it one
    // chance to settle. Only use the shell on our own PID, once, and only
    // while the original obstruction and all safety conditions still hold.
    static async Task<string> Surface(Func<bool,string?> stop,Func<bool> show,Func<bool> foreground,
        Action fallback,Func<int,Task> delay){
        if(stop(false) is string skip)return skip;
        if(!show())return "busy";
        if(foreground())return "confirmed";
        await delay(280);
        if(foreground())return "confirmed";
        if(stop(true) is string cancel)return cancel;
        fallback();
        if(!foreground())await delay(220);
        return foreground()?"confirmed":"refused";
    }
    async void Recover(IntPtr window,Point before,string epoch,long started){
        string? Stop(bool retry){
            if(closing||!RecoveryEnabled)return "disabled";
            var s=engine.Send(new{op="state"});
            bool ready=s.B("active")&&s.B("can_receive")&&!s.B("remote")&&!s.B("input_busy")
                &&!s.B("screen_off")&&!s.B("pairing")&&!s.B("source")&&!s.B("suspended")&&!s.B("halted")
                &&s.O("layout").S("epoch")==epoch;
            bool same=OnUserDesktop()&&window!=IntPtr.Zero&&window==GetForegroundWindow()
                &&GetCursorPos(out var current)&&Same(current,before);
            long now=Environment.TickCount64;
            return Recheck(same,AnyHeld(),FreeDesktop(),HigherForeground(window),ready,now-started,
                retry||lastRecovery<0||window!=lastRecoveryWindow?long.MaxValue:now-lastRecovery);
        }
        bool Show(){
            if(ShowForRecovery?.Invoke()!=true)return false;
            lastRecovery=Environment.TickCount64;lastRecoveryWindow=window;
            Report("attempt");return true;
        }
        try{
            string outcome=await Surface(Stop,Show,Ours,()=>{
                Report("fallback");ShellLinks.ActivateSelf(Environment.ProcessId);
            },Task.Delay);
            if(closing)return;
            Report(outcome);
            if(outcome=="confirmed")Notice(AdminEnabled&&!AdminActive?
                "需要继续操作管理员窗口时，点上方的「本次允许」":"已切回屏间。移开边缘后再推一次即可进入 Windows");
            if(outcome=="refused")Notice("Windows 未允许切换。请在电脑上切回普通窗口，再碰边");
        }catch(Exception){Report("refused");}
    }

    // Read back only the first landing and sparse checks on long sessions.
    // The fast path does not wait, post to WPF or generate a second move.
    bool VerifiedMove(ulong token,double x,double y,bool entry){
        var start=Environment.TickCount64;
        var window=entry?GetForegroundWindow():IntPtr.Zero;
        bool prior=GetCursorPos(out var before);
        if(!prior&&!CheckDesktop())return false;
        bool sent=MoveRemote(x,y,true);
        bool stationary=prior&&!At(before,x,y);
        for(int i=0;i<3;i++){
            if(i!=0)Thread.Sleep(i==1?1:8);
            if(!GetCursorPos(out var actual)){stationary=false;break;}
            if(sent&&At(actual,x,y)){
                if(entry&&pointerWriter!=null&&prior&&!At(before,x,y)&&HigherForeground(window))adminLanded=true;
                lastVerified=Environment.TickCount64;return true;
            }
            stationary&=Same(before,actual);
            if(!sent)break;
        }
        if(CheckDesktop())RejectPointer(token,window,stationary,before,start);
        return false;
    }

    void Enter(JsonObject e,long queued){
        accepted=false;adminLanded=false;initialLanding=null;
        if(!receiving||captured||e.B("login")||receiveEpoch.Length==0||receiveEpoch!=e.S("epoch")
           ||Environment.TickCount64-queued>=400||e["token"]?.GetValue<ulong>() is not ulong token)return;
        if(e.B("pointer")){
            if(e["x"]==null||e["y"]==null||!engine.Send(new{op="native_probe",token}).B("ok"))return;
            pairedPointer=e.B("paired_pointer");
            pointerWriter=pairedPointer?adminLink:null;
            requestedPoint=null;
            if(!VerifiedMove(token,e.D("x"),e.D("y"),true))return;
        }
        accepted=engine.Send(new{op="native_confirm",token,admin_landing=adminLanded}).B("ok");
        if(accepted){
            routeToken=token;
            if(e.B("pointer"))initialLanding=(e.D("x"),e.D("y"));
        }
        else EndPairedPointer();
    }
    void ReceiveMotion(double x,double y){
        if(LandedAlready(ref initialLanding,x,y))return;
        if(Environment.TickCount64-lastVerified>=120){
            VerifiedMove(routeToken,x,y,false);
        }else if(!MoveRemote(x,y))RejectPointer(routeToken,IntPtr.Zero,false,default,Environment.TickCount64);
    }
    internal static bool LandingSelfTest(){
        (double x,double y)? first=(-18,260);
        if(!LandedAlready(ref first,-18,260)||LandedAlready(ref first,-18,260))return false;
        first=(-18,260);
        if(LandedAlready(ref first,-17.8,260)||LandedAlready(ref first,-18,260))return false;
        var original=new Point{X=-18,Y=260};
        var arrived=new Point{X=-6,Y=260};
        return !At(original,-6,260)&&At(arrived,-6,260)&&At(arrived,-6.49,260.5)
            &&!Same(original,arrived)&&Same(original,original)
            &&Gate(true,true,false,true)==null
            &&Gate(false,true,false,true)=="disabled"&&Gate(true,false,false,true)=="not_edge"
            &&Gate(true,true,true,true)=="held"&&Gate(true,true,false,false)=="moved";
    }
    internal static bool RecoverySelfTest(){
        if(Recheck(true,false,true,true,true,50,9000)!=null
            ||Recheck(false,false,true,true,true,50,9000)!="changed"
            ||Recheck(true,true,true,true,true,50,9000)!="held"
            ||Recheck(true,false,false,true,true,50,9000)!="restricted"
            ||Recheck(true,false,true,false,true,50,9000)!="ordinary"
            ||Recheck(true,false,true,true,false,50,9000)!="busy"
            ||Recheck(true,false,true,true,true,1101,9000)!="expired"
            ||Recheck(true,false,true,true,true,50,7999)!="cooldown")return false;
        // No windows, hooks, keys or cursor movement in the test.
        bool Trial(int at,string? cancel,string expected,int fallbacks){
            int stage=0,shown=0,calls=0;
            var result=Surface(retry=>retry?cancel:null,()=>{shown++;stage=1;return true;},
                ()=>stage==at,()=>{calls++;stage=3;},_=>{stage++;return Task.CompletedTask;})
                .GetAwaiter().GetResult();
            return result==expected&&shown==1&&calls==fallbacks;
        }
        return Trial(1,null,"confirmed",0)&&Trial(2,null,"confirmed",0)
            &&Trial(3,null,"confirmed",1)&&Trial(4,null,"confirmed",1)
            &&Trial(5,null,"refused",1)&&Trial(5,"changed","changed",0)
            &&Trial(5,"held","held",0)&&Trial(5,"expired","expired",0);
    }
}
