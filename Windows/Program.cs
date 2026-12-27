using System;
using System.Linq;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Interop;
using Microsoft.Win32;
using Forms=System.Windows.Forms;
namespace ScreenWeave;

sealed class Program : Application {
    internal Engine Core=null!;
    Radio? connection;
    LocalUpdate? localUpdate;
    DeviceShortcuts? shortcuts;
    Forms.ContextMenuStrip? sendMenu;
    readonly FilePreparation fileReader=new();
    internal Radio Bluetooth=>connection??=new Radio(this);
    internal ClipboardBridge Board=null!;
    internal Input Input=null!;
    internal JsonObject State=new();
    internal JsonObject Map=>State.O("layout");
    internal JsonObject Prefs=>State.O("prefs");
    internal string Me=>State.S("id");
    internal bool Leader=>State.B("is_leader");
    bool loginBusy;
    internal bool LoginBusy=>loginBusy;
    internal static bool WaitingForFile(JsonObject j)=>j.S("type")=="inbox"&&j.S("direction")=="in"&&!j.B("started")&&!j.B("auto_accepting");
    internal int WaitingFiles=>State.A("transfers").Count(WaitingForFile);
    internal IEnumerable<JsonObject> Peers=>State.A("devices");
    internal IEnumerable<JsonObject> Devices=>new[]{new JsonObject{{"id",Me},{"name",State.S("name","Windows")},{"os","Windows"},{"online",true}}}.Concat(Peers);
    internal string DeviceName(string id)=>Devices.FirstOrDefault(d=>d.S("id")==id).S("name","离线设备");
    internal JsonObject Display(JsonObject screen){
        var node=screen.S("node");
        var obj=node==Me?State:Peers.FirstOrDefault(d=>d.S("id")==node).O("info");
        return obj.A("displays").FirstOrDefault(d=>d.S("id")==screen.S("id"))??new();
    }
    DeskWindow? desk;PairWindow? pairing;
    Forms.NotifyIcon? tray;
    readonly DispatcherTimer screenChange=new(){Interval=TimeSpan.FromMilliseconds(450)};
    string lastNote="";bool closing;
    IdleCursor? cover;
    static int SelfTest(string file){
        var temp=Directory.CreateTempSubdirectory("sw-check-");
        try{
            using var core=new Engine(temp.FullName);
            var state=core.Send(new{op="state"});
            var ds=Displays.Read();bool safe=state.B("is_leader")&&!state.B("active")&&state.O("prefs").B("manual_text")&&!state.O("prefs").B("control");
            var monitorIds=MonitorIdentity.SelfTest()&&ds.Select(d=>d.id).Distinct().Count()==ds.Count;
            var mouseProfiles=MouseProfiles.SelfTest(temp.FullName)&&WheelFilter.SelfTest()&&LogitechPort.SelfTest()&&Shortcut.SelfTest();
            var radio=Radio.SelfTest();
            var buttonRecovery=LocalMouseButtons.SelfTest();
            var loginStartup=ShellLinks.LoginTest(temp.FullName,Environment.ProcessPath!);
            var independentInput=EventDelivery.SelfTest();
            var mixedWindows=Input.MixedWindowsSelfTest();
            var pointerDispatch=Input.PointerDispatchSelfTest();
            var sharedKeyboard=SharedKeyboard.SelfTest();
            var pointerLanding=Input.LandingSelfTest();
            var pointerContinuity=Input.ContinuitySelfTest();
            var sessionRecovery=SessionGate.SelfTest(core);
            var pointerRecovery=Input.RecoverySelfTest();
            var adminInput=Input.AdminSelfTest();
            var pairedLink=Input.AdminLinkSelfTest();
            var inputComponent=Input.ComponentSelfTest(temp.FullName);
            var loginPackage=LoginPackage.SelfTest();
            var backpressure=Input.AdminBackpressureTest();
            var autoRestore=AdminRecovery.SelfTest().GetAwaiter().GetResult();
            var inputLoop=independentInput&&InputLoop.SelfTest()&&MouseHookHealth.SelfTest()&&buttonRecovery&&Input.MotionSelfTest();
            var updates=LocalUpdate.SelfTest(temp.FullName)&&DeskWindow.UpdateSelfTest();
            var localConfig=ClipboardBridge.ConfigurationSelfTest();
            var payload=new DataObject();
            payload.SetData(DataFormats.FileDrop,new[]{Path.Combine(temp.FullName,"会议记录.pdf")});
            var fileInbox=DeskWindow.AcceptsFiles(payload,DragDropEffects.Copy|DragDropEffects.Move)
                &&!DeskWindow.AcceptsFiles(payload,DragDropEffects.Move)
                &&!DeskWindow.AcceptsFiles(new DataObject(DataFormats.Text,"url"),DragDropEffects.Copy)
                &&WaitingForFile(new JsonObject{{"type","inbox"},{"direction","in"},{"started",false}})
                &&!WaitingForFile(new JsonObject{{"type","inbox"},{"direction","in"},{"auto_accepting",true}})
                &&!WaitingForFile(new JsonObject{{"type","files"},{"direction","in"}})
                &&!WaitingForFile(new JsonObject{{"type","inbox"},{"direction","out"}})
                &&!WaitingForFile(new JsonObject{{"type","inbox"},{"direction","in"},{"started",true}});
            var explorerSend=ExplorerSend.SelfTest();
            var deviceShortcuts=DeviceShortcuts.SelfTest(temp.FullName);
            var filePreparation=FilePreparation.SelfTest();
            var success=loginPackage&&sessionRecovery&&pointerContinuity&&autoRestore&&inputComponent&&backpressure&&mixedWindows&&pointerDispatch&&sharedKeyboard&&pairedLink&&adminInput&&pointerRecovery&&pointerLanding&&loginStartup&&filePreparation&&deviceShortcuts&&explorerSend&&fileInbox&&localConfig&&updates&&inputLoop&&radio&&mouseProfiles&&safe&&monitorIds&&KeyMap.FromVk[67]==6&&KeyMap.ToVk[25]==86&&state.O("layout").A("screens").Count()==ds.Count;
            File.WriteAllText(file,JsonSerializer.Serialize(new{success,loginPackage,sessionRecovery,pointerContinuity,autoRestore,inputComponent,backpressure,mixedWindows,pointerDispatch,sharedKeyboard,pairedLink,adminInput,pointerRecovery,pointerLanding,loginStartup,explorerSend,deviceShortcuts,filePreparation,fileInbox,safe,monitorIds,mouseProfiles,inputLoop,independentInput,buttonRecovery,localConfig,updates,radio,session=Process.GetCurrentProcess().SessionId,displays=ds.Select(d=>new{d.w,d.h,d.x,d.y,d.rotation,d.scale,mirror=d.mirrors.Length}),mapped=KeyMap.ToVk.Count}));
            return success?0:1;
        }catch(Exception e){File.WriteAllText(file,e.ToString());return 2;}
        finally{try{temp.Delete(true);}catch{}}
    }
    // A new copy must not silently reactivate an older installation.
    // Never manage programs in a different user session.
    enum UpgradeChoice { Later,Update,UpdateAndRequest }
    // Only the explicit, foreground launch of a new build can offer this.
    // Background startup, a remote request and file sends cannot confirm it.
    static UpgradeChoice AskForSwitch(bool canRequest){
        var dialog=new Window{Title="屏间 · 更新",Width=434,SizeToContent=SizeToContent.Height,
            WindowStartupLocation=WindowStartupLocation.CenterScreen,ResizeMode=ResizeMode.NoResize,
            Background=UI.Page};
        var content=UI.Stack();content.Margin=new(24);
        content.Children.Add(UI.Text("新版本已就绪",20,UI.Ink,true));
        var body=UI.Hint(canRequest?
            "配对和布局会保留。新版更换了键鼠组件，需在本机确认一次。之后重开屏间会自动恢复。可在「键盘与鼠标」中关闭或移除。":
            "配对和布局会保留。请先松开键鼠，完成文件传输。更新时会短暂重连。");
        body.Margin=new(0,10,0,16);content.Children.Add(body);
        UpgradeChoice choice=UpgradeChoice.Later;
        void Add(string name,UpgradeChoice value,bool primary){
            var button=UI.Button(name,()=>{choice=value;dialog.DialogResult=true;},primary);
            button.Margin=new(0,6,0,0);button.IsCancel=value==UpgradeChoice.Later;
            content.Children.Add(button);
        }
        if(canRequest)Add("更新并持续允许",UpgradeChoice.UpdateAndRequest,true);
        Add(canRequest?"只更新屏间":"立即更新",UpgradeChoice.Update,!canRequest);
        Add("稍后再说",UpgradeChoice.Later,false);
        dialog.Content=content;
        dialog.ShowDialog();
        return choice;
    }
    static bool OfferSwitch(Mutex singleton,out string? previous,out bool requestAdmin){
        previous=null;requestAdmin=false;
        try{
            using var self=Process.GetCurrentProcess();
            var others=Process.GetProcessesByName(self.ProcessName)
                .Where(p=>p.Id!=self.Id&&p.SessionId==self.SessionId).ToArray();
            using var old=others.SingleOrDefault(p=>!Input.HigherProcess((uint)p.Id));
            if(old==null||others.Length>2)return false;
            var exe=old.MainModule?.FileName;if(exe==null||String.Equals(exe,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase))return false;
            string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs");
            var dir=Path.GetDirectoryName(exe);
            if(!string.Equals(Path.GetDirectoryName(dir),root,StringComparison.OrdinalIgnoreCase)
                ||!(Path.GetFileName(dir)??"").StartsWith("ScreenWeave-Test",StringComparison.OrdinalIgnoreCase))return false;
            var next=FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).FileVersion;
            if(!Version.TryParse(next,out var version)||!Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion,out var running)
                ||version<=running)return false;
            bool canRequest=LocalUpdate.ManagedTrial()&&!File.Exists(Input.AdminPreference)
                &&(others.Length==2||InputRegistration.BelongsTo(exe));
            var choice=AskForSwitch(canRequest);
            if(choice==UpgradeChoice.Later||old.HasExited)return false;
            using var end=EventWaitHandle.OpenExisting(@"Local\ScreenWeave_ExitForUpdate");
            end.Set();
            if(!old.WaitForExit(6500)){MessageBox.Show("请在托盘退出旧版屏间，再打开新版。","屏间");return false;}
            try{if(!singleton.WaitOne(2500))return false;}catch(AbandonedMutexException){}
            previous=exe;
            requestAdmin=canRequest&&choice==UpgradeChoice.UpdateAndRequest;
            return true;
        }catch{return false;}
    }
    [STAThread]static int Main(string[] args){
        Displays.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if(args.Length>0&&args[0] is Input.AdminMode or Input.LinkTestMode)return Input.ServeAdmin(args);
        bool direct=args.Length>0&&args[0]==ShellLinks.Direct;
        bool manual=args.Length>0&&args[0]==ShellLinks.Manual;
        string[]? selection=direct?args:manual?args[1..]:null;
        if(selection!=null&&(ExplorerSend.Parse(selection) is not {} request || direct!=(request.Ticket!=null))){
            MessageBox.Show("请一次选择 1 至 128 个本机文件或文件夹。","屏间 · 发送到设备");return 2;
        }
        if(args.Length>1&&args[0]=="--self-test")return SelfTest(args[1]);
        if(args.Length>1&&args[0]=="--preview")return DeskWindow.Preview(args[1]);
        if(args.Length>0&&args[0]=="--request-update")
            return args.Length==2&&int.TryParse(args[1],out var pid)&&pid>0?LocalUpdate.Request(pid):2;
        bool replacing=args.Length>0&&args[0]=="--take-over";
        bool staged=args.Length>0&&args[0]=="--staged-update";
        if(staged&&(args.Length!=2||args[1]!="0.3.5.2"))return 2;
        string? previous=null;
        if(replacing&&!LocalUpdate.WaitForPrevious(args,out previous))return 5;
        using var singleton=new Mutex(true,@"Local\ScreenWeave_Desk_Instance_1",out bool owns);
        if(direct){
            // Never launch or switch the input owner for a stale destination.
            if(!owns&&ExplorerSend.Forward(selection!))return 0;
            MessageBox.Show("无法联系原来的屏间进程。请检查文件传输记录，重新打开右键菜单。","屏间 · 发送到设备");
            return 2;
        }
        if(!owns&&selection!=null){
            if(ExplorerSend.Forward(selection))return 0;
            MessageBox.Show("屏间未能接收这次选择。请先处理已选文件，或检查运行中的屏间是否支持右键发送。","屏间 · 发送到设备");
            return 2;
        }
        if(!owns&&replacing)return 5;
        if(!owns&&args.Contains(ShellLinks.Background))return 0;
        bool requestAdmin=false;
        if(!owns&&!(staged?LocalUpdate.Migrate(args,singleton,out previous):
            args.Length==0&&OfferSwitch(singleton,out previous,out requestAdmin))){
            try{using var open=EventWaitHandle.OpenExisting(@"Local\ScreenWeave_Open_1");open.Set();}catch{}
            return 0;
        }
        using var show=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\ScreenWeave_Open_1");
        using var end=new EventWaitHandle(false,EventResetMode.AutoReset,@"Local\ScreenWeave_ExitForUpdate");
        var app=new Program{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var endWait=ThreadPool.RegisterWaitForSingleObject(end,(_,_)=>app.Dispatcher.BeginInvoke(()=>{
            if(app.fileReader.Busy||app.State.A("transfers").Any(t=>t.B("started"))){app.Notice("请先完成文件传输，再更新屏间");return;}
            app.Shutdown();
        }),null,Timeout.Infinite,false);
        var wait=ThreadPool.RegisterWaitForSingleObject(show,(_,_)=>app.Dispatcher.BeginInvoke(app.Open),null,Timeout.Infinite,false);
        bool startupFailed=false;
        using var explorer=new CancellationTokenSource();
        try{
            app.Initialize();
            if(previous!=null&&ShellLinks.LoginOwned(ShellLinks.LoginPath(),previous)
                &&!ShellLinks.Login(ShellLinks.LoginPath(),Environment.ProcessPath!,true,previous))
                app.Notice("登录启动项未能随版本更新，请在键鼠共享中检查");
            if(selection!=null)app.Dispatcher.BeginInvoke(()=>app.ChooseFromMenu(selection));
            else if(!replacing&&!args.Contains(ShellLinks.Background))app.Open();
            if(requestAdmin)app.Dispatcher.BeginInvoke(app.Input.ConfirmUpgrade,DispatcherPriority.ApplicationIdle);
            else app.Dispatcher.BeginInvoke(app.Input.RestoreAdmin,DispatcherPriority.ApplicationIdle);
            ExplorerSend.Listen((request,stop)=>app.Dispatcher.InvokeAsync(()=>app.ReceiveExplorer(request),
                DispatcherPriority.Normal,stop).Task,explorer.Token);
            return app.Run();
        }
        catch(Exception e){
            startupFailed=true;
            if(previous==null)MessageBox.Show(e.Message,"屏间 · 无法启动",MessageBoxButton.OK,MessageBoxImage.Error);
            return 1;
        }
        finally{
            explorer.Cancel();endWait.Unregister(null);wait.Unregister(null);app.Cleanup();
            if(startupFailed&&previous!=null){singleton.ReleaseMutex();singleton.Dispose();LocalUpdate.Restore(previous);}
        }
    }
    void Initialize(){
        Core=new Engine();Board=new ClipboardBridge(Core,Dispatcher){Notify=Notice};
        Input=new Input(Core,Board,Dispatcher){Notify=Notice,CaptureChanged=Capture,
            AdminChanged=()=>desk?.RefreshState(),
            RecoveryEnabled=Input.LoadRecovery(),ShowForRecovery=()=>{
                if(closing||pairing!=null||sendMenu!=null||fileReader.Busy)return false;
                Open();
                if(Input.AdminEnabled&&!Input.AdminActive)desk?.ExplainBlockedPointer();
                return true;
            }};
        tray=new Forms.NotifyIcon{Icon=System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),Visible=true,Text="屏间"};
        tray.DoubleClick+=(_,_)=>Open();
        tray.BalloonTipClicked+=(_,_)=>{if(WaitingFiles>0){Open();desk?.Navigate(2);}};
        var menu=new Forms.ContextMenuStrip();menu.Opening+=(_,_)=>BuildMenu(menu);tray.ContextMenuStrip=menu;
        screenChange.Tick+=(_,_)=>{screenChange.Stop();Input.DisplaysChanged();Command(new{op="displays",displays=Displays.Read()});};
        SystemEvents.UserPreferenceChanged+=ThemeChanged;
        SystemEvents.DisplaySettingsChanged+=DisplayChanged;
        SystemEvents.PowerModeChanged+=PowerChanged;
        Input.WatchDesktop();
        shortcuts=DeviceShortcuts.Installed();
        Refresh();Core.Listen(Dispatcher,Input.Native,ProcessEvent);
        localUpdate=LocalUpdate.Listen(Dispatcher,()=>!closing&&sendMenu==null&&!fileReader.Busy&&
            LocalUpdate.Idle(Core.Send(new{op="state"}),Input.AdminActive||Input.AdminPending),()=>Shutdown());
    }
    internal static bool LoginEnabled=>ShellLinks.LoginOwned(ShellLinks.LoginPath(),Environment.ProcessPath!);
    internal static bool StartupDisabled=>!ShellLinks.LoginAllowed();
    internal void SetLogin(bool enabled){
        var changed=ShellLinks.Login(ShellLinks.LoginPath(),Environment.ProcessPath!,enabled,"");
        desk?.RefreshState();
        if(!changed)Notice("无法更改登录启动项。请检查启动文件夹中的同名快捷方式。");
        else if(enabled&&StartupDisabled)Notice("Windows 已禁用此启动项，请在系统「设置 → 应用 → 启动」中允许屏间。");
    }
    // ---- login-screen keyboard/mouse (login service managed by LoginPackage) ----
    // Called only after the user confirmed the UAC prompt for install/update.
    internal void EnableLoginInput(){
        if(loginBusy||LoginPackage.Busy)return;
        string identity;
        try{identity=Engine.ExportIdentity();}catch{Notice("无法读取本机身份，登录界面键鼠未更改");return;}
        loginBusy=true;Notice("正在等待 Windows 确认…");desk?.RefreshState();
        _=Task.Run(()=>{
            LoginChange change;
            try{change=LoginPackage.Install(identity);}catch{change=LoginChange.Failed;}
            if(change==LoginChange.Done){
                try{if(File.Exists(LoginPackage.DisabledPath))File.Delete(LoginPackage.DisabledPath);}catch{}
                if(File.Exists(LoginPackage.DisabledPath))change=LoginChange.Failed;
            }
            Dispatcher.BeginInvoke(new Action(()=>{
                loginBusy=false;
                if(closing)return;
                if(change==LoginChange.Done){
                    ApplyLoginPreference(true);
                    Notice("已启用。锁屏和开机后可从已配对 Mac 碰边输入。");
                }else if(change==LoginChange.Cancelled)Notice("已取消，登录界面键鼠未更改");
                else Notice("未能启用登录界面键鼠，请检查 Windows 提示后重试");
                desk?.RefreshState();
            }));
        });
    }
    // Resume a paused installation without another UAC prompt.
    internal void ResumeLoginInput(){
        if(loginBusy||LoginPackage.Busy||!LoginPackage.Installed)return;
        try{if(File.Exists(LoginPackage.DisabledPath))File.Delete(LoginPackage.DisabledPath);}catch{}
        if(File.Exists(LoginPackage.DisabledPath)){Notice("无法恢复登录界面键鼠，请检查本地设置文件");return;}
        ApplyLoginPreference(true);
        Notice("已重新启用。锁屏和开机后可从已配对 Mac 碰边输入。");
        desk?.RefreshState();
    }
    internal void DisableLoginInput(){
        if(loginBusy||LoginPackage.Busy||!LoginPackage.Installed)return;
        try{
            Directory.CreateDirectory(Engine.Folder);
            using var file=new FileStream(LoginPackage.DisabledPath,FileMode.Create,FileAccess.Write,FileShare.Read);
            file.WriteByte((byte)'\n');
        }catch{Notice("无法保存登录界面设置");return;}
        ApplyLoginPreference(false);
        Notice("已暂停登录界面键鼠，可随时重新启用");
        desk?.RefreshState();
    }
    internal void RemoveLoginInput(){
        if(loginBusy||LoginPackage.Busy)return;
        loginBusy=true;Notice("正在等待 Windows 确认…");desk?.RefreshState();
        _=Task.Run(()=>{
            LoginChange change;
            try{change=LoginPackage.Remove();}catch{change=LoginChange.Failed;}
            if(change==LoginChange.Done){
                try{Directory.CreateDirectory(Engine.Folder);File.WriteAllText(LoginPackage.DisabledPath,"\n");}catch{}
            }
            Dispatcher.BeginInvoke(new Action(()=>{
                loginBusy=false;
                if(closing)return;
                if(change==LoginChange.Done){ApplyLoginPreference(false);Notice("已移除登录界面键鼠服务");}
                else if(change==LoginChange.Cancelled)Notice("已取消，登录服务未更改");
                else Notice("未能移除登录服务，请检查 Windows 提示后重试");
                desk?.RefreshState();
            }));
        });
    }
    // The preference file is authoritative; Input re-reads it and updates the
    // core (windows_login / windows_login_ready) and its login proxy.
    internal void ApplyLoginPreference(bool enabled){
        if(closing)return;
        try{Core.Send(new{op="windows_login",enabled});}catch{}
        try{Input.RefreshLoginFeature();}catch{}
        Refresh();
    }
    void BuildMenu(Forms.ContextMenuStrip menu){
        menu.Items.Clear();
        menu.Items.Add("屏间 · "+State.S("status")).Enabled=false;
        menu.Items.Add("打开屏间",null,(_,_)=>Open());
        if(Input.AdminEnabled){
            string title=Input.AdminPending?Input.AdminLabel:Input.AdminContinuous?"关闭管理员窗口控制":Input.AdminActive?"结束本次控制":"控制管理员窗口…";
            menu.Items.Add(title,null,(_,_)=>{if(Input.AdminActive)Input.StopAdmin();else{Open();desk?.Navigate(1);}}).Enabled=!Input.AdminPending;
        }
        bool login=LoginEnabled;
        var startup=new Forms.ToolStripMenuItem(login&&StartupDisabled?"登录自启（Windows 已禁用）":"登录后在托盘运行"){Checked=login};
        startup.Click+=(_,_)=>SetLogin(!login);
        menu.Items.Add(startup);
        menu.Items.Add(State.B("active")?"暂停共享":"恢复共享",null,(_,_)=>Toggle());
        if(State.B("source")&&Map.B("mouse")){
            var locked=State.B("cursor_locked");
            menu.Items.Add((locked?"解除光标锁定":"锁定在当前设备")+(Prefs.B("scroll_lock")?"    Scroll Lock":""),null,
                (_,_)=>Command(new{op="cursor_lock",enabled=!locked}));
        }
        menu.Items.Add("鼠标与快捷键",null,(_,_)=>{Open();desk?.Navigate(4);});
        foreach(var peer in Peers.Where(d=>d.B("can_wake"))){
            var target=peer.S("id");
            menu.Items.Add("点亮 "+peer.S("name"),null,(_,_)=>Command(new{op="wake_display",id=target}));
        }
        menu.Items.Add("添加设备…",null,(_,_)=>Pair());
        if(Prefs.B("clipboard"))foreach(var d in Peers.Where(p=>p.B("ready")&&p.O("info").B("clipboard"))){
            var id=d.S("id");menu.Items.Add("发送剪贴板到 "+d.S("name"),null,(_,_)=>Command(new{op="read",to=id}));
        }
        menu.Items.Add(WaitingFiles>0?$"查看待接收文件（{WaitingFiles}）":"文件传输",null,(_,_)=>{Open();desk?.Navigate(2);});
        foreach(var j in State.A("transfers").Where(j=>j.S("type")=="files"&&j.S("direction")=="in"&&!j.B("started"))){
            var id=j.S("id");menu.Items.Add("粘贴 "+j.S("name")+" 到…",null,(_,_)=>Board.Choose(id));
        }
        menu.Items.Add("打开接收文件夹",null,(_,_)=>OpenInbox());
        menu.Items.Add(new Forms.ToolStripSeparator());menu.Items.Add("退出屏间",null,(_,_)=>Shutdown());
    }
    bool ReceiveExplorer(ExplorerSend.Request request){
        if(closing)return false;
        if(request.Ticket==null)return ChooseFromMenu(request.Files);
        SendFromMenu(request.Ticket,request.Files);
        return true;
    }
    // Old generic shortcut or cold start. A small native cursor menu is the
    // only fallback. Never auto-select a sole device or open the main window.
    bool ChooseFromMenu(string[] files){
        if(closing||sendMenu!=null)return false;
        var menu=sendMenu=new Forms.ContextMenuStrip{ShowImageMargin=false};
        void Populate(){
            menu.Items.Clear();
            foreach(var target in State.A("file_targets")){
                string ticket=target.S("ticket");
                menu.Items.Add(target.S("label").Replace("&","&&"),null,(_,_)=>SendFromMenu(ticket,files));
            }
        }
        Populate();
        if(menu.Items.Count==0){
            menu.Items.Add("等待在线设备…").Enabled=false;
            // A single event subscription while open, no refresh timer.
            void Joined(){
                if(!State.A("file_targets").Any())return;
                fileTargetsChanged-=Joined;
                if(sendMenu==menu)Populate();
            }
            fileTargetsChanged+=Joined;
            menu.Closed+=(_,_)=>fileTargetsChanged-=Joined;
        }
        menu.Closed+=(_,_)=>{sendMenu=null;Dispatcher.BeginInvoke(menu.Dispose);};
        menu.Show(Forms.Cursor.Position);
        return true;
    }
    event Action? fileTargetsChanged;
    void SendFromMenu(string ticket,string[] paths)=>PrepareFiles(new{op="send_to",ticket,paths});
    bool PrepareFiles(object request){
        if(closing)return false;
        var pending=fileReader.TryRead(()=>Core.Send(request));
        if(pending==null){Notice("发送失败，已有多项文件正在准备");return false;}
        _=Report();
        return true;
        async Task Report(){
            JsonObject result;
            try{result=await pending;}
            catch(Exception){result=new JsonObject{{"error","未能读取所选文件，请稍后重试。"}};}
            if(closing||result.B("ok"))return;
            string message=result.S("error","未发送，请重新选择文件和设备。");
            if(desk?.IsActive==true)desk.Status(message);
            else tray?.ShowBalloonTip(2400,"屏间 · 未发送",message,Forms.ToolTipIcon.Warning);
        }
        // Successful offers arrive via the existing transfer-state notification.
    }
    internal void Open(){
        if(desk==null){desk=new DeskWindow(this);desk.Closed+=(_,_)=>desk=null;}
        desk.Show();if(desk.WindowState==WindowState.Minimized)desk.WindowState=WindowState.Normal;desk.Activate();
    }
    internal void Pair(){
        if(pairing==null){
            Core.Send(new{op="pairing",enabled=true});
            pairing=new PairWindow(this);
            pairing.Closed+=(_,_)=>{pairing=null;connection?.Dismiss();if(!closing)Command(new{op="pairing",enabled=false});};
        }
        pairing.Show();pairing.Activate();
    }
    void ThemeChanged(object? sender,UserPreferenceChangedEventArgs e){
        Dispatcher.BeginInvoke(()=>{
            if(closing)return;
            bool before=UI.Dark;UI.ThemeChanged();
            if(before==UI.Dark)return;
            if(desk!=null){UI.ApplyFrame(desk);desk.RefreshState();}
        });
    }
    void DisplayChanged(object? _,EventArgs args)=>Dispatcher.BeginInvoke(()=>{screenChange.Stop();screenChange.Start();});
    void PowerChanged(object? _,PowerModeChangedEventArgs args){
        if(args.Mode==PowerModes.Resume)Dispatcher.BeginInvoke(Input.RestoreAdmin,DispatcherPriority.ApplicationIdle);
        if(args.Mode is PowerModes.Suspend or PowerModes.Resume)Dispatcher.BeginInvoke(()=>Command(new{op="suspend",enabled=args.Mode==PowerModes.Suspend}));
    }
    internal void Notice(string text){
        if(closing||string.IsNullOrWhiteSpace(text))return;
        if(pairing!=null)pairing.Status(text);else if(desk!=null)desk.Status(text);
        else if(tray!=null&&text.Contains("失败"))tray.ShowBalloonTip(2800,"屏间",text,Forms.ToolTipIcon.Info);
    }
    Process? beacon;
    internal void Advertise(){
        if(beacon!=null&&!beacon.HasExited){Notice("已开启临时发现，请在平板上选择快速关联");return;}
        try{
            beacon?.Dispose();
            var p=new Process{StartInfo=new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"ScreenWeave.Bluetooth.exe")){UseShellExecute=false},EnableRaisingEvents=true};
            p.Exited+=(_,_)=>Dispatcher.BeginInvoke(()=>{
                if(!closing&&p==beacon)Notice(p.ExitCode==0?"临时发现已结束":"蓝牙广播失败，请打开蓝牙或在平板上按名称选择。");
            });
            if(!p.Start()){p.Dispose();throw new InvalidOperationException();}
            beacon=p;
            Notice("蓝牙发现开启 2 分钟。在平板的设备与权限中展开更多设置，选择系统设备关联。");
        }catch{Notice("蓝牙发现失败，请使用系统蓝牙设置。");}
    }
    internal void OpenInbox(){
        try{string path=Prefs.S("inbox");Directory.CreateDirectory(path);Process.Start(new ProcessStartInfo(path){UseShellExecute=true});}catch(Exception ex){Notice(ex.Message);}
    }
    internal bool SendFiles(string to,string mode,string epoch,string[] paths){
        if(closing||paths.Length is 0 or >128||mode is not ("inbox" or "drop"))return false;
        if(epoch.Length==0||Map.S("epoch")!=epoch){Notice("连接已变化，请重新选择设备。");return false;}
        return PrepareFiles(new{op="share",to,type=mode,manual=true,paths,epoch});
    }
    internal void Command(object data){
        if(closing)return;
        var r=Core.Send(data);Refresh();if(r.S("error").Length>0)Notice(r.S("error"));
    }
    internal void Pref(string k,object val)=>Command(new{op="prefs",values=new Dictionary<string,object>{{k,val}}});
    internal void Group(string k,object val)=>Command(new Dictionary<string,object>{{"op","layout"},{k,val}});
    internal void Toggle(){
        if(!Leader&&Map.B("paused")&&!State.B("halted")){Notice("请在主设备恢复全局共享");return;}
        Command(new{op="pause",paused=State.B("active")});
    }
    void ProcessEvent(JsonObject e){
        if(closing)return;
        var kind=e.S("kind");
        if(Input.SessionBlocked&&EventDelivery.SessionEvent(kind)){
            ClipboardBridge.DiscardImage(e);
            return;
        }
        switch(kind){
            case "progress":
                string job=e.S("id");double bytes=e.D("bytes");
                var active=State.A("transfers").FirstOrDefault(t=>t.S("id")==job&&t.B("started"));
                if(active!=null){active["bytes"]=bytes;desk?.Progress(job,bytes);}
                break;
            case "changed":Refresh();break;
            case "agent_scan":AgentAccess.Scan(Core,e);break;
            case "release":State["remote"]=false;break;
            case "focus":
                State["remote"]=e.B("remote");State["focus"]=e.S("to");
                if(e.B("remote") && Peers.Any(d=>d.S("id")==e.S("to")&&d.O("info").B("locked")&&d.O("info").S("login_session").Length>0))
                    if(Peers.Any(d=>d.S("id")==e.S("to")&&d.S("os")=="Android"))
                        tray?.ShowBalloonTip(2500,"屏间 · 平板已锁屏","仅鼠标可用。按住左键上滑，手动操作系统界面。Ctrl + Alt + Esc 收回控制。",Forms.ToolTipIcon.Info);
                    else tray?.ShowBalloonTip(2500,"屏间 · Mac 已锁屏","请先确认 Mac 上的指针能移动，再手动输入。Ctrl + Alt + Esc 可收回控制。",Forms.ToolTipIcon.Info);
                break;
            case "invalidate":Board.Invalidate(e.B("clipboard_only"));break;
            case "identify":Displays.Identify(State);break;
            case "read_clipboard":Board.Read(e);break;
            case "confirm_file":Board.ConfirmFile(e.S("id"));break;
            case "clip_begin":Board.BeginImage(e);break;
            case "clip_text":case "clip_image":Board.Receive(e);break;
            case "clip_files":Board.Offer(e);Refresh();break;
            case "file_request":
                Refresh();
                if(WaitingFiles>0)tray?.ShowBalloonTip(3500,"屏间 · 有文件待接收","打开「文件传输」查看文件并决定是否接收。",Forms.ToolTipIcon.Info);
                break;
            case "received":Notice($"已接收 {e.Strings("paths").Count()} 项");break;
            case "overrun":Command(new{op="pause",paused=true});break;
        }
    }
    void Capture(bool enabled){
        if(enabled){cover??=new IdleCursor();cover.Place();}
        else{cover?.Close();cover=null;}
    }
    void Refresh(){
        int sessionRevision=Input.SessionRevision;
        State=Core.Send(new{op="state"});shortcuts?.Update(State);fileTargetsChanged?.Invoke();Board.UpdateSession(State);Board.Prune(State);Input.Update(State,sessionRevision);
        if(tray!=null)tray.Text="屏间 · "+(WaitingFiles>0?$"{WaitingFiles} 个文件请求待接收":State.A("transfers").Any(t=>t.S("direction")=="out"&&t.S("type")=="inbox")?"正在发送或等待接收":State.B("cursor_locked")?"光标已锁定":State.S("status"));
        if(State.A("pending").Any()&&pairing==null)Pair();
        pairing?.RefreshPeers();desk?.RefreshState();
        if(lastNote!=State.S("message")){lastNote=State.S("message");Notice(lastNote);}
    }
    void Cleanup(){
        if(closing)return;closing=true;localUpdate?.Dispose();
        SystemEvents.UserPreferenceChanged-=ThemeChanged;
        SystemEvents.DisplaySettingsChanged-=DisplayChanged;SystemEvents.PowerModeChanged-=PowerChanged;
        if(beacon!=null){try{if(!beacon.HasExited)beacon.Kill();}catch{}beacon.Dispose();beacon=null;}
        sendMenu?.Dispose();screenChange.Stop();connection?.Dispose();Input?.Dispose();shortcuts?.Dispose();Core?.Dispose();if(tray!=null){tray.Visible=false;tray.Dispose();}
    }
    protected override void OnExit(ExitEventArgs e){Cleanup();base.OnExit(e);}
}
