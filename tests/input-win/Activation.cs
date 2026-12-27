#if !LOGIN_FIXTURE
// Replace the operating system and pipe only. Test code never opens a
// desktop, injects input, contacts the network, or launches a helper.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        SessionFixture.Verify();
        return failures;
    }
}

// No WPF message pump. Only the real input loop's synchronous work is allowed
// to arm the first edge. The Windows session and receiver are virtual.
sealed partial class SessionFixture {
    enum SessionSwitchReason { SessionLock,SessionUnlock,Other }
    record SessionSwitchEventArgs(SessionSwitchReason Reason);
    sealed class Loop { internal void Run(Action f)=>f(); }
    sealed class Timer {
        internal bool Active;
        internal void Start()=>Active=true;
        internal void Stop()=>Active=false;
    }
    sealed class Core {
        internal bool locked,ready=true,allowed=true;
        internal JsonObject Send(object msg){
            var e=JsonSerializer.SerializeToNode(msg)!.AsObject();
            switch(e.S("op")){
                case "windows_session":locked=e.B("locked");ready=false;break;
                case "receiver_ready":ready=e.B("enabled")&&!locked;break;
                case "state":return new JsonObject {
                    ["session_locked"]=locked,["can_receive"]=ready&&allowed,
                    ["layout"]=new JsonObject{["epoch"]="after",["mouse"]=true}
                };
                default:throw new Exception("unexpected session operation");
            }
            return new();
        }
    }
    readonly Core engine=new();
    readonly Loop loop=new();
    readonly Timer retryDesktop=new(),sessionAudit=new();
    bool closing=false,ordinary=true,accepted=true,enabled,mouseSharing,receiving=true,hooks=true;
    string receiveEpoch="before";
    bool OnUserDesktop()=>ordinary;
    void ReleaseAll(){}
    void StopHooks(){accepted=false;hooks=false;}
    void InstallHooks(){if(!ordinary||SessionBlocked)throw new Exception("blocked desktop hook");hooks=true;}
    void OnUI(Action unused){}
    void RestoreAdmin()=>throw new Exception("waited on UI");
    void Switch(SessionSwitchReason reason)=>SessionChanged(null,new(reason));
    internal static void Verify(){
        foreach(bool desktopFirst in new[]{true,false})
        foreach(bool allowed in new[]{true,false})
        foreach(bool relock in new[]{true,false}){
            var p=new SessionFixture();
            int stale=p.SessionRevision;
            p.engine.allowed=allowed;
            p.Switch(SessionSwitchReason.Other);
            if(p.SessionBlocked)throw new Exception("unrelated event");
            p.Switch(SessionSwitchReason.SessionLock);
            p.Switch(SessionSwitchReason.SessionLock);
            if(p.CheckDesktop()||!p.engine.locked||p.hooks||p.accepted||p.receiving||p.engine.ready)
                throw new Exception("late desktop change retained the previous pointer");
            p.ordinary=desktopFirst;
            p.Switch(SessionSwitchReason.SessionUnlock);
            if(!desktopFirst){
                if(!p.SessionBlocked||p.engine.ready||!p.retryDesktop.Active)throw new Exception("early unlock");
                if(relock)p.Switch(SessionSwitchReason.SessionLock);
                p.ordinary=true;
                if(relock){
                    if(p.CheckDesktop()||p.retryDesktop.Active)throw new Exception("stale unlock won");
                    p.Switch(SessionSwitchReason.SessionUnlock);
                }else p.CheckDesktop();
            }
            if(p.SessionBlocked||p.session.Current(stale)||!p.engine.ready||p.retryDesktop.Active||
                p.hooks!=allowed||p.receiving!=allowed||p.receiveEpoch!="after"||p.accepted)
                throw new Exception("first edge before WPF or stale snapshot");
        }
        Console.WriteLine("PASS locked session, both unlock orders, relock, disabled control and first edge before WPF");
        if(LocalSessionStatus.Decode(1,4,4,0,0)!=true||LocalSessionStatus.Decode(1,4,4,0,1)!=false
          ||LocalSessionStatus.Decode(1,4,4,0,-1)!=null||LocalSessionStatus.Decode(1,4,3,0,1)!=null
          ||LocalSessionStatus.Decode(1,4,4,4,1)!=null||LocalSessionStatus.Decode(2,4,4,0,1)!=null
          ||LocalSessionStatus.Decode(1,0,0,0,1)!=null)throw new Exception("session status scope");
        var q=new SessionFixture{ordinary=false,desktopReady=false};
        q.engine.ready=false;
        if(!q.NeedsSessionCheck())throw new Exception("no initial status check");
        q.queryingSession=true;
        if(q.NeedsSessionCheck())throw new Exception("overlapping status checks");
        q.queryingSession=false;
        q.ObservedSession(q.sessionBoundary,null);
        if(q.SessionBlocked||q.engine.ready)throw new Exception("unknown session became ready");
        q.ObservedSession(q.sessionBoundary,false);
        if(q.SessionBlocked||q.engine.ready)throw new Exception("system desktop mistaken for desktop login");
        q.ObservedSession(q.sessionBoundary,true);
        if(!q.SessionBlocked||!q.engine.locked||q.hooks||!q.sessionAudit.Active)
            throw new Exception("desktop launched while already locked");
        int first=q.sessionBoundary;
        if(q.NeedsSessionCheck())throw new Exception("redundant queries on lock screen");
        q.ObservedSession(first,false);
        if(!q.SessionBlocked)throw new Exception("non-user desktop became ready");
        q.Switch(SessionSwitchReason.SessionLock);
        q.ordinary=true;
        if(!q.NeedsSessionCheck())throw new Exception("missed desktop change was never rechecked");
        q.ObservedSession(first,false);
        q.ObservedSession(q.sessionBoundary,null);
        if(!q.SessionBlocked||q.engine.ready)throw new Exception("stale or missing status unlocked");
        q.ObservedSession(q.sessionBoundary,false);
        if(q.SessionBlocked||q.engine.locked||!q.engine.ready||q.sessionAudit.Active||!q.receiving)
            throw new Exception("missed session unlock did not recover");
        if(q.NeedsSessionCheck())throw new Exception("polling continued during normal input");
        q.ordinary=false;
        q.ObservedSession(first,true);
        if(q.SessionBlocked)throw new Exception("stale lock changed state");
        Console.WriteLine("PASS read-only session status, already locked at startup, missing unlock, stale result, UAC isolation");
    }
}
#endif
#if LOGIN_FIXTURE
// Replace the operating system and the elevated helper only. The production
// LoginProxy, SharedKeyboard and KeyMap are compiled unchanged; the helper is
// an in-process named-pipe server on a private pipe name. Nothing here opens a
// desktop, injects input, touches the real ScreenWeave.LoginInput pipe, or
// starts a service.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace ScreenWeave;

