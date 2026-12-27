using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ScreenWeave;

// Windows may deliver the desktop change before or after SessionUnlock.
// Keep the session unavailable until both observations agree. Power resume,
// a UAC transition and repeated callbacks are not unlock notifications.
internal sealed class SessionGate {
    enum Phase { Normal, Locked, WaitingForDesktop }
    volatile Phase phase;
    volatile int revision;
    internal int Revision=>revision;
    internal bool Current(int observed)=>!Blocked&&observed==revision;
    internal bool Blocked=>phase!=Phase.Normal;
    internal bool Locked=>phase==Phase.Locked;
    internal bool Change(bool locked){
        if(locked){
            if(Locked)return false;
            phase=Phase.Locked;
        }else{
            if(!Locked)return false;
            phase=Phase.WaitingForDesktop;
        }
        return true;
    }
    internal bool Finish(bool userDesktop){
        if(!userDesktop||phase!=Phase.WaitingForDesktop)return false;
        revision++;
        phase=Phase.Normal;
        return true;
    }
    internal static bool SelfTest(Engine engine){
        var gate=new SessionGate();
        int before=gate.Revision;
        bool State(bool locked,bool ready){
            var state=engine.Send(new{op="state"});
            return state.ContainsKey("session_locked")&&state.B("session_locked")==locked
                &&state.B("receiver_ready")==ready&&!state.B("login_input")
                &&!state.B("can_receive")&&!state.B("suspended");
        }
        if(!gate.Current(before)||gate.Change(false)||!gate.Change(true)||gate.Change(true)||gate.Current(before)
            ||gate.Finish(true)||!gate.Locked)return false;
        if(!engine.Send(new{op="windows_session",locked=true}).B("ok")||!State(true,false))return false;
        engine.Send(new{op="receiver_ready",enabled=true});
        if(!State(true,false))return false;
        if(!gate.Change(false)||gate.Finish(false)||!gate.Blocked||gate.Change(false))return false;
        if(!gate.Change(true)||gate.Finish(true)||!gate.Change(false)||!gate.Finish(true)
            ||gate.Current(before)||!gate.Current(gate.Revision)||gate.Finish(true))return false;
        if(!engine.Send(new{op="windows_session",locked=false}).B("ok")||!State(false,false))return false;
        engine.Send(new{op="receiver_ready",enabled=true});
        return State(false,true);
    }
}

// Read just the state of this process's own session. No session enumeration,
// credentials or names. WTSSessionInfoEx carries an eight-byte aligned union
// on the x64 builds that we ship. Do not marshal its variable text fields.
internal static class LocalSessionStatus {
    [DllImport("wtsapi32.dll",ExactSpelling=true)]
    static extern bool WTSQuerySessionInformationW(IntPtr server,uint session,int kind,out IntPtr buffer,out uint bytes);
    [DllImport("wtsapi32.dll")]static extern void WTSFreeMemory(IntPtr buffer);
    internal static bool? Decode(int level,int id,int ours,int connection,int flags){
        if(level!=1||ours<=0||id!=ours||connection!=0)return null;
        return flags switch{0=>true,1=>false,_=>(bool?)null};
    }
    internal static bool? Locked(){
        const int SessionInfoEx=25;
        if(!OperatingSystem.IsWindowsVersionAtLeast(10)||IntPtr.Size!=8)return null;
        try{
            using var me=System.Diagnostics.Process.GetCurrentProcess();
            int ours=me.SessionId;
            if(ours<=0||!WTSQuerySessionInformationW(IntPtr.Zero,uint.MaxValue,SessionInfoEx,out var data,out var size))return null;
            try{
                if(data==IntPtr.Zero||size<20)return null;
                return Decode(Marshal.ReadInt32(data),Marshal.ReadInt32(data,8),ours,
                    Marshal.ReadInt32(data,12),Marshal.ReadInt32(data,16));
            }finally{if(data!=IntPtr.Zero)WTSFreeMemory(data);}
        }catch(Exception){return null;}
    }
}

