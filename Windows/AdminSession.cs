using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

sealed partial class Input {
    internal static string AdminPreference=>Path.Combine(Engine.Folder,"admin-input.off");
    internal bool AdminEnabled{get;private set;}=!File.Exists(AdminPreference);
    internal bool AdminActive=>adminLink!=null;
    internal bool AdminSaved{get;private set;}=InputRegistration.Installed;
    internal bool AdminNeedsConfirm{get;private set;}
    internal bool AdminContinuous=>AdminActive&&verified&&AdminSaved;
    internal bool AdminPending=>maintaining||request!=null&&!AdminActive;
    internal string AdminLabel=>maintaining?"请在本机确认 Windows 提示":
        AdminPending?restoring?"正在连接键鼠组件…":"请在本机确认 Windows 提示":
        !AdminEnabled?"已关闭 · 只控制普通窗口":
        AdminContinuous?"已持续允许 · 重开屏间后自动恢复":
        AdminActive?"仅本次允许 · 退出屏间后结束":
        AdminNeedsConfirm?"组件信息已更改，请重新确认":
        AdminSaved?"键鼠组件暂未连接":"普通窗口可直接使用，管理员窗口需首次确认";
    internal Action? AdminChanged;
    CancellationTokenSource? request;
    volatile AdminLink? adminLink;
    bool maintaining,restoring,verified;
    bool pairedPointer,adminLanded;
    // A physical crossing gets one ordered writer until release. Enabling or
    // disabling consent cannot split the down/up pair between two processes.
    AdminLink? pointerWriter;
    Point? requestedPoint;
    long lastInputNotice=-10000;

    internal void SetAdminEnabled(bool enabled){
        if(maintaining)return;
        try{
            if(enabled)File.Delete(AdminPreference);else File.WriteAllText(AdminPreference,"off-v1");
            AdminEnabled=!File.Exists(AdminPreference);
            if(!AdminEnabled){verified=false;EndAdmin();}
            else RestoreAdmin();
        }catch{Notice("未能保存管理员窗口设置");}
        AdminChanged?.Invoke();
    }
    internal void StopAdmin(){
        if(AdminContinuous)SetAdminEnabled(false);else EndAdmin();
    }
    void EndAdmin(){
        var pending=request;
        request=null;
        pending?.Cancel();
        var link=Interlocked.Exchange(ref adminLink,null);
        link?.Dispose();
        if(!closing){
            if(link!=null)Status("closed");
            AdminChanged?.Invoke();
        }
    }
    void Status(string result)=>engine.Send(new{op="admin_input_status",result});

