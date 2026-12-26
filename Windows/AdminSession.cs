using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

sealed partial class Input {
    static string AdminPreference=>Path.Combine(Engine.Folder,"admin-input.off");
    internal bool AdminEnabled{get;private set;}=!File.Exists(AdminPreference);
    internal bool AdminActive=>adminLink!=null;
    internal bool AdminPending=>request!=null&&!AdminActive;
    internal Action? AdminChanged;
    CancellationTokenSource? request;
    volatile AdminLink? adminLink;
    bool pairedPointer,adminLanded;
    IntPtr classifiedWindow;
    bool elevatedWindow;
    long classifiedAt;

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
    bool? ForwardAdmin(ActionKind kind,int a,int b){
        var link=adminLink;
        if(link==null||!pairedPointer||!desktopReady)return null;
        var window=GetForegroundWindow();
        long now=Environment.TickCount64;
        if(window!=classifiedWindow||now-classifiedAt>=250){
            bool elevated=HigherForeground(window);
            if(elevatedWindow&&window!=classifiedWindow&&!link.Write(default))return false;
            classifiedWindow=window;classifiedAt=now;elevatedWindow=elevated;
        }
        if(!elevatedWindow)return null;
        return link.Write(new Packet(kind,a,b,window.ToInt64(),now));
    }
    bool MoveRemote(double x,double y)=>
        ForwardAdmin(ActionKind.Position,(int)Math.Round(x),(int)Math.Round(y))??SendPosition(x,y);
    void EndPairedPointer(){
        if(pairedPointer)adminLink?.Write(default);
        classifiedWindow=IntPtr.Zero;elevatedWindow=false;pairedPointer=false;
    }

    internal static bool AdminLinkSelfTest()=>AdminLink.CheckLink();
    internal static bool AdminSelfTest(){
        // Only exercise validation. Never start an elevated process, display
        // a consent dialog, send events or open a real desktop in self-test.
        bool Test(ActionKind kind,int a,int b,long hwnd=12,long age=0){
            Packet p=new(kind,a,b,hwnd,2000-age);
            var buf=new byte[Packet.Size];p.Write(buf);
            return p==Packet.Read(buf)&&p.Valid(2000);
        }
        return Test(ActionKind.Reset,0,0,0)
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
