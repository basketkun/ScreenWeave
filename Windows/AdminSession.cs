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
    internal bool AdminPending=>request!=null&&!AdminActive;
    internal Action? AdminChanged;
    CancellationTokenSource? request;
    volatile AdminLink? adminLink;
    bool pairedPointer,adminLanded;
    // A physical crossing gets one ordered writer until release. Enabling or
    // disabling consent cannot split the down/up pair between two processes.
    AdminLink? pointerWriter;
    Point? requestedPoint;
    long lastInputNotice=-10000;

    internal void SetAdminEnabled(bool enabled){
        try{
            if(enabled)File.Delete(AdminPreference);else File.WriteAllText(AdminPreference,"off-v1");
            AdminEnabled=!File.Exists(AdminPreference);
            if(!AdminEnabled)EndAdmin();
        }catch{Notice("未能保存管理员窗口设置");}
        AdminChanged?.Invoke();
    }
    internal void EndAdmin(){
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
    // Only the Windows UI calls this. A remote edge, a background start,
    // Agent, file offer or update must never raise a consent prompt.
    internal async void RequestAdmin(){
        if(closing||!AdminEnabled||request!=null||!OnUserDesktop())return;
        using var pending=new CancellationTokenSource();
        request=pending;
        AdminChanged?.Invoke();
        AdminLink? link=null;
        try{
            link=await Task.Run(()=>AdminLink.Open(pending.Token));
            if(closing||request!=pending||!AdminEnabled)return;
            adminLink=link;
            Status("started");
            AdminChanged?.Invoke();
            Notice("本次已允许控制管理员窗口。系统确认框仍需在本机操作");
            await link.WaitForClose(pending.Token);
            if(!closing&&request==pending)Notice("本次授权已结束，普通窗口仍可使用");
        }catch(Win32Exception ex)when(ex.NativeErrorCode==1223){
            if(!closing&&request==pending){Status("canceled");Notice("已取消授权，普通窗口仍可使用");}
        }catch(Exception ex){
            if(!closing&&request==pending){
                if(link!=null)Notice("本次授权已结束，普通窗口仍可使用");
                else{
                    Status(ex is UnauthorizedAccessException?"verify_failed":ex is IOException or OperationCanceledException?"connect_failed":"start_failed");
                    Notice("本次未获授权。请在 Windows 本机用同一账户确认，普通窗口仍可使用");
                }
            }
        }finally{
            if(request==pending){
                request=null;
                Interlocked.CompareExchange(ref adminLink,null,link);
                if(!closing){
                    if(link!=null)Status("closed");
                    AdminChanged?.Invoke();
                }
            }
            link?.Dispose();
        }
    }
    // Called only for the physical shared pointer route. Local shortcuts,
    // keys-only sessions and automation never pass through this code.
    bool? ForwardAdmin(ActionKind kind,int a,int b,IntPtr window=default){
        var link=pointerWriter;
        if(link==null)return null;
        if(!pairedPointer||!desktopReady||link!=adminLink)return false;
        bool drag=kind==ActionKind.Button?(b==0||buttons.Count>1):buttons.Count!=0;
        var action=kind==ActionKind.CheckedPosition?ActionKind.Position:kind;
        if(window==IntPtr.Zero)window=InputWindow(action,drag,requestedPoint);
        if(window==IntPtr.Zero||GetWindowThreadProcessId(window,out uint pid)==0)return false;
        if(!link.Write(new Packet(kind,a,b,window.ToInt64(),pid,Environment.TickCount64)))return false;
        if(!NeedsReceipt(kind)||link.LastReceipt==Receipt.Applied)return true;
        if(kind==ActionKind.CheckedPosition)return false;
        // Do not send a second copy or close the whole route if the focus
        // changed. The next physical action is resolved afresh.
        if(link.LastReceipt==Receipt.Refused&&Environment.TickCount64-lastInputNotice>8000){
            lastInputNotice=Environment.TickCount64;
            Notice("Windows 未接收刚才的操作，已松开按键。请确认当前窗口可操作");
        }
        return true;
    }
    bool MoveRemote(double x,double y,bool verify=false){
        var p=new Point{X=(int)Math.Round(x),Y=(int)Math.Round(y)};
        bool sent=ForwardAdmin(verify?ActionKind.CheckedPosition:ActionKind.Position,p.X,p.Y)??SendPosition(x,y);
        if(sent)requestedPoint=p;
        return sent;
    }
    void EndPairedPointer(){
        var writer=pointerWriter;
        pointerWriter=null;requestedPoint=null;pairedPointer=false;
        writer?.Write(default);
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