// Scriptable stand-in for ScreenWeave.Login.exe --host --agent. It answers the
// production line protocol; each request line is logged before it is answered.
sealed class FakeHelper : IDisposable {
    internal readonly string Name;
    readonly Thread thread;
    readonly object sync=new();
    readonly List<string> lines=new();
    volatile bool stopping;
    NamedPipeServerStream? active;
    internal volatile Func<JsonObject,string>? Answer;
    internal volatile Action<Stream,JsonObject>? Raw;
    internal int Connections;
    internal FakeHelper(string? name=null){
        Name=name??"ScreenWeave.LoginTest."+Guid.NewGuid().ToString("N");
        thread=new Thread(Loop){IsBackground=true,Name="Login helper fixture"};
        thread.Start();
    }
    internal string[] Lines(){lock(sync)return lines.ToArray();}
    internal int Count(){lock(sync)return lines.Count;}
    internal JsonObject Last(){
        lock(sync)return JsonNode.Parse(lines[lines.Count-1])!.AsObject();
    }
    void Loop(){
        while(!stopping){
            NamedPipeServerStream? server=null;
            try{
                server=new NamedPipeServerStream(Name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.None);
                active=server;
                server.WaitForConnection();
                Interlocked.Increment(ref Connections);
                using var reader=new StreamReader(server,new UTF8Encoding(false),false,4096,true);
                while(!stopping){
                    string? line=reader.ReadLine();
                    if(line==null)break;
                    JsonObject req;
                    try{req=JsonNode.Parse(line)!.AsObject();}catch{break;}
                    lock(sync)lines.Add(line);
                    var raw=Raw;
                    if(raw!=null){raw(server,req);continue;}
                    string reply=Answer?.Invoke(req)??"{\"ok\":true}\n";
                    if(reply=="!close")break;
                    byte[] bytes=Encoding.UTF8.GetBytes(reply);
                    server.Write(bytes,0,bytes.Length);
                    server.Flush();
                }
            }catch(Exception){
                if(!stopping)Thread.Sleep(5);
            }finally{
                try{server?.Dispose();}catch{}
                if(ReferenceEquals(active,server))active=null;
            }
        }
    }
    public void Dispose(){
        stopping=true;
        try{active?.Dispose();}catch{}
        if(thread.IsAlive)thread.Join(800);
    }
}