    // Explicit local UI actions are the only callers of Confirm, including
    // an optional foreground update chosen by the user. Never prompt at login.
    internal void RequestContinuous(){
        if(AdminSaved&&!AdminNeedsConfirm&&!AdminActive){RestoreAdmin();return;}
        ManageRegistration(false);
    }
    internal void ConfirmUpgrade()=>ManageRegistration(false);
    internal void RemoveAdmin()=>ManageRegistration(true);
    async void ManageRegistration(bool remove){
        if(closing||AdminPending||!OnUserDesktop()||(!remove&&!AdminEnabled))return;
        if(remove){
            SetAdminEnabled(false);
            if(AdminEnabled)return;
        }
        maintaining=true;
        AdminChanged?.Invoke();
        bool installed=false;
        try{
            await Task.Run(()=>InputPackage.Confirm(remove));
            if(closing)return;
            AdminSaved=InputRegistration.Installed;
            if(remove==AdminSaved)throw new IOException();
            verified=installed=!remove;
            AdminNeedsConfirm=false;
            if(remove)Notice("已移除键鼠组件，普通窗口仍可使用");
            else if(AdminActive)Notice("已持续允许，重开屏间后会自动恢复");
        }catch(Win32Exception ex)when(ex.NativeErrorCode==1223){
            if(!closing){Status("canceled");Notice(remove?"已关闭控制，组件仍保留":"已取消，原来的控制方式不变");}
        }catch(Exception ex){
            if(!closing){
                AdminSaved=InputRegistration.Installed;
                Status(ex is UnauthorizedAccessException?"verify_failed":"start_failed");
                Notice(remove?"已关闭控制，未能移除组件":"未能保存授权。请用登录 Windows 的同一账户确认，普通窗口仍可用");
            }
        }finally{
            maintaining=false;
            if(!closing){
                AdminChanged?.Invoke();
                if(installed&&!AdminActive)RestoreAdmin();
            }
        }
    }
    internal void RestoreAdmin(){
        if(!AdminSaved||!AdminRecovery.CanRestore(AdminEnabled,AdminSaved,AdminNeedsConfirm,
            maintaining||request!=null,closing,OnUserDesktop()))return;
        BeginSession(true);
    }
    internal void RequestOnce(){
        if(!closing&&AdminEnabled&&!maintaining&&request==null&&OnUserDesktop()){
            verified=false;
            BeginSession(false);
        }
    }
    async void BeginSession(bool saved){
        using var pending=new CancellationTokenSource();
        request=pending;
        restoring=saved;
        AdminChanged?.Invoke();
        bool Current()=>!closing&&request==pending&&AdminEnabled;
        async Task Session(CancellationToken stop){
            if(!OnUserDesktop())throw new IOException();
            using var link=await Task.Run(()=>saved?AdminLink.OpenRegistered(stop):AdminLink.Open(stop),stop);
            if(!Current())return;
            adminLink=link;
            Status("started");
            AdminChanged?.Invoke();
            if(!saved)Notice("已允许本次控制。Windows 系统确认框仍需在本机操作");
            try{await link.WaitForClose(stop);}
            finally{
                if(Interlocked.CompareExchange(ref adminLink,null,link)==link&&Current()){
                    Status("closed");
                    // A local stop detached the link before cancellation.
                    // Only unexpected closures increment the failure counter.
                    Status("connect_failed");
                    AdminChanged?.Invoke();
                }
            }
        }
        try{
            if(saved){
                bool valid=await Task.Run(()=>InputRegistration.Approved(Environment.ProcessPath!,InputPackage.Hash()),pending.Token);
                if(!Current())return;
                if(!valid)throw new UnauthorizedAccessException();
                verified=true;
                await AdminRecovery.Run(Session,pending.Token);
            }else{
                await Session(pending.Token);
                if(Current()&&!verified)Notice("本次控制已结束，普通窗口仍可使用");
            }
        }catch(Win32Exception ex)when(ex.NativeErrorCode==1223){
            if(Current()){Status("canceled");Notice("已取消授权，普通窗口仍可使用");}
        }catch(Exception ex){
            if(Current()){
                bool denied=ex is UnauthorizedAccessException;
                if(saved&&denied){AdminNeedsConfirm=true;verified=false;}
                if(saved&&!InputRegistration.Installed){AdminSaved=false;AdminNeedsConfirm=false;verified=false;}
                Status(denied?"verify_failed":ex is IOException or OperationCanceledException?"connect_failed":"start_failed");
                if(!saved&&!verified)Notice("本次未获授权。请在 Windows 本机用同一账户确认，普通窗口仍可使用");
            }
        }finally{
            if(request==pending){
                request=null;
                if(!closing){
                    AdminChanged?.Invoke();
                    if(!saved&&verified)RestoreAdmin();
                }
            }
        }
    }
    // Called only for the physical shared pointer route. Local shortcuts,
    // keys-only sessions and automation never pass through this code.
    InputResult? ForwardAdmin(ActionKind kind,int a,int b,IntPtr window=default){
        var link=pointerWriter;
        if(link==null)return null;
        if(!pairedPointer||!desktopReady||link!=adminLink||!link.IsConnected)return InputResult.Disconnected;
        bool drag=kind==ActionKind.Button?(b==0||buttons.Count>1):buttons.Count!=0;
        var action=kind==ActionKind.CheckedPosition?ActionKind.Position:kind;
        if(window==IntPtr.Zero)window=InputWindow(action,drag,requestedPoint);
        if(window==IntPtr.Zero||GetWindowThreadProcessId(window,out uint pid)==0)return InputResult.TargetChanged;
        if(!link.Write(new Packet(kind,a,b,window.ToInt64(),pid,GetTickCount64())))
            return link.IsConnected?InputResult.Delayed:InputResult.Disconnected;
        if(!NeedsReceipt(kind)||link.LastReceipt==Receipt.Applied)return InputResult.Applied;
        return link.LastReceipt==Receipt.Refused?InputResult.Refused:InputResult.TargetChanged;
    }
    InputResult MoveRemote(double x,double y,bool verify=false){
        var p=new Point{X=(int)Math.Round(x),Y=(int)Math.Round(y)};
        attemptedPoint=p;
        var result=ForwardAdmin(verify?ActionKind.CheckedPosition:ActionKind.Position,p.X,p.Y)
            ??(SendPosition(x,y)?InputResult.Applied:InputResult.Refused);
        if(result==InputResult.Applied)requestedPoint=p;
        return result;
    }
    void EndPairedPointer(){
        var writer=pointerWriter;
        pointerWriter=null;requestedPoint=attemptedPoint=null;pairedPointer=false;motionCheck=default;
        writer?.Write(default);
    }

