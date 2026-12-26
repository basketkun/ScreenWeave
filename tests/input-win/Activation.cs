// Replace the operating system and pipe only. Test code never opens a
// desktop, injects input, contacts the network, or launches a helper.
using System;
using System.Collections.Generic;
namespace ScreenWeave;
sealed partial class Input {
    long lastVerified=-10000,lastInputNotice=-10000;
    bool desktopReady=true,accepted=true,pairedPointer=true,adminLanded;
    int returns,emitted,actualX=190,actualY=200;
    bool missing,secure;
    long now=1000;
    IntPtr target=new IntPtr(11);
    struct Point{public int X,Y;}
    struct NativeInput{}
    sealed class FakeLink{
        internal Receipt LastReceipt{get;set;}=Receipt.Applied;
        internal bool Available=true,slow;
        internal bool IsConnected=>Available;
        internal int resets,actions;
        internal bool Write(Packet p){
            if(p.Kind==ActionKind.Reset){resets++;return Available;}
            if(p.Kind is ActionKind.Key or ActionKind.Button or ActionKind.Vertical or ActionKind.Horizontal)actions++;
            return Available&&!slow;
        }
    }
    readonly record struct Packet(ActionKind Kind,int A,int B,long Target,uint Owner,long Time);
    FakeLink? pointerWriter,adminLink;
    Point? requestedPoint;
    ulong routeToken=1;
    (double x,double y)? initialLanding;
    readonly HashSet<int> buttons=new();
    readonly FakeKeyboard keyboard=new();
    class FakeKeyboard{ public void Forget(){} }
    double remoteWheel;
    bool CheckDesktop(){if(secure){desktopReady=false;accepted=false;}return desktopReady;}
    IntPtr GetForegroundWindow()=>missing?IntPtr.Zero:target;
    IntPtr InputWindow(ActionKind k,bool d,Point? requested=null)=>GetForegroundWindow();
    uint GetWindowThreadProcessId(IntPtr w,out uint pid){pid=77;return 21;}
    bool HigherForeground(IntPtr w)=>true;
    long GetTickCount64()=>now;
    bool GetCursorPos(out Point result){result=new Point{X=actualX,Y=actualY};return true;}
    void Inject(NativeInput i){emitted++;}
    bool SendPosition(double x,double y)=>throw new Exception("unexpected ordinary injection");
    void Notice(string m){}
    void Report(string reason){}
    void RejectPointer(ulong token,IntPtr window,bool stationary,Point before,long started){returns++;accepted=false;}
    internal Input(){adminLink=pointerWriter=new FakeLink();}
    static int Main(){
        int failures=0;
        void Check(string tag,Action<Input> action,bool keep=true){
            var p=new Input();
            action(p);
            var ok=p.accepted==keep&&p.returns==(keep?0:1)&&p.emitted==0;
            Console.WriteLine($"{(ok?"PASS":"FAIL")} {tag} accepted={p.accepted} withdraw={p.returns} resets={p.pointerWriter!.resets}");
            if(!ok)failures++;
        }
        Check("foreground-null-on-admin-button-up",p=>{p.missing=true;p.PhysicalInput(ActionKind.Button,1,0,default);});
        Check("click-acknowledgement-late",p=>{p.pointerWriter!.slow=true;p.PhysicalInput(ActionKind.Button,1,1,default);});
        Check("checked-move-during-foreground-change",p=>{p.pointerWriter!.LastReceipt=Receipt.Skipped;p.ReceiveMotion(190,200);});
        Check("mid-screen-no-foreground-during-move",p=>{p.missing=true;p.ReceiveMotion(190,200);});
        Check("one-delayed-pointer-observation",p=>{p.ReceiveMotion(250,200);});
        Check("recognised-button-and-point",p=>{p.PhysicalInput(ActionKind.Button,1,1,default);p.ReceiveMotion(190,200);});
        Check("failed-first-landing",p=>{p.accepted=false;p.VerifiedMove(1,220,200,true);},false);
        Check("helper-really-gone",p=>{p.adminLink=null;p.ReceiveMotion(190,200);},false);
        Check("release-unpaired-click-without-redirection",p=>{
            p.pointerWriter!.LastReceipt=Receipt.Refused;
            p.PhysicalInput(ActionKind.Button,1,1,default);
            if(p.pointerWriter.actions!=1||p.pointerWriter.resets!=1)throw new Exception("refused button");
        });
        Check("delayed-button-does-not-repeat",p=>{
            p.pointerWriter!.slow=true;
            p.PhysicalInput(ActionKind.Button,1,1,default);
            p.pointerWriter.slow=false;
            p.ReceiveMotion(190,200);
            if(p.pointerWriter.actions!=1||p.pointerWriter.resets!=1)throw new Exception("late button");
        });
        Check("mismatch-blocks-fresh-button-until-pointer-lands",p=>{
            p.ReceiveMotion(250,200);p.PhysicalInput(ActionKind.Button,1,1,default);
            if(p.pointerWriter!.actions!=0||p.pointerWriter.resets!=1)throw new Exception("unsafe button");
            p.actualX=250;p.PhysicalInput(ActionKind.Button,1,1,default);
            if(p.pointerWriter.actions!=1)throw new Exception("fresh button after position recovery");
        });
        Check("genuine-writer-exit",p=>{p.pointerWriter!.Available=false;p.ReceiveMotion(190,200);},false);
        Check("sustained-rejection",p=>{
            for(int i=0;i<6&&p.accepted;i++){p.ReceiveMotion(280,340);p.now+=62;}
        },false);
        Check("transient-recovery-resets-streak",p=>{
            for(int i=0;i<5;i++){
                p.ReceiveMotion(290,200);p.now+=55;
                p.actualX=290;p.ReceiveMotion(290,200);p.actualX=190;
                p.now+=130;
            }
        });
        var secure=new Input{secure=true,missing=true};
        secure.ReceiveMotion(190,200);
        if(secure.accepted||secure.pointerWriter!.actions!=0||secure.returns!=0)
            throw new Exception("desktop boundary");
        for(int i=0;i<1000;i++){
            var p=new Input();p.missing=true;p.buttons.Add(1);
            p.PhysicalInput(ActionKind.Button,1,0,default);
            p.missing=false;
            p.ReceiveMotion(190,200);
            p.PhysicalInput(ActionKind.Button,1,1,default);
            p.PhysicalInput(ActionKind.Button,1,0,default);
            if(p.returns!=0||p.pointerWriter!.actions!=2||p.pointerWriter.resets!=1||p.buttons.Count!=0)throw new Exception("repeated foreground gaps");
        }
        Console.WriteLine("PASS 1000 normal-to-admin activation gaps and fresh clicks");
        return failures;
    }
}