sealed partial class Input {
    // ---- Stand-ins for the real desktop process ---------------------------
    sealed class DirectLoop{internal void Run(Action work)=>work();}
    sealed class SessionFlag{internal bool Locked;}
    sealed class FakeCore{
        internal readonly List<JsonObject> Sent=new();
        internal bool ConfirmOk=true;
        internal JsonObject Send(object message){
            var node=JsonSerializer.SerializeToNode(message)!.AsObject();
            lock(Sent)Sent.Add(node);
            bool ok=!(node.S("op")=="native_confirm")||ConfirmOk;
            return new JsonObject{{"ok",ok}};
        }
    }
    readonly DirectLoop loop=new();
    readonly FakeCore engine=new();
    readonly SessionFlag session=new();
    readonly LoginProxy loginProxy;
    bool closing=false,desktopReady=false,accepted=false,receiving=false,captured=false,mouseSharing=false,loginAccepted=false,loginReadyReported=false;
    ulong loginToken;
    int desktopChecks,normalEnters,normalMoves,normalInputs,normalCaptures,releaseAlls;
    internal Input(string pipeName){loginProxy=new LoginProxy(pipeName);}
    // The ordinary route is observed, never executed.
    bool CheckDesktop(){desktopChecks++;return desktopReady;}
    void Enter(JsonObject e,long queued)=>normalEnters++;
    void ReleaseAll()=>releaseAlls++;
    void MoveCursor(double x,double y)=>normalMoves++;
    void ReceiveMotion(double x,double y)=>normalMoves++;
    void ApplyInput(JsonObject e)=>normalInputs++;
    void SetCapture(bool begin)=>normalCaptures++;

    static JsonObject J(string json)=>JsonNode.Parse(json)!.AsObject();
    static string Op(JsonObject o)=>o["op"]!.GetValue<string>();
    static bool Reconnect(LoginProxy proxy){
        for(int i=0;i<160;i++){if(proxy.EnsureConnected())return true;Thread.Sleep(15);}
        return false;
    }
    static (int vk,bool down) KeyLine(string line){
        var o=JsonNode.Parse(line)!.AsObject();
        return (o["vk"]!.GetValue<int>(),o["down"]!.GetValue<bool>());
    }
    static bool Seq(string[] lines,int from,params (int vk,bool down)[] wanted){
        if(lines.Length-from!=wanted.Length)return false;
        for(int i=0;i<wanted.Length;i++){
            var got=KeyLine(lines[from+i]);
            if(got!=wanted[i])return false;
        }
        return true;
    }
    static int Near(double a,double b)=>Math.Abs(a-b)<1e-9?1:0;