// Observe only the desktop boundary. Never attach to another desktop, read
// its windows or attempt to forward input into a system consent prompt.
sealed partial class Input {
    const uint DesktopSwitch=0x0020;
    delegate void DesktopEvent(IntPtr hook,uint kind,IntPtr window,int obj,int child,uint thread,uint time);
    [DllImport("user32")] static extern IntPtr SetWinEventHook(uint min,uint max,IntPtr module,DesktopEvent callback,uint pid,uint thread,uint flags);
    [DllImport("user32")] static extern bool UnhookWinEvent(IntPtr hook);
    DesktopEvent? desktopEvent;
    IntPtr desktopHook;
    DispatcherTimer? retryDesktop,sessionAudit;
    readonly SessionGate session=new();
    internal bool SessionBlocked=>session.Blocked;
    internal int SessionRevision=>session.Revision;
    bool desktopReady=true;
    int sessionBoundary;
    bool queryingSession;
    void ApplySession(bool locked){
        if(closing)return;
        // Even a duplicate notification invalidates a pending observation.
        sessionBoundary++;
        if(!session.Change(locked))return;
        if(locked){
            retryDesktop?.Stop();
            desktopReady=enabled=mouseSharing=receiving=false;
            StopHooks();
            engine.Send(new{op="windows_session",locked=true});
            sessionAudit?.Start();
        }else CheckDesktop();
    }
    void SessionChanged(object? _,SessionSwitchEventArgs args){
        if(closing||args.Reason is not (SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock))return;
        bool locked=args.Reason==SessionSwitchReason.SessionLock;
        loop.Run(()=>ApplySession(locked));
    }
    void ObservedSession(int before,bool? locked){
        if(closing||before!=sessionBoundary||!locked.HasValue)return;
        // A delayed "unlocked" result must not clear a newer lock, a UAC
        // transition, or the wait for the actual interactive desktop.
        if(locked.Value){
            if(!OnUserDesktop()&&!session.Locked)ApplySession(true);
        }else if(session.Locked&&OnUserDesktop())ApplySession(false);
    }
    bool NeedsSessionCheck()=>!closing&&!queryingSession&&(session.Blocked||!desktopReady)
        &&(!session.Locked||OnUserDesktop());
    void AuditSession(){
        // This runs only at a desktop boundary. Never put a WTS/RPC call on
        // the input thread or in the pointer, keyboard or heartbeat paths.
        if(!NeedsSessionCheck())return;
        int before=sessionBoundary;
        queryingSession=true;
        _=Task.Run(()=>{
            var result=LocalSessionStatus.Locked();
            loop.Post(()=>{queryingSession=false;ObservedSession(before,result);});
        });
    }
    void DesktopChanged(){
        if(closing)return;
        sessionBoundary++;
        CheckDesktop();
        AuditSession();
    }
    // ---- Login input helper (elevated named-pipe proxy) --------------------
    // The proxy is independent of the session gate: it stays connected across
    // lock and unlock and is only closed when the helper goes away, the user
    // pauses the feature or the app exits. Lock state reaches the core only
    // through windows_session; this timer mirrors the helper connection as
    // windows_login_ready, even when that connection is made after locking.
    readonly LoginProxy loginProxy=new(LoginProxy.Prefix+InputRegistration.Sid);
    DispatcherTimer? loginTimer;
    bool loginSent,loginReadyReported;
    bool loginAccepted;
    ulong loginToken;
    internal bool LoginEnabled=>loginSent;
    internal bool LoginConnected=>loginProxy.Connected;
    internal bool LoginProxyConnected=>loginProxy.Connected;
    internal static readonly string LoginOffFile=Path.Combine(Engine.Folder,"login-input.off");
    internal static readonly string LoginHelper=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "ScreenWeave.Login",InputRegistration.Sid,"ScreenWeave.Login.exe");
    internal static readonly string LoginServiceName=LoginServiceId();
    static string LoginServiceId(){
        byte[] hash=SHA256.HashData(Encoding.UTF8.GetBytes(InputRegistration.Sid));
        return "ScreenWeave.Login."+Convert.ToHexString(hash).ToLowerInvariant()[..12];
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr OpenSCManagerW(string? machine,string? database,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr OpenServiceW(IntPtr manager,string name,uint access);
    [DllImport("advapi32.dll",SetLastError=true)]static extern bool CloseServiceHandle(IntPtr handle);
    // Installed means the service is registered or its protected helper binary
    // is present. Query only; nothing here starts, installs or changes it.
    internal static bool LoginServiceInstalled(){
        try{if(File.Exists(LoginHelper))return true;}catch(Exception){}
        IntPtr manager=IntPtr.Zero,service=IntPtr.Zero;
        try{
            manager=OpenSCManagerW(null,null,0x0001); // SC_MANAGER_CONNECT
            if(manager==IntPtr.Zero)return false;
            service=OpenServiceW(manager,LoginServiceName,0x0004); // SERVICE_QUERY_STATUS
            return service!=IntPtr.Zero;
        }catch(Exception){return false;}
        finally{
            if(service!=IntPtr.Zero)CloseServiceHandle(service);
            if(manager!=IntPtr.Zero)CloseServiceHandle(manager);
        }
    }
    internal static bool LoginPaused(){
        try{return File.Exists(LoginOffFile);}catch(Exception){return true;}
    }
    static bool LoginWanted(){
        try{return !LoginPaused()&&LoginServiceInstalled();}catch(Exception){return false;}
    }
    // Only a real connection change is reported to the core.
    void SyncLoginReady(){
        bool connected=loginProxy.Connected;
        if(connected==loginReadyReported)return;
        loginReadyReported=connected;
        engine.Send(new{op="windows_login_ready",enabled=connected});
    }
    // Runs on the input loop (500ms timer and RefreshLoginFeature). The
    // preference and installed state are re-read every time, so installing,
    // removing or writing the off-file is picked up without a UI call.
    void LoginTick(){
        if(closing)return;
        bool wanted=LoginWanted();
        if(wanted!=loginSent){
            loginSent=wanted;
            engine.Send(new{op="windows_login",enabled=wanted});
            if(!wanted){
                loginAccepted=false;loginToken=0;
                loginProxy.Close();
            }
        }
        if(wanted){
            if(loginProxy.Connected){
                // A dead or hung helper must not keep claiming readiness. The
                // one-line probe also notices a server pipe closed while idle.
                if(!loginProxy.Alive()){loginAccepted=false;loginToken=0;}
            }else loginProxy.EnsureConnected();
        }
        SyncLoginReady();
    }
    // Entry for the settings UI: safe from the UI thread at any time. Work is
    // serialized on the input loop with native events and the timer.
    internal void RefreshLoginFeature(){
        if(closing)return;
        try{loop.Post(()=>{if(!closing)LoginTick();});}catch(Exception){}
    }
    void CloseLogin(){
        if(loginTimer!=null){loginTimer.Stop();loginTimer=null;}
        loginAccepted=false;loginToken=0;
        loginProxy.Close();
        loginReadyReported=false;
        engine.Send(new{op="windows_login_ready",enabled=false});
    }
    internal void WatchDesktop(){
        loop.Run(()=>{
            // SystemEvents captures the subscribing synchronization context.
            // A blocked WPF window must not delay a session transition.
            SystemEvents.SessionSwitch+=SessionChanged;
            desktopEvent=(_,_,_,_,_,_,_)=>loop.Post(DesktopChanged);
            desktopHook=SetWinEventHook(DesktopSwitch,DesktopSwitch,IntPtr.Zero,desktopEvent,0,0,0);
            retryDesktop=new DispatcherTimer(DispatcherPriority.Background){
                Interval=TimeSpan.FromMilliseconds(320)
            };
            retryDesktop.Tick+=(_,_)=>{if(!closing)CheckDesktop();};
            sessionAudit=new DispatcherTimer(DispatcherPriority.Background){
                Interval=TimeSpan.FromSeconds(3)
            };
            sessionAudit.Tick+=(_,_)=>AuditSession();
            desktopReady=!session.Blocked&&OnUserDesktop();
            if(!desktopReady&&!session.Locked)retryDesktop.Start();
            engine.Send(new{op="receiver_ready",enabled=desktopReady,native_ack=true});
            if(!desktopReady){sessionAudit.Start();AuditSession();}
            // The login helper connection is maintained on this same dispatcher
            // so pipe I/O never races native event handling or hook callbacks.
            loginTimer=new DispatcherTimer(DispatcherPriority.Background){
                Interval=TimeSpan.FromMilliseconds(500)
            };
            loginTimer.Tick+=(_,_)=>LoginTick();
            loginTimer.Start();
            LoginTick();
        });
    }
    bool CheckDesktop(){
        if(session.Locked)return false;
        bool ready=OnUserDesktop();
        if(!ready){retryDesktop?.Start();sessionAudit?.Start();}
        if(ready==desktopReady)return ready;
        desktopReady=ready;
        accepted=false;
        ReleaseAll();
        if(ready&&session.Blocked)engine.Send(new{op="windows_session",locked=false});
        engine.Send(new{op="receiver_ready",enabled=ready,reason="desktop"});
        // Native entry runs on this same serial loop. Restore its route here,
        // before servicing the first edge, independently of WPF repainting.
        if(session.Finish(ready))ApplyRoutes(engine.Send(new{op="state"}),false);
        if(ready){retryDesktop?.Stop();sessionAudit?.Stop();OnUI(RestoreAdmin);}
        return ready;
    }
    void StopWatchingDesktop(){
        SystemEvents.SessionSwitch-=SessionChanged;
        sessionBoundary++;
        sessionAudit?.Stop();sessionAudit=null;
        retryDesktop?.Stop();retryDesktop=null;
        if(loginTimer!=null){loginTimer.Stop();loginTimer=null;}
        if(desktopHook!=IntPtr.Zero)UnhookWinEvent(desktopHook);
        desktopHook=IntPtr.Zero;desktopEvent=null;
    }
}
