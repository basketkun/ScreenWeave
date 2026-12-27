using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using Rect=System.Drawing.Rectangle;
using System.Windows.Threading;

namespace ScreenWeave;

sealed partial class Input : IDisposable {
    [StructLayout(LayoutKind.Sequential)]struct MouseHook{public Point p;public uint data,flags,time;public UIntPtr extra;}
    [StructLayout(LayoutKind.Sequential)]struct KeyboardHook{public uint vk,scan,flags,time;public UIntPtr extra;}
    delegate IntPtr Hook(int n,IntPtr msg,IntPtr data);
    [DllImport("user32",SetLastError=true)]static extern IntPtr SetWindowsHookExW(int kind,Hook proc,IntPtr module,uint thread);
    [DllImport("user32")]static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32")]static extern IntPtr CallNextHookEx(IntPtr h,int n,IntPtr w,IntPtr l);
    [DllImport("kernel32",CharSet=CharSet.Unicode)]static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32")]static extern short GetAsyncKeyState(int key);
    readonly InputLoop loop=new();
    readonly MouseHookHealth health=new();
    readonly LocalMouseButtons localButtons=new();
    readonly Hook mouseFn,keyboardFn;
    volatile bool closing;
    bool accepted;
    string receiveEpoch="";
    void OnUI(Action action)=>ui.BeginInvoke(action,DispatcherPriority.Input);
    void Notice(string text)=>OnUI(()=>Notify?.Invoke(text));
    IntPtr mouseTap,keyTap;
    readonly Engine engine;readonly ClipboardBridge board;readonly Dispatcher ui;
    bool enabled,receiving,mouseSharing;
    volatile bool captured;
    readonly DispatcherTimer monitor=new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(500)};
    Point? previousSample;
    IntPtr lastForeground;
    long lastClipped;
    int routeGeneration;
    Rect[] panels=Array.Empty<Rect>();
    [DllImport("user32")]static extern int GetMessageTime();
    [DllImport("user32")]static extern bool GetClipCursor(out ClipRect clip);
    static bool FreeDesktop(){
        if(!GetClipCursor(out var clip))return false;
        int left=GetSystemMetrics(76),top=GetSystemMetrics(77);
        return clip.left<=left&&clip.top<=top&&clip.right>=left+GetSystemMetrics(78)
            &&clip.bottom>=top+GetSystemMetrics(79);
    }
    readonly HashSet<int> buttons=new();
    readonly SharedKeyboard keyboard=new();
    Point anchor;double residualX;
    internal Action<string>? Notify;
    internal Action<bool>? CaptureChanged;
    public Input(Engine e,ClipboardBridge clip,Dispatcher d){engine=e;board=clip;ui=d;mouseFn=Mouse;keyboardFn=Keyboard;InitMouse();monitor.Tick+=(_,_)=>CheckActivity();}
    public void Update(JsonObject v,int revision) {
        var l=v.O("layout");
        bool mouse=!session.Blocked&&v.B("can_capture")&&l.B("mouse"),paste=board.HasPending;
        panels=v.A("displays").Select(d=>new Rect(d.I("x"),d.I("y"),d.I("w"),d.I("h"))).ToArray();
        if(mouse&&!Profiles.Watching){
            health.Reset(Environment.TickCount64);
            previousSample=null;
            monitor.Start();
        }
        if(!mouse){monitor.Stop();previousSample=null;lastForeground=IntPtr.Zero;}
        Profiles.Watch(mouse);
        loop.Run(()=>{
            if(session.Current(revision))ApplyRoutes(v,paste);
        });
    }
    // Called only on the input dispatcher. A locked snapshot cannot put
    // hooks back, even if an unrelated WPF callback was delayed.
    void ApplyRoutes(JsonObject v,bool paste){
        if(closing||session.Blocked||v.B("session_locked"))return;
        var layout=v.O("layout");
        bool receive=v.B("can_receive");
        string epoch=layout.S("epoch");
        if(accepted&&(!receive||receiveEpoch!=epoch)){accepted=false;ReleaseAll();}
        receiveEpoch=epoch;
        enabled=v.B("can_capture")&&(layout.B("mouse")||layout.B("keys"));
        mouseSharing=enabled&&layout.B("mouse");receiving=receive;
        if(!enabled&&!receiving&&!paste){StopHooks();return;}
        InstallHooks();
    }
    internal void Native(JsonObject e,long queued){
        if(closing)return;
        loop.Run(()=>{
            if(closing)return;
            string kind=e.S("kind");
            // A login-mode release can arrive without the flag (the core drops
            // its login session before resetting input), so also release when a
            // login route is accepted here or the helper is connected on a
            // locked session. The proxy stays open; only held input is reset.
            if(kind=="release"){
                bool login=e.B("login");
                if(login||loginAccepted||(loginProxy.Connected&&session.Locked)){
                    loginAccepted=false;loginToken=0;
                    loginProxy.Release();
                    SyncLoginReady();
                }
                if(login)return;
            }
            if(kind is "native_enter" or "native_poll" or "motion" or "input"){
                // native_poll has no login flag in the core's liveness probe;
                // an accepted login route recognizes it by its token.
                if(e.B("login")||kind=="native_poll"&&loginAccepted&&PollToken(e)==loginToken){LoginNative(e);return;}
            }
            if(!desktopReady)return;
            if((kind=="native_enter"||kind=="native_poll")&&!CheckDesktop())return;
            if(Environment.TickCount64-queued>450 && (kind=="input"||kind=="motion"&&!e.B("warp"))){
                accepted=false;ReleaseAll();
                engine.Send(new{op="receiver_ready",enabled=false,reason="stale"});
                engine.Send(new{op="receiver_ready",enabled=true});
                return;
            }
            switch(kind){
                case "native_enter":
                    Enter(e,queued);
                    break;
                case "native_poll":
                    if(accepted&&receiving&&!captured)
                        engine.Send(new{op="native_alive",token=e["token"]?.GetValue<ulong>()});
                    break;
                case "motion":
                    if(e.B("warp"))MoveCursor(e.D("x"),e.D("y"));
                    else if(accepted&&receiving)ReceiveMotion(e.D("x"),e.D("y"));
                    break;
                case "input":if(accepted)ApplyInput(e);break;
                case "capture":SetCapture(e.B("enabled")&&mouseSharing);break;
                case "release":accepted=false;ReleaseAll();break;
            }
        });
    }
    // Login-mode native events come from the core only while the session is
    // locked and windows_login_ready was accepted. They never touch the local
    // injection state (accepted/keyboard/buttons/captured): every action is
    // forwarded synchronously to the elevated helper over the named pipe on
    // this same serial loop, so ordering matches the ordinary route.
    static ulong PollToken(JsonObject e)=>e["token"] is JsonValue raw&&raw.TryGetValue<ulong>(out ulong token)?token:0;
    void LoginNative(JsonObject e){
        string kind=e.S("kind");
        if(kind=="release"){
            loginAccepted=false;loginToken=0;
            loginProxy.Release();
            SyncLoginReady();
            return;
        }
        switch(kind){
            case "native_enter":{
                loginAccepted=false;loginToken=0;
                if(e["token"] is not JsonValue raw||!raw.TryGetValue<ulong>(out ulong token))return;
                // Absolute input needs a landing point from the core.
                if(e["x"] is null||e["y"] is null){LoginReject(token);return;}
                double x=e.D("x"),y=e.D("y");
                if(!double.IsFinite(x)||!double.IsFinite(y)){LoginReject(token);return;}
                if(!loginProxy.EnsureConnected()||!loginProxy.Enter(token,x,y)){LoginReject(token);return;}
                // Confirm only a route the core still accepts; a late confirm
                // must not leave this side holding an accepted login token.
                var confirmed=engine.Send(new{op="native_confirm",token});
                loginAccepted=confirmed.B("ok");loginToken=loginAccepted?token:0;
                SyncLoginReady();
                break;
            }
            case "native_poll":{
                if(!loginAccepted)return;
                if(PollToken(e)!=loginToken)return;
                ulong token=loginToken;
                if(!loginProxy.Alive()){LoginReject(token);return;}
                engine.Send(new{op="native_alive",token});
                break;
            }
            case "motion":
                if(!loginAccepted)return;
                if(!loginProxy.Move(e.D("x"),e.D("y")))LoginReject(loginToken);
                break;
            case "input":
                if(!loginAccepted)return;
                LoginInput(e);
                break;
        }
    }
    void LoginInput(JsonObject e){
        string action=e.S("action");
        ulong token=loginToken;
        if(action=="scroll"||(action=="button"&&e.B("down"))){
            // Same chord rule as ApplyInput: a pending left Command resolves
            // against the helper's own held-key view before a click or wheel.
            if(!loginProxy.PointerChord()){LoginReject(token);return;}
            if(!loginAccepted||loginToken!=token)return;
        }
        bool ok=true;
        switch(action){
            case "key":ok=loginProxy.Key(e.I("code"),e.B("down"),e.B("adapt"),e.S("os"));break;
            case "button":ok=loginProxy.Button(e.I("code"),e.B("down"));break;
            case "scroll":ok=loginProxy.Scroll(e.D("dx"),e.D("dy"));break;
        }
        if(!ok)LoginReject(token);
    }
    // One failed login action withdraws the route with the token the core
    // issued. The reject is sent before any readiness change so the core can
    // still match it to the pending native entry.
    void LoginReject(ulong token){
        loginAccepted=false;loginToken=0;
        if(token!=0)engine.Send(new{op="native_reject",token});
        SyncLoginReady();
    }
    void InstallHooks(){
        if(keyTap==IntPtr.Zero)keyTap=SetWindowsHookExW(13,keyboardFn,GetModuleHandle(null),0);
        if(mouseSharing&&mouseTap==IntPtr.Zero)mouseTap=SetWindowsHookExW(14,mouseFn,GetModuleHandle(null),0);
        if(!mouseSharing&&mouseTap!=IntPtr.Zero){UnhookWindowsHookEx(mouseTap);mouseTap=IntPtr.Zero;localButtons.Clear();StopMouse();}
        if(keyTap==IntPtr.Zero||(mouseSharing&&mouseTap==IntPtr.Zero)){
            Notice("无法启用键鼠，请检查桌面会话");engine.Input(4);
        }
    }
    void RepairHooks(){
        int generation=Volatile.Read(ref routeGeneration),seen=health.RepairSequence;
        loop.Post(()=>{
            if(closing||!mouseSharing)return;
            if(generation!=routeGeneration||!health.StillMissing(seen,Environment.TickCount64)
               ||!FreeDesktop()||GetForegroundWindow()==IntPtr.Zero||(!captured&&PhysicalButtons()!=0)){
                // An attempt vetoed by a drag, clip or resumed callback was
                // never installed. Do not consume the next recovery opportunity.
                OnUI(()=>{if(!closing)health.Deferred(seen,Environment.TickCount64);});
                return;
            }
            engine.Send(new{op="repair_input"});
            StopHooks();
            InstallHooks();
            OnUI(()=>{if(!closing&&Profiles.Watching)Profiles.RenewRawInput();});
        });
    }
    // The raw sink and low-level hook can both be lost after a desktop switch.
    // A stationary pointer, a paused session or a healthy callback does nothing.
    void CheckActivity(){
        if(!Profiles.Watching||!GetCursorPos(out var p)){previousSample=null;return;}
        var window=GetForegroundWindow();
        if(window!=IntPtr.Zero&&window!=lastForeground){
            if(lastForeground!=IntPtr.Zero)health.ForegroundChanged();
            lastForeground=window;
        }
        if(!captured&&localButtons.Pending)loop.Post(ReconcileButtons);
        bool moved=previousSample is {} old&&(old.X!=p.X||old.Y!=p.Y);
        previousSample=p;
        // While captured the local cursor normally stays put. If it moves
        // with both event sources silent, restore local control first.
        if(health.SilentWhileMoving(Environment.TickCount64,moved&&window!=IntPtr.Zero&&FreeDesktop()))RepairHooks();
    }
    static int PhysicalButtons(){
        bool left=Held(1),right=Held(2);
        if(GetSystemMetrics(23)!=0)(left,right)=(right,left); // SM_SWAPBUTTON
        return (left?1:0)|(right?2:0)|(Held(4)?4:0)|(Held(5)?8:0)|(Held(6)?16:0);
    }
    // Run off the hook callback, after Windows updates its physical button
    // state. Ignore unavailable desktops, intentional cursor traps and capture.
    void ReconcileButtons(){
        if(closing||!mouseSharing||captured||!localButtons.Pending)return;
        int? held=null;
        if(GetForegroundWindow()!=IntPtr.Zero&&GetCursorPos(out _)&&FreeDesktop())held=PhysicalButtons();
        int released=localButtons.Sample(Environment.TickCount64,held);
        for(int code=1;code<=5;code++){
            if((released&(1<<(code-1)))==0)continue;
            // Only reconcile a local press in our own state. No mouse
            // injection, no new click, and no file drop on the destination.
            engine.Input(8,code:code);
        }
    }
    static bool Outward(Rect r,int x,int y,int dx,int dy)=>
        r.Contains(x,y)&&((x==r.Left&&dx<0)||(x==r.Right-1&&dx>0)||
                           (y==r.Top&&dy<0)||(y==r.Bottom-1&&dy>0));
    // Only raw relative movement can tell us the user kept pushing outward
    // when Windows supplied the same pixel twice. Never replay stale reports.
    void CheckMouse(int dx,int dy){
        long now=Environment.TickCount64;
        if(unchecked((uint)(Environment.TickCount-GetMessageTime()))>100)return;
        if(health.Quiet(now)&&!FreeDesktop())return;
        if(health.Missing(now)){RepairHooks();return;}
        if(captured||now-lastClipped<24||(!checkEdge&&!health.Quiet(now)))return;
        if(!GetCursorPos(out var p))return;
        foreach(var r in panels){
            if(!Outward(r,p.X,p.Y,dx,dy))continue;
            if(!FreeDesktop())return;
            lastClipped=now;
            int generation=Volatile.Read(ref routeGeneration);
            loop.Post(()=>{
                if(!mouseSharing||captured||generation!=routeGeneration||Environment.TickCount64-now>100)return;
                if(!GetCursorPos(out var actual)||actual.X!=p.X||actual.Y!=p.Y)return;
                if(!FreeDesktop()||!localButtons.Pending&&PhysicalButtons()!=0)return;
                engine.Input(7,p.X,p.Y,dx,dy);
            });
            break;
        }
    }
    static bool Interior(System.Drawing.Rectangle b,int x,int y)=>
        x>b.Left&&x<b.Right-1&&y>b.Top&&y<b.Bottom-1;
    internal static bool MotionSelfTest(){
        var r=new System.Drawing.Rectangle(-2560,0,2560,1600);
        return Outward(r,-1200,1599,0,1)&&!Outward(r,-1200,1599,4,0)
            &&!Outward(r,-1200,1599,0,-5)&&!Outward(r,-1200,1598,0,4)
            &&Outward(r,-2560,800,-1,0)&&Outward(r,-1,800,1,0)&&Outward(r,-1200,0,0,-1)
            &&!Outward(r,-1200,1700,0,1)&&Interior(r,-1200,800)&&!Interior(r,-1200,1599)&&!Interior(r,-1200,1600)
            &&!Interior(r,-1200,0)&&!Interior(r,-1,800)&&!Interior(r,-2560,800)
            &&!Interior(r,0,800)&&!Interior(default,1,1);
    }
    volatile bool checkEdge;
    IntPtr Mouse(int n,IntPtr w,IntPtr l) {
        if(n>=0&&mouseSharing)try{
            var m=Marshal.PtrToStructure<MouseHook>(l);
            // Any external callback proves the hook is installed. Synthetic
            // motion is still excluded from forwarding below.
            if((ulong)m.extra!=Signature)health.Observed(Environment.TickCount64);
            uint msg=(uint)w.ToInt64();bool injected=(m.flags&1)!=0;
            // The Windows driver already sends local wheel messages. Skip remote routing
            // and diagnostics on the default path.
            if(!captured&&(msg is 0x020a or 0x020e)&&(!injected||!DirectActive||!OwnsThumb(Profiles.Published.Map)))
                return CallNextHookEx(IntPtr.Zero,n,w,l);
            bool driver=(captured||injected&&DirectActive)&&(msg is 0x020a or 0x020e?Profiles.Published.Map.Wheel:
                          msg is 0x020b or 0x020c&&Profiles.Published.Map.DriverButtons);
            if((!injected||driver)&&(ulong)m.extra!=Signature){
                bool consumed=false;
                if(msg==0x0200 && GetCursorPos(out var p)){
                    double dx=m.p.X-p.X,dy=m.p.Y-p.Y;
                    if(!captured){
                        if(!bounds.Contains(p.X,p.Y))bounds=System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X,p.Y)).Bounds;
                        var r=bounds;
                        // Ordinary motion belongs to Windows. After touching an
                        // edge, always send the first retreat to cancel dwell.
                        bool interior=Interior(r,m.p.X,m.p.Y);
                        if(interior&&!checkEdge)return CallNextHookEx(IntPtr.Zero,n,w,l);
                        checkEdge=!interior;
                        // This is an actual low-level edge event. Clip bounds
                        // only qualify raw-input recovery, never this fast path.
                        // Low-level Windows mouse coordinates may be clipped at an
                        // outer edge. Extend only the approaching direction.
                        if(dx>0&&m.p.X==r.Right-1)dx++;
                        if(dy>0&&m.p.Y==r.Bottom-1)dy++;
                        if(dx<0&&m.p.X==r.Left)dx--;
                        if(dy<0&&m.p.Y==r.Top)dy--;
                    }
                    if(dx!=0||dy!=0)consumed=engine.Input(0,p.X,p.Y,dx,dy);
                    if(consumed&&!captured)checkEdge=true;
                }else if(msg is 0x020a or 0x020e){
                    var delta=(short)(m.data>>16)/120.0;
                    bool horizontal=msg==0x020e||(injected&&driverShift&&!driverCtrl);
                    if(horizontal&&injected&&DirectActive&&OwnsThumb(Profiles.Published.Map))return new IntPtr(1);
                    if(!captured)return CallNextHookEx(IntPtr.Zero,n,w,l);
                    if(horizontal&&!wheels.Hook(Environment.TickCount64,delta))return new IntPtr(1);
                    consumed=Wheel(horizontal,delta,injected?"鼠标驱动":"系统滚轮");
                }else{
                    int code=msg switch{0x201 or 0x202=>1,0x204 or 0x205=>2,0x207 or 0x208=>3,0x20b or 0x20c=>(int)(m.data>>16)+3,_=>0};
                    if(code>0){
                        bool down=msg is 0x201 or 0x204 or 0x207 or 0x20b;
                        consumed=code is 4 or 5?Side(code,down,injected?"鼠标驱动":"系统侧键"):engine.Input(1,code:code,down:down);
                        if(!captured&&!injected&&(!down||!consumed))localButtons.Observe(code,down);
                    }
                }
                if(consumed)return new IntPtr(1);
            }
        }catch{engine.Input(4);}
        return CallNextHookEx(IntPtr.Zero,n,w,l);
    }
    static bool Held(int key)=>(GetAsyncKeyState(key)&0x8000)!=0;
    IntPtr Keyboard(int n,IntPtr w,IntPtr l) {
        if(n>=0)try{
            var k=Marshal.PtrToStructure<KeyboardHook>(l);
            if((ulong)k.extra!=Signature&&(k.flags&16)!=0&&DriverKey((int)k.vk,(k.flags&128)==0))return new IntPtr(1);
            if((k.flags&16)==0&&(ulong)k.extra!=Signature){
                bool down=(k.flags&128)==0;
                int vk=(int)k.vk;
                if(down&&vk==27&&Held(17)&&Held(18)){
                    engine.Input(4);Notice("已紧急暂停共享");return new IntPtr(1);
                }
                if(down&&vk==86&&Held(17)&&!Held(18)&&!Held(16)&&!captured&&board.PasteInExplorer())return new IntPtr(1);
                if(vk==13&&(k.flags&1)!=0)vk=0x10d;
                if(enabled&&KeyMap.FromVk.TryGetValue(vk,out int code)&&engine.Input(3,code:code,down:down))return new IntPtr(1);
            }
        }catch{engine.Input(4);}
        return CallNextHookEx(IntPtr.Zero,n,w,l);
    }
    void SetCapture(bool begin){
        if(begin==captured)return;
        Interlocked.Increment(ref routeGeneration);
        localButtons.Clear();
        nativeHeld.Clear();
        if(begin){
            OnUI(Profiles.ResumeDirect);
            if(GetCursorPos(out anchor)){
                var b=System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(anchor.X,anchor.Y)).Bounds;
                MoveCursor(b.Left+b.Width/2,b.Top+b.Height/2);
            }
            captured=true;
        }else{
            captured=false;ClearWheel();if(desktopReady)MoveCursor(anchor.X,anchor.Y);
        }
        checkEdge=false;
        OnUI(()=>{Profiles.Focus(begin);CaptureChanged?.Invoke(begin);});
    }
    void Inject(NativeInput input){
        if(!desktopReady||SendInput(1,new[]{input},Marshal.SizeOf<NativeInput>())==1)return;
        if(accepted&&receiving){
            // A denied key, click or wheel must not pause the whole desk.
            if(CheckDesktop())RejectPointer(routeToken,IntPtr.Zero,false,default,Environment.TickCount64);
        }else if(captured)engine.Input(4);
    }
    void MoveCursor(double x,double y){
        if(!SendPosition(x,y)&&captured)engine.Input(4);
    }
    void RawKey(int vk,bool down)=>Inject(KeyPacket(vk,down));
    void PhysicalInput(ActionKind kind,int code,int value,NativeInput packet,IntPtr window=default){
        // Never deliver a fresh click or wheel to an unverified location.
        // A release always gets through to the original writer or its reset.
        bool fresh=kind==ActionKind.Button&&value==1||kind is ActionKind.Vertical or ActionKind.Horizontal;
        if(fresh&&pointerWriter!=null&&!PositionSafe()){DropAction(InputResult.TargetChanged);return;}
        var sent=ForwardAdmin(kind,code,value,window);
        if(sent==null)Inject(packet);
        else if(sent!=InputResult.Applied)DropAction(sent.Value);
    }
    void SendKey(int vk,bool down){
        if(down&&vk==86&&keyboard.Control&&board.PasteInExplorer())return;
        PhysicalInput(ActionKind.Key,vk,down?1:0,KeyPacket(vk,down));
    }
    void Button(int code,bool down){
        if(down ? !buttons.Add(code) : !buttons.Remove(code))return;
        PhysicalInput(ActionKind.Button,code,down?1:0,ButtonPacket(code,down));
    }
    void Scroll(double d,ref double frac,uint flag){
        frac+=Math.Clamp(d,-100,100)*120;int n=(int)frac;frac-=n;
        if(n==0)return;
        Inject(WheelPacket(n,flag));
    }
    void ApplyInput(JsonObject e){
        if(!receiving)return;
        if(e.S("action")=="scroll"||e.S("action")=="button"&&e.B("down")){
            int generation=actionGeneration;
            keyboard.PointerChord(SendKey);
            if(!accepted||actionGeneration!=generation)return;
        }
        switch(e.S("action")){
            case "key":keyboard.Key(e.I("code"),e.B("down"),e.B("adapt")&&e.S("os")=="macOS",SendKey);break;
            case "button":Button(e.I("code"),e.B("down"));break;
            case "scroll":RemoteScroll(e.D("dx"),e.D("dy"));break;
        }
    }
    void ReleaseAll(){
        initialLanding=null;
        remoteWheel=default;
        keyboard.CancelTap();
        // Drop the route now. Send only outstanding releases when the user
        // desktop returns. A secure desktop never receives a synthetic event.
        if(!desktopReady){EndPairedPointer();SetCapture(false);return;}
        foreach(var c in buttons.ToArray())Button(c,false);
        keyboard.Release(SendKey);
        buttons.Clear();EndPairedPointer();SetCapture(false);
    }
    void StopHooks(){
        accepted=false;
        Interlocked.Increment(ref routeGeneration);
        localButtons.Clear();
        if(keyTap!=IntPtr.Zero)UnhookWindowsHookEx(keyTap);if(mouseTap!=IntPtr.Zero)UnhookWindowsHookEx(mouseTap);
        keyTap=mouseTap=IntPtr.Zero;StopMouse();ReleaseAll();
    }
    public void Dispose(){
        if(closing)return;closing=true;
        monitor.Stop();
        Profiles.Dispose();
        loop.Run(()=>{StopWatchingDesktop();StopHooks();CloseLogin();});
        EndAdmin();
        loop.Dispose();
    }
}