    static int Main(){
        int failures=0;
        void Check(string tag,bool ok){Console.WriteLine((ok?"PASS":"FAIL")+" "+tag);if(!ok)failures++;}
        Check("wheel accumulator matches RemoteScroll detents",LoginProxy.SelfTest());
        Check("shared keyboard translation table",SharedKeyboard.SelfTest());

        // ---- Missing helper: bounded failure, never throws ----------------
        var missing=new LoginProxy("ScreenWeave.LoginTest.missing."+Guid.NewGuid().ToString("N"));
        var watch=Stopwatch.StartNew();
        bool missingConnected=missing.EnsureConnected();
        long missingMs=watch.ElapsedMilliseconds;
        Check("missing-helper connect fails quickly",!missingConnected&&!missing.Connected&&missingMs<500);
        Check("missing-helper commands return false without throwing",
            !missing.Move(1,2)&&!missing.Button(1,true)&&!missing.Key(4,true,false,"macOS")
            &&!missing.Alive()&&!missing.Release()&&!missing.PointerChord()&&!missing.Enter(1,2,3)&&!missing.Connected);

        using var helper=new FakeHelper();
        var wire=new LoginProxy(helper.Name);
        Check("proxy connects to helper",wire.EnsureConnected()&&wire.Connected);
        Check("proxy connect is idempotent",wire.EnsureConnected()&&helper.Count()==0);

        // ---- Wire format ---------------------------------------------------
        bool enterOk=wire.Enter(123,12.5,34.25);
        var last=helper.Last();
        Check("enter reply true",enterOk);
        Check("enter request fields",Op(last)=="enter"&&last["token"]!.GetValue<ulong>()==123
            &&Near(last["x"]!.GetValue<double>(),12.5)==1&&Near(last["y"]!.GetValue<double>(),34.25)==1);
        int linesBefore=helper.Count();
        Check("enter rejects non-finite coordinates locally",!wire.Enter(124,double.NaN,0)&&helper.Count()==linesBefore&&wire.Connected);

        Check("move reply true",wire.Move(-4.5,900.25));
        last=helper.Last();
        Check("move request fields",Op(last)=="move"&&Near(last["x"]!.GetValue<double>(),-4.5)==1&&Near(last["y"]!.GetValue<double>(),900.25)==1);
        linesBefore=helper.Count();
        Check("move rejects non-finite coordinates locally",!wire.Move(0,double.PositiveInfinity)&&helper.Count()==linesBefore&&wire.Connected);

        Check("key down reply true",wire.Key(4,true,false,"macOS"));
        last=helper.Last();
        Check("key down translates HID to VK",Op(last)=="key"&&last["vk"]!.GetValue<int>()==65&&last["down"]!.GetValue<bool>());
        Check("key up reply true",wire.Key(4,false,false,"macOS"));
        last=helper.Last();
        Check("key up wire",Op(last)=="key"&&last["vk"]!.GetValue<int>()==65&&!last["down"]!.GetValue<bool>());

        Check("button down reply true and tracked",wire.Button(1,true)&&wire.Held);
        last=helper.Last();
        Check("button down wire",Op(last)=="button"&&last["code"]!.GetValue<int>()==1&&last["down"]!.GetValue<bool>());
        Check("button up reply true and untracked",wire.Button(1,false)&&!wire.Held);
        last=helper.Last();
        Check("button up wire",Op(last)=="button"&&last["code"]!.GetValue<int>()==1&&!last["down"]!.GetValue<bool>());

        Check("alive reply true",wire.Alive()&&Op(helper.Last())=="alive");

        // ---- Fractional wheel accumulation -> whole 120-unit detents -------
        linesBefore=helper.Count();
        bool partial=true;
        for(int i=0;i<11;i++)partial&=wire.Scroll(0,1.0/12);
        bool quiet=helper.Count()==linesBefore;
        bool twelfth=wire.Scroll(0,1.0/12);
        last=helper.Last();
        Check("vertical scroll accumulates fractionally",partial&&quiet&&twelfth&&helper.Count()==linesBefore+1
            &&Op(last)=="wheel"&&last["n"]!.GetValue<int>()==120&&!last["horizontal"]!.GetValue<bool>());
        linesBefore=helper.Count();
        Check("horizontal partial scroll is quiet",wire.Scroll(0.5,0)&&helper.Count()==linesBefore);
        Check("horizontal whole detent sent",wire.Scroll(0.5,0)&&helper.Count()==linesBefore+1);
        last=helper.Last();
        Check("horizontal wheel wire",Op(last)=="wheel"&&last["n"]!.GetValue<int>()==120&&last["horizontal"]!.GetValue<bool>());
        linesBefore=helper.Count();
        Check("multiple detents in one wheel request",wire.Scroll(0,-3.0)&&helper.Count()==linesBefore+1&&helper.Last()["n"]!.GetValue<int>()==-360);
        linesBefore=helper.Count();
        Check("zero and non-finite scroll are quiet",wire.Scroll(0,0)&&wire.Scroll(double.NaN,double.PositiveInfinity)&&helper.Count()==linesBefore);

        // ---- Left Command adaptation through the proxy's SharedKeyboard ----
        linesBefore=helper.Count();
        Check("left command with adapt waits",wire.Key(227,true,true,"macOS")&&helper.Count()==linesBefore&&wire.Held);
        Check("pointer chord resolves pending command",wire.PointerChord()&&helper.Count()==linesBefore+1);
        Check("typing with adapted command",wire.Key(6,true,true,"macOS")&&wire.Key(6,false,false,"macOS")&&wire.Key(227,false,false,"macOS"));
        string[] lines=helper.Lines();
        Check("adapted chord wire sequence",Seq(lines,linesBefore,(162,true),(67,true),(67,false),(162,false)));
        Check("adapted route fully released",!wire.Held);
        linesBefore=helper.Count();
        Check("adapt is ignored unless os is macOS",wire.Key(227,true,true,"Windows")&&helper.Count()==linesBefore+1&&KeyLine(helper.Lines()[linesBefore])==(91,true));
        Check("unadapted command releases Win key",wire.Key(227,false,false,"Windows")&&helper.Count()==linesBefore+2
            &&KeyLine(helper.Lines()[helper.Count()-1])==(91,false));

        // ---- Release -------------------------------------------------------
        Check("key held before release",wire.Key(65,true,false,"macOS")&&wire.Held);
        linesBefore=helper.Count();
        Check("release reaches helper and clears local state",wire.Release()&&!wire.Held&&helper.Count()==linesBefore+1&&Op(helper.Last())=="release");
        Check("release keeps the connection",wire.Connected);

        // ---- Helper verdicts vs transport failures -------------------------
        helper.Answer=req=>Op(req)=="move"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        Check("refused move keeps connection",!wire.Move(1,2)&&wire.Connected);
        helper.Answer=req=>Op(req)=="enter"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        Check("refused enter keeps connection",!wire.Enter(9,1,2)&&wire.Connected);
        helper.Answer=null;
        Check("connection still usable after refusals",wire.Enter(10,3,4)&&wire.Move(1,2)&&wire.Connected);

        helper.Answer=req=>Op(req)=="key"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        Check("refused key drops connection and held state",wire.Key(4,true,false,"macOS")==false&&!wire.Connected&&!wire.Held);
        helper.Answer=null;
        Check("reconnects after refused key",Reconnect(wire)&&wire.Connected&&!wire.Held&&wire.Key(4,true,false,"macOS"));
        Check("release after reconnect",wire.Release());

        helper.Answer=req=>"not-json\n";
        Check("malformed reply drops connection",!wire.Alive()&&!wire.Connected);
        helper.Answer=null;
        Check("reconnects after malformed reply",Reconnect(wire));

        helper.Answer=req=>"{\"ok\":1}\n";
        Check("non-boolean ok drops connection",!wire.Alive()&&!wire.Connected);
        helper.Answer=null;
        Check("reconnects after non-boolean ok",Reconnect(wire));

        helper.Raw=(stream,req)=>{
            byte[] a=Encoding.UTF8.GetBytes("{\"ok\":");
            byte[] b=Encoding.UTF8.GetBytes("true}\n");
            stream.Write(a,0,a.Length);stream.Flush();
            Thread.Sleep(25);
            stream.Write(b,0,b.Length);stream.Flush();
        };
        Check("fragmented reply is reassembled",wire.Alive()&&wire.Connected);
        helper.Raw=null;

        helper.Raw=(stream,req)=>{};
        watch.Restart();
        bool silentAlive=wire.Alive();
        long silentMs=watch.ElapsedMilliseconds;
        Check("unanswered request times out and drops",!silentAlive&&!wire.Connected&&silentMs>=250&&silentMs<1500);
        helper.Raw=null;
        Check("reconnects after unanswered request",Reconnect(wire));

        helper.Answer=req=>{Thread.Sleep(650);return "{\"ok\":true}\n";};
        watch.Restart();
        bool slowMove=wire.Move(5,6);
        long slowMs=watch.ElapsedMilliseconds;
        Check("slow helper is bounded by response timeout",!slowMove&&!wire.Connected&&slowMs>=250&&slowMs<650);
        helper.Answer=null;
        Thread.Sleep(450);
        Check("reconnects after slow helper",Reconnect(wire)&&wire.Alive());

        Check("button held before helper crash",wire.Button(1,true)&&wire.Held);
        helper.Raw=(stream,req)=>{stream.Dispose();};
        Check("helper crash drops connection and forgets held state",!wire.Alive()&&!wire.Connected&&!wire.Held);
        helper.Raw=null;
        Thread.Sleep(60);
        Check("reconnects after helper crash",Reconnect(wire)&&!wire.Held&&wire.Move(7,8));
        wire.Close();
        Check("close drops the connection",!wire.Connected);

        // ---- Input.Native login routing against a fake core and helper -----
        using var helper2=new FakeHelper();
        var p=new Input(helper2.Name){desktopReady=false};
        p.session.Locked=true;
        long now=Environment.TickCount64;
        int beforeLines=helper2.Count();
        p.Native(J("{\"kind\":\"native_enter\",\"token\":5,\"x\":1,\"y\":2}"),now);
        p.Native(J("{\"kind\":\"motion\",\"x\":3,\"y\":4,\"login\":false}"),now);
        p.Native(J("{\"kind\":\"input\",\"action\":\"key\",\"code\":4,\"down\":true,\"login\":false}"),now);
        p.Native(J("{\"kind\":\"capture\",\"enabled\":true,\"login\":true}"),now);
        Check("locked desktop ignores ordinary native events",helper2.Count()==beforeLines&&p.normalEnters==0&&p.normalMoves==0
            &&p.normalInputs==0&&p.normalCaptures==0&&p.engine.Sent.Count==0&&!p.loginAccepted&&!p.loginProxy.Connected);

        p.Native(J("{\"kind\":\"native_enter\",\"token\":77,\"epoch\":\"e\",\"login\":true,\"pointer\":true,\"x\":120.5,\"y\":240.25}"),now);
        var req=helper2.Last();
        Check("login enter reaches helper with token and coordinates",Op(req)=="enter"&&req["token"]!.GetValue<ulong>()==77
            &&Near(req["x"]!.GetValue<double>(),120.5)==1&&Near(req["y"]!.GetValue<double>(),240.25)==1);
        Check("login enter confirms accepted token",p.loginAccepted&&p.loginToken==77
            &&p.engine.Sent.Any(o=>Op(o)=="native_confirm"&&o["token"]!.GetValue<ulong>()==77));
        Check("login connection reported ready once",p.engine.Sent.Count(o=>Op(o)=="windows_login_ready"&&o["enabled"]!.GetValue<bool>())==1&&p.loginReadyReported);
        Check("login path leaves local injection untouched",!p.accepted&&!p.captured&&p.desktopChecks==0&&p.normalEnters==0&&p.normalMoves==0
            &&p.normalInputs==0&&p.normalCaptures==0&&p.releaseAlls==0);

        p.Native(J("{\"kind\":\"motion\",\"x\":131.5,\"y\":250.75,\"login\":true}"),now);
        req=helper2.Last();
        Check("login motion forwarded",Op(req)=="move"&&Near(req["x"]!.GetValue<double>(),131.5)==1&&Near(req["y"]!.GetValue<double>(),250.75)==1);
        beforeLines=helper2.Count();
        p.Native(J("{\"kind\":\"motion\",\"x\":9,\"y\":9,\"login\":false}"),now);
        Check("unflagged motion never reaches helper",helper2.Count()==beforeLines&&p.normalMoves==0);

        p.Native(J("{\"kind\":\"input\",\"action\":\"key\",\"code\":4,\"down\":true,\"adapt\":false,\"os\":\"macOS\",\"login\":true}"),now);
        req=helper2.Last();
        Check("login key down forwarded",Op(req)=="key"&&req["vk"]!.GetValue<int>()==65&&req["down"]!.GetValue<bool>());
        p.Native(J("{\"kind\":\"input\",\"action\":\"key\",\"code\":4,\"down\":false,\"adapt\":false,\"os\":\"macOS\",\"login\":true}"),now);
        req=helper2.Last();
        Check("login key up forwarded",Op(req)=="key"&&req["vk"]!.GetValue<int>()==65&&!req["down"]!.GetValue<bool>());
        p.Native(J("{\"kind\":\"input\",\"action\":\"button\",\"code\":1,\"down\":true,\"login\":true}"),now);
        req=helper2.Last();
        Check("login button down forwarded",Op(req)=="button"&&req["code"]!.GetValue<int>()==1&&req["down"]!.GetValue<bool>());
        p.Native(J("{\"kind\":\"input\",\"action\":\"button\",\"code\":1,\"down\":false,\"login\":true}"),now);
        req=helper2.Last();
        Check("login button up forwarded",Op(req)=="button"&&req["code"]!.GetValue<int>()==1&&!req["down"]!.GetValue<bool>());
        p.Native(J("{\"kind\":\"input\",\"action\":\"scroll\",\"dx\":0,\"dy\":1.0,\"login\":true}"),now);
        req=helper2.Last();
        Check("login scroll forwarded as whole wheel steps",Op(req)=="wheel"&&req["n"]!.GetValue<int>()==120&&!req["horizontal"]!.GetValue<bool>());
        Check("login input never touched local injection state",p.normalInputs==0&&p.releaseAlls==0&&!p.accepted&&!p.captured&&p.desktopChecks==0);

        beforeLines=helper2.Count();
        p.Native(J("{\"kind\":\"native_poll\",\"token\":77}"),now);
        req=helper2.Last();
        Check("login poll without flag keeps route alive",Op(req)=="alive"&&helper2.Count()==beforeLines+1
            &&p.engine.Sent.Count(o=>Op(o)=="native_alive"&&o["token"]!.GetValue<ulong>()==77)==1);
        int sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"native_poll\",\"token\":78}"),now);
        p.Native(J("{\"kind\":\"native_poll\",\"token\":78,\"login\":true}"),now);
        Check("foreign poll tokens are ignored",p.engine.Sent.Count==sentBefore&&helper2.Count()==beforeLines+1);

        beforeLines=helper2.Count();
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"release\"}"),now);
        Check("login release without flag reaches helper",helper2.Count()==beforeLines+1&&Op(helper2.Last())=="release"
            &&!p.loginAccepted&&p.loginToken==0&&p.loginProxy.Connected);
        Check("login release keeps ready and spares normal route",p.engine.Sent.Skip(sentBefore).All(o=>Op(o)!="native_reject")
            &&p.releaseAlls==0&&p.accepted==false&&p.loginReadyReported&&p.normalMoves==0&&p.normalEnters==0);
        beforeLines=helper2.Count();
        p.Native(J("{\"kind\":\"motion\",\"x\":1,\"y\":2,\"login\":true}"),now);
        p.Native(J("{\"kind\":\"input\",\"action\":\"key\",\"code\":4,\"down\":true,\"login\":true}"),now);
        Check("events after release are ignored",helper2.Count()==beforeLines&&p.engine.Sent.Skip(sentBefore).All(o=>Op(o)!="native_reject"));
        beforeLines=helper2.Count();
        p.Native(J("{\"kind\":\"release\"}"),now);
        Check("connected locked release still clears helper",helper2.Count()==beforeLines+1&&Op(helper2.Last())=="release"&&p.loginProxy.Connected);

        helper2.Answer=r=>Op(r)=="enter"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"native_enter\",\"token\":88,\"login\":true,\"x\":10,\"y\":20}"),now);
        var tail=p.engine.Sent.Skip(sentBefore).ToArray();
        Check("refused login enter rejects only its token",tail.Length==1&&Op(tail[0])=="native_reject"&&tail[0]["token"]!.GetValue<ulong>()==88
            &&!p.loginAccepted&&p.loginProxy.Connected&&p.loginReadyReported);
        helper2.Answer=null;

        beforeLines=helper2.Count();
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"native_enter\",\"login\":true,\"x\":10,\"y\":20}"),now);
        Check("login enter without token is ignored",p.engine.Sent.Count==sentBefore&&helper2.Count()==beforeLines);
        p.Native(J("{\"kind\":\"native_enter\",\"token\":89,\"login\":true}"),now);
        tail=p.engine.Sent.Skip(sentBefore).ToArray();
        Check("login enter without coordinates rejects token",tail.Length==1&&Op(tail[0])=="native_reject"&&tail[0]["token"]!.GetValue<ulong>()==89
            &&helper2.Count()==beforeLines&&!p.loginAccepted&&p.loginProxy.Connected);

        helper2.Answer=r=>Op(r)=="enter"?"!close":"{\"ok\":true}\n";
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"native_enter\",\"token\":90,\"login\":true,\"x\":10,\"y\":20}"),now);
        tail=p.engine.Sent.Skip(sentBefore).ToArray();
        Check("helper closing on enter rejects then withdraws ready",tail.Length==2&&Op(tail[0])=="native_reject"&&tail[0]["token"]!.GetValue<ulong>()==90
            &&Op(tail[1])=="windows_login_ready"&&!tail[1]["enabled"]!.GetValue<bool>()&&!p.loginAccepted&&!p.loginProxy.Connected&&!p.loginReadyReported);
        helper2.Answer=null;
        Check("fixture reconnects after closed enter",Reconnect(p.loginProxy));

        p.Native(J("{\"kind\":\"native_enter\",\"token\":91,\"login\":true,\"x\":50,\"y\":60}"),now);
        Check("login route re-established and ready again",p.loginAccepted&&p.loginToken==91&&p.loginReadyReported&&p.loginProxy.Connected);

        helper2.Answer=r=>Op(r)=="key"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"input\",\"action\":\"key\",\"code\":4,\"down\":true,\"login\":true}"),now);
        tail=p.engine.Sent.Skip(sentBefore).ToArray();
        Check("refused login key rejects and withdraws ready",tail.Length==2&&Op(tail[0])=="native_reject"&&tail[0]["token"]!.GetValue<ulong>()==91
            &&Op(tail[1])=="windows_login_ready"&&!tail[1]["enabled"]!.GetValue<bool>()&&!p.loginAccepted&&p.loginToken==0&&!p.loginProxy.Connected);
        helper2.Answer=null;
        Check("reconnects after refused login key",Reconnect(p.loginProxy));

        p.Native(J("{\"kind\":\"native_enter\",\"token\":92,\"login\":true,\"x\":50,\"y\":60}"),now);
        Check("route accepted before refused move",p.loginAccepted&&p.loginToken==92&&p.loginReadyReported);
        helper2.Answer=r=>Op(r)=="move"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"motion\",\"x\":70,\"y\":80,\"login\":true}"),now);
        tail=p.engine.Sent.Skip(sentBefore).ToArray();
        Check("refused login move rejects but keeps connection",!p.loginAccepted&&p.loginToken==0&&tail.Length==1
            &&Op(tail[0])=="native_reject"&&tail[0]["token"]!.GetValue<ulong>()==92&&p.loginProxy.Connected&&p.loginReadyReported);
        helper2.Answer=null;

        p.Native(J("{\"kind\":\"native_enter\",\"token\":93,\"login\":true,\"x\":50,\"y\":60}"),now);
        Check("route accepted before failed liveness",p.loginAccepted&&p.loginToken==93&&p.loginProxy.Connected);
        helper2.Answer=r=>Op(r)=="alive"?"{\"ok\":false}\n":"{\"ok\":true}\n";
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"native_poll\",\"token\":93}"),now);
        tail=p.engine.Sent.Skip(sentBefore).ToArray();
        Check("failed login liveness rejects then withdraws ready",tail.Length==2&&Op(tail[0])=="native_reject"&&tail[0]["token"]!.GetValue<ulong>()==93
            &&Op(tail[1])=="windows_login_ready"&&!tail[1]["enabled"]!.GetValue<bool>()&&!p.loginAccepted&&!p.loginProxy.Connected&&!p.loginReadyReported);
        helper2.Answer=null;

        Check("helper held state cleared after failures",!p.loginProxy.Held&&Reconnect(p.loginProxy));
        p.engine.ConfirmOk=false;
        sentBefore=p.engine.Sent.Count;
        p.Native(J("{\"kind\":\"native_enter\",\"token\":94,\"login\":true,\"x\":50,\"y\":60}"),now);
        Check("rejected core confirm does not leave accepted login token",!p.loginAccepted&&p.loginToken==0
            &&p.engine.Sent.Skip(sentBefore).Any(o=>Op(o)=="native_confirm"&&o["token"]!.GetValue<ulong>()==94));
        p.engine.ConfirmOk=true;
        p.loginProxy.Close();

        // ---- Ordinary desktop path is unchanged ----------------------------
        int helperLines=helper2.Count();
        var n=new Input("ScreenWeave.LoginTest.unused."+Guid.NewGuid().ToString("N")){desktopReady=true};
        sentBefore=n.engine.Sent.Count;
        n.Native(J("{\"kind\":\"native_enter\",\"token\":5,\"epoch\":\"e\"}"),now);
        n.accepted=true;n.receiving=true;
        n.Native(J("{\"kind\":\"motion\",\"x\":5,\"y\":6}"),now);
        n.Native(J("{\"kind\":\"input\",\"action\":\"key\",\"code\":4,\"down\":true}"),now);
        n.Native(J("{\"kind\":\"capture\",\"enabled\":true}"),now);
        n.Native(J("{\"kind\":\"release\"}"),now);
        Check("ordinary native path still dispatches",n.normalEnters==1&&n.desktopChecks>=1&&n.normalMoves==1&&n.normalInputs==1
            &&n.normalCaptures==1&&n.releaseAlls==1&&!n.accepted&&n.engine.Sent.Count==sentBefore&&!n.loginProxy.Connected);
        Check("ordinary events never contact the login helper",helper2.Count()==helperLines&&!n.loginAccepted);

        Console.WriteLine(failures==0?"PASS login proxy protocol and desktop routing":"FAIL "+failures+" login checks");
        return failures;
    }
}
#endif