    internal static bool ComponentSelfTest(string temp){
        // Use a disposable pair of files to prove that the approved desktop
        // identity changes if the UI or native receiver is replaced.
        string dir=Path.Combine(temp,"binding");
        Directory.CreateDirectory(dir);
        string desktop=Path.Combine(dir,InputRegistration.Desktop);
        string core=Path.Combine(dir,"screenweave.dll");
        File.WriteAllText(desktop,"desktop");
        File.WriteAllText(core,"native");
        var hash=InputPackage.Hash();
        string approved=InputRegistration.Binding(desktop,hash);
        File.WriteAllText(core,"changed");
        if(approved==InputRegistration.Binding(desktop,hash))return false;
        File.WriteAllText(core,"native");
        File.WriteAllText(desktop,"changed");
        if(approved==InputRegistration.Binding(desktop,hash))return false;
        File.WriteAllText(desktop,"desktop");
        return approved==InputRegistration.Binding(desktop,hash)
            &&approved!=InputRegistration.Binding(desktop,"changed")
            &&InputRegistration.Pipe(1)!=InputRegistration.Pipe(2)
            &&AdminLink.CheckLink(true);
    }
    internal static bool AdminLinkSelfTest()=>AdminLink.CheckLink();
    internal static bool AdminSelfTest(){
        // Only exercise validation. Never start an elevated process, display
        // a consent dialog, send events or open a real desktop in self-test.
        bool Test(ActionKind kind,int a,int b,long hwnd=12,long age=0){
            Packet p=new(kind,a,b,hwnd,hwnd==0?0u:77u,2000-age);
            var buf=new byte[Packet.Size];p.Write(buf);
            return p==Packet.Read(buf)&&p.Valid(2000);
        }
        return Test(ActionKind.Reset,0,0,0)
            &&!new Packet(ActionKind.Key,65,1,12,0,1999).Valid(2000)
            &&!new Packet(ActionKind.Reset,0,0,0,77,0).Valid(2000)
            &&Test(ActionKind.Position,-960,34)&&Test(ActionKind.Button,5,0)
            &&Test(ActionKind.Key,162,1)&&Test(ActionKind.Key,0x10D,0)
            &&Test(ActionKind.Vertical,-120,0)&&Test(ActionKind.Horizontal,240,0)
            &&!Test(ActionKind.Key,65,1,0)&&!Test(ActionKind.Key,65,1,12,181)
            &&!Test(ActionKind.Button,6,1)&&!Test(ActionKind.Button,1,2)
            &&!Test(ActionKind.Key,65535,0)&&!Test(ActionKind.Key,13,-1)
            &&!Test(ActionKind.Reset,1,0,0)&&!Test((ActionKind)64,1,1)
            &&!Test(ActionKind.Position,int.MaxValue,0)
            &&!Test(ActionKind.Vertical,int.MinValue,0)
            &&ServeAdmin(new[]{AdminMode,"123","malformed"})==2;
    }
}
