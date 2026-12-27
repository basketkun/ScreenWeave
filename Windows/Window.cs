using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using static ScreenWeave.UI;

namespace ScreenWeave;
sealed partial class DeskWindow : Window {
    static readonly Lazy<BitmapFrame> BrandIcon=new(()=>BitmapDecoder.Create(new Uri("pack://application:,,,/app.ico"),BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad).Frames.OrderByDescending(f=>f.PixelWidth).First());
    readonly Program app;
    readonly Grid root=new();
    readonly TextBlock notice=Text("",12,Accent);
    readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(4)};
    readonly ScrollViewer scroll=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    bool showRoles,showSharing,showPrivacy,showMcp,showClip,showAgentManual,showCodex,needsUv;
    void Details(StackPanel stack,string title,bool expanded,Action toggle){
        var button=UI.Button((expanded?"⌄  ":"›  ")+title,()=>{toggle();RefreshState();},false,true);
        button.Margin=new(0,12,0,8);button.HorizontalAlignment=HorizontalAlignment.Left;
        stack.Children.Add(button);
    }
    int page;string selected="";bool dragging,blockedHint;
    internal void ExplainBlockedPointer(){
        blockedHint=true;
        Navigate(0);
    }
    // The desktop the user just tried to enter is the right place to explain
    // the obstruction. A menu or a tour of settings must never be required.
    void AdminAccess(StackPanel stack){
        var host=app.Input;
        if(host?.AdminEnabled==false||app.State.B("source")||!app.State.B("active"))return;
        if(!app.Peers.Any(d=>d.B("online")&&!d.B("temporary")&&d.S("os") is "macOS" or "Windows"))return;
        bool live=host?.AdminActive==true,waiting=host?.AdminPending==true;
        string title=live||waiting||host?.AdminSaved==true?host!.AdminLabel:blockedHint?
            "管理员窗口挡住了鼠标":"控制管理员窗口";
        string help=live?host!.AdminContinuous?"随屏间启动，退出即停。锁屏和系统确认框需在本机操作。":
            "本次退出后结束。选择持续允许，下次打开屏间会自动恢复。":
            waiting?"普通窗口仍可使用。系统提示请在这台电脑上确认。":
            host?.AdminNeedsConfirm==true?"确认新版后自动恢复。普通窗口可直接使用。":
            host?.AdminSaved==true?"可以重新连接组件，不需要重新授权。":
            "首次在本机确认，重开屏间后自动恢复。仅用于已配对电脑的键鼠。";
        stack.Children.Add(Card(Row(title,help,AdminButtons(host),"\uE72E",blockedHint&&!live?"#CB6A12":"#2465CF")));
    }
    static StackPanel AdminButtons(Input? input){
        var actions=Stack(true);
        if(input?.AdminPending==true)return actions;
        void Add(string text,Action run,bool primary=false){
            var button=UI.Button(text,run,primary,true);
            button.IsEnabled=input!=null;
            if(actions.Children.Count>0)button.Margin=new(8,0,0,0);
            actions.Children.Add(button);
        }
        if(input?.AdminContinuous==true)Add("关闭",()=>input.StopAdmin());
        else{
            if(input?.AdminActive==true)Add("结束本次",()=>input.StopAdmin());
            else Add("仅本次",()=>input?.RequestOnce());
            Add(input?.AdminNeedsConfirm==true?"重新确认":input?.AdminSaved==true?"重新连接":"持续允许",
                ()=>input?.RequestContinuous(),true);
        }
        return actions;
    }
    static readonly string[] titles={"屏幕排列","键盘与鼠标","文件传输","设备与权限","鼠标与快捷键","剪贴板","Agent"};
    static readonly string[] icons={"\uE7F4","\uE713","\uE8B7","\uE72E","\uE962","\uE77F","\uE7C9"};
    internal DeskWindow(Program owner) {
        app=owner;Title="屏间  ·  ScreenWeave";Width=994;Height=740;MinWidth=840;MinHeight=640;
        Background=UI.Page;FontFamily=Font;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        UseLayoutRounding=true;SnapsToDevicePixels=true;
        root.ColumnDefinitions.Add(new ColumnDefinition{Width=new(211)});
        root.ColumnDefinitions.Add(new ColumnDefinition{Width=new(1,GridUnitType.Star)});
        root.Background=UI.Page;Content=root;
        SourceInitialized+=(_,_)=>UI.ApplyFrame(this);
        timer.Tick+=(_,_)=>{timer.Stop();notice.Text="";};Closed+=(_,_)=>{timer.Stop();StopMousePanel();};
        Deactivated+=(_,_)=>{if(app.Input?.Profiles is {} p)p.Probe=false;};
        Activated+=(_,_)=>{if(page==4||page==1)RefreshState();};
        RefreshState();
        Loaded+=(_,_)=>StartUpdates();
        Closed+=(_,_)=>updateLife.Cancel();
    }
    public void Status(string s){notice.Text=s;timer.Stop();timer.Start();}
    readonly Dictionary<string,ProgressBar> transferBars=new();
    internal void Progress(string id,double bytes){
        if(transferBars.TryGetValue(id,out var bar))bar.Value=bytes;
    }
    internal void Navigate(int n){
        if(page==4&&n!=4)StopMousePanel();
        page=n;scroll.ScrollToTop();RefreshState();
    }
    public void RefreshState(){
        if(dragging)return;
        Background=root.Background=UI.Page;notice.Foreground=Accent;
        var prev=scroll.VerticalOffset;
        transferBars.Clear();scroll.Content=null;root.Children.Clear();
        root.Children.Add(Sidebar());
        var pane=new DockPanel{Margin=new(30,26,30,15)};Grid.SetColumn(pane,1);
        bool active=app.State.B("active");
        var head=Split(Text(titles[page],24,Ink,true),UI.Button(active?"Ⅱ  暂停共享":"▶  恢复共享",app.Toggle,!active));head.Margin=new(0,0,0,19);DockPanel.SetDock(head,Dock.Top);pane.Children.Add(head);
        if(notice.Parent is Panel parent)parent.Children.Remove(notice);
        notice.Margin=new(2,5,0,1);notice.MinHeight=21;DockPanel.SetDock(notice,Dock.Bottom);pane.Children.Add(notice);
        if(scroll.Parent is Panel old)old.Children.Remove(scroll);
        var stack=Stack();
        if(page==0&&blockedHint)AdminAccess(stack);
        UpdateBanner(stack);
        if(!app.State.B("leader_alive"))stack.Children.Add(Card(Row("主设备离线","全部共享已暂停。可在其他设备上手动指定同一台新主设备。",UI.Button("本机接任",()=>app.Command(new{op="lead",id=app.Me})),"\uE769","#E68721")));
        string request=app.State.S("request");
        if(request!=""&&app.Leader){
            var box=Stack(true);box.Children.Add(UI.Button("忽略",()=>app.Command(new{op="dismiss_request"})));box.Children.Add(UI.Button("同意",()=>app.Command(new{op="lead",id=request}),true));
            stack.Children.Add(Card(Row(app.DeviceName(request)+" 请求接任","主设备将管理所有屏幕布局。",box)));
        }
        switch(page){case 0:LayoutView(stack);break;case 1:SharingView(stack);break;case 2:FilesView(stack);break;case 3:PrivacyView(stack);break;case 4:stack.Children.Add(UI.Button("‹  键盘与鼠标",()=>Navigate(1),false,true));MousePanel(stack);break;case 5:ClipboardView(stack);break;case 6:AgentView(stack);break;}
        scroll.Content=stack;pane.Children.Add(scroll);root.Children.Add(pane);scroll.ScrollToVerticalOffset(prev);
    }
    UIElement Sidebar(){
        var col=new DockPanel{Background=Side};
        var brand=Stack(true);brand.Margin=new(19,26,12,20);
        var mark=new Image{Source=BrandIcon.Value,Width=43,Height=43,Margin=new(0,0,9,0)};
        brand.Children.Add(mark);
        var words=Stack();words.Children.Add(Text("屏间",20,Ink,true));words.Children.Add(Text("ScreenWeave",12,Muted));brand.Children.Add(words);DockPanel.SetDock(brand,Dock.Top);col.Children.Add(brand);
        var nav=Stack();nav.Margin=new(12,0,12,0);
        foreach(int i in new[]{0,1,5,2,6,3}){
            int n=i;bool sel=page==n||(page==4&&n==1);
            var button=UI.Button("",()=>Navigate(n));button.Margin=new(0,2,0,2);button.Height=39;
            button.Background=sel?Fill:Brushes.Transparent;button.Padding=new(12,5,10,5);
            var label=Stack(true);label.Width=160;
            var glyph=Text(icons[n],17,sel?Brushes.White:Accent);glyph.FontFamily=new("Segoe Fluent Icons, Segoe MDL2 Assets");glyph.Width=30;
            var title=n==2&&app.WaitingFiles>0?$"文件传输   {app.WaitingFiles}":titles[n];
            label.Children.Add(glyph);label.Children.Add(Text(title,14,sel?Brushes.White:Ink,sel));button.Content=label;
            nav.Children.Add(button);
        }
        var group=Split(Heading("我的设备"),UI.Button("＋",app.Pair,false,true));group.Margin=new(7,22,4,9);nav.Children.Add(group);
        DockPanel.SetDock(nav,Dock.Top);col.Children.Add(nav);
        var status=Split(Text("●  "+app.State.S("status"),12,app.State.B("active")?Good:Muted,true),Text(app.Devices.Count(d=>d.B("online"))+" 台",12,Muted));
        var bar=new Border{Padding=new(18,18,18,18),BorderBrush=Line,BorderThickness=new(0,1,0,0),Child=status};DockPanel.SetDock(bar,Dock.Bottom);col.Children.Add(bar);
        var peers=Stack();
        foreach(var d in app.Devices){
            var id=d.S("id");var labels=new List<string>();
            if(id==app.Me)labels.Add("本机");if(id==app.Map.S("lead"))labels.Add("主设备");if(id==app.Map.S("source"))labels.Add("键鼠来源");
            if(d.B("can_wake")){labels.Clear();labels.Add("息屏 · 点按唤醒");}
            else if(d.B("reconnecting")||d.O("info").B("screen_off")){labels.Clear();labels.Add(d.S("detail"));}
            else if(!d.B("online"))labels.Add("离线");
            if(labels.Count==0)labels.Add(Math.Max(d.O("info").A("displays").Count(),app.Map.A("screens").Count(s=>s.S("node")==id))+" 块屏幕");
            var detail=Stack();detail.Width=124;detail.Children.Add(Text(d.S("name"),13,Ink,true));detail.Children.Add(Text(string.Join(" · ",labels),11.5,Muted));
            var line=Stack(true);
            var logo=Text(UI.Icon(d.S("os")),18);logo.FontFamily=new("Segoe Fluent Icons, Segoe MDL2 Assets");logo.Width=32;line.Children.Add(logo);line.Children.Add(detail);
            line.Children.Add(Text("●",10,d.B("online")?B("#25BC69"):Muted));
            var row=UI.Button("",()=>{if(d.B("can_wake")){app.Command(new{op="wake_display",id});return;}selected=key(app.Map.A("screens").FirstOrDefault(s=>s.S("node")==id));Navigate(0);});
            row.Background=Brushes.Transparent;row.Content=line;row.Margin=new(2,3,2,3);peers.Children.Add(row);
        }
        col.Children.Add(new ScrollViewer{Content=peers,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});return col;
    }
    static string key(JsonObject? s)=>s.S("node")+"/"+s.S("id");
    void LayoutView(StackPanel stack){
        var screens=app.Map.A("screens").ToList();
        var tools=Stack(true);
        if(app.State.B("can_undo")){var undo=UI.Button("撤销",()=>app.Command(new{op="undo_layout"}),false,true);undo.Margin=new(0,0,8,0);tools.Children.Add(undo);}
        tools.Children.Add(UI.Button("识别屏幕",()=>app.Command(new{op="identify"}),false,true));
        var reset=UI.Button("重新排列",()=>{if(MessageBox.Show(this,"将屏间恢复为各设备的系统排列？","重新排列",MessageBoxButton.OKCancel)==MessageBoxResult.OK)app.Command(new{op="reset_layout"});},false,true);reset.Margin=new(8,0,0,0);tools.Children.Add(reset);tools.IsEnabled=app.Leader;
        var title=Split(Text($"{app.Devices.Count(d=>d.B("online"))} 台设备 · {screens.Count} 块屏幕",13.5,Muted,true),tools);title.Margin=new(1,0,1,13);stack.Children.Add(title);
        var canvas=new Canvas{Height=296,Background=GridBrush(),ClipToBounds=true};stack.Children.Add(Card(canvas,0,10));
        canvas.SizeChanged+=(_,_)=>PaintMap(canvas,screens);
        if(!blockedHint)AdminAccess(stack);
        var current=screens.FirstOrDefault(s=>key(s)==selected);
        if(current!=null){
            var desc=app.Display(current);string extra=desc.Strings("mirrors").Any()?" · 含镜像屏":"";
            var line=Split(Text(desc.S("name",app.DeviceName(current.S("node"))),13,Ink,true),
                Text($"{current.I("w")} × {current.I("h")}   ·   {desc.D("scale"):P0}   ·   {desc.I("rotation")}°"+extra,12,Muted));
            stack.Children.Add(line);
            if(desc.B("ambiguous"))stack.Children.Add(Hint("同型号屏幕，请通过编号核对位置。"));
        }else stack.Children.Add(Hint(app.Leader?"拖动每块屏幕调整位置。边缘相接处可以穿屏。":"只有主设备可以编辑布局。"));
        if(!app.State.B("connected"))stack.Children.Add(Text("部分屏幕没有相接，请将边缘靠齐。",12,B("#B06406")));
        if(app.Peers.Any()){
            string origin=app.Map.S("source");
            if(origin=="")origin=app.Map.S("lead");
            Details(stack,"键鼠来源 · "+app.DeviceName(origin)+"    屏幕方案 · "+app.State.O("profiles").S("name","默认排列"),showRoles,()=>showRoles=!showRoles);
            if(showRoles){
                var roles=Stack();
                var live=app.Devices.Where(d=>d.B("online")).ToList();
                var leaderMenu=Menu(app.DeviceName(app.Map.S("lead")),live.Select(d=>(d.S("name"),(Action)(()=>app.Command(new{op="lead",id=d.S("id")})))));
                roles.Children.Add(Row("主设备","管理所有设备的屏幕位置",leaderMenu));
                var src=app.Map.S("source");
                var opts=new List<(string,Action)>{("跟随主设备",()=>app.Group("source",""))};
                opts.AddRange(live.Select(d=>(d.S("name"),(Action)(()=>app.Group("source",d.S("id"))))));
                roles.Children.Add(Row("键鼠来源","实体键盘和鼠标所连接的设备",Menu(src==""?"跟随主设备":app.DeviceName(src),opts,app.Leader),"\uE765","#625CD9",true));
                AddProfiles(roles);
                var card=Card(roles);card.Margin=new(0,18,0,14);stack.Children.Add(card);
            }
        }
        if(!app.Peers.Any())stack.Children.Add(Split(Hint("在另一台设备上打开屏间，核对配对码后连接。"),UI.Button("＋  添加设备",app.Pair,true)));
    }
    static Brush GridBrush(){
        var d=new GeometryDrawing(UI.Dot,null,new EllipseGeometry(new Point(8,8),1,1));
        return new DrawingBrush(d){TileMode=TileMode.Tile,ViewportUnits=BrushMappingMode.Absolute,Viewport=new(0,0,20,20),ViewboxUnits=BrushMappingMode.Absolute,Viewbox=new(0,0,20,20)};
    }
    void PaintMap(Canvas canvas,List<JsonObject> screens){
        canvas.Children.Clear();if(screens.Count==0||canvas.ActualWidth<100)return;
        double x0=screens.Min(s=>s.D("x")),y0=screens.Min(s=>s.D("y")),width=screens.Max(s=>s.D("x")+s.D("w"))-x0,height=screens.Max(s=>s.D("y")+s.D("h"))-y0;
        double zoom=Math.Min((canvas.ActualWidth-66)/width,(canvas.ActualHeight-60)/height);
        double ox=(canvas.ActualWidth-width*zoom)/2,oy=(canvas.ActualHeight-height*zoom)/2;
        foreach(var s in screens){
            string node=s.S("node"),id=s.S("id"),os=app.Devices.FirstOrDefault(v=>v.S("id")==node).S("os");
            double x=ox+(s.D("x")-x0)*zoom+2,y=oy+(s.D("y")-y0)*zoom+2,w=Math.Max(5,s.D("w")*zoom-4),h=Math.Max(5,s.D("h")*zoom-4);
            var colors=os switch{"Android"=>("#43B6B9","#083E5B"),"macOS"=>("#4AB6F7","#1045A5"),_=>("#708DF5","#273886")};
            var layer=new Grid{ClipToBounds=true};
            var group=Stack();group.VerticalAlignment=VerticalAlignment.Center;group.HorizontalAlignment=HorizontalAlignment.Center;group.MaxWidth=Math.Max(5,w-10);
            if(h>93&&w>92){var icon=Text(UI.Icon(os),22,Brushes.White);icon.FontFamily=new("Segoe Fluent Icons, Segoe MDL2 Assets");icon.HorizontalAlignment=HorizontalAlignment.Center;icon.Margin=new(0,0,0,6);group.Children.Add(icon);}
            if(h>39&&w>80){var name=Text(app.DeviceName(node),w<150?12:14,Brushes.White,true);name.HorizontalAlignment=HorizontalAlignment.Center;group.Children.Add(name);}
            if(h>102&&w>139){var dims=Text(s.I("w")+" × "+s.I("h"),11.5,B("#DAE7FF"));dims.HorizontalAlignment=HorizontalAlignment.Center;group.Children.Add(dims);}
            layer.Children.Add(group);
            var num=Text((screens.IndexOf(s)+1).ToString(),11,Brushes.White,true);num.HorizontalAlignment=HorizontalAlignment.Center;
            layer.Children.Add(new Border{Child=num,Background=B("#34000000"),CornerRadius=new(14),Width=21,Height=21,HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,Margin=new(7)});
            var tile=new Border{Child=layer,CornerRadius=new(13),Width=w,Height=h,Background=new LinearGradientBrush((Color)ColorConverter.ConvertFromString(colors.Item1),(Color)ColorConverter.ConvertFromString(colors.Item2),57),
                BorderBrush=key(s)==selected?Accent:Brushes.Transparent,BorderThickness=new(key(s)==selected?2:0),Cursor=app.Leader?Cursors.SizeAll:Cursors.Arrow};
            Canvas.SetLeft(tile,x);Canvas.SetTop(tile,y);canvas.Children.Add(tile);
            Point start=new();bool held=false;
            tile.MouseLeftButtonDown+=(_,e)=>{
                selected=key(s);
                if(!app.Leader||!tile.CaptureMouse()){RefreshState();return;}
                start=e.GetPosition(canvas);held=true;dragging=true;Panel.SetZIndex(tile,10);
            };
            tile.MouseMove+=(_,e)=>{if(held&&app.Leader){var delta=e.GetPosition(canvas)-start;Canvas.SetLeft(tile,x+delta.X);Canvas.SetTop(tile,y+delta.Y);}};
            tile.MouseLeftButtonUp+=(_,e)=>{
                if(!held)return;var dp=e.GetPosition(canvas)-start;held=false;dragging=false;tile.ReleaseMouseCapture();
                if(app.Leader&&dp.Length>3)app.Command(new{op="place",node,id,x=s.I("x")+(int)Math.Round(dp.X/zoom),y=s.I("y")+(int)Math.Round(dp.Y/zoom),snap=(int)Math.Round(16/zoom)});
                else RefreshState();
            };
            tile.LostMouseCapture+=(_,_)=>{if(held){held=false;dragging=false;RefreshState();}};
        }
    }
    public static int Preview(string path){
        try{
            var p=new Program();var s=new JsonArray();var devices=new JsonArray();
            foreach(var d in new[]{("win","电脑 A","Windows"),("mac","电脑 B","macOS"),("tab","平板 C","Android")}){
                if(d.Item1!="win")devices.Add(new JsonObject{{"id",d.Item1},{"name",d.Item2},{"os",d.Item3},{"online",true},{"ready",true},{"file_send",d.Item1=="mac"?"inbox":"drop"},{"file_folders",d.Item1=="mac"},{"file_direct_note",""},{"agent_ready",true},{"agent_allowed",true},{"info",new JsonObject{{"file_inbox",d.Item1=="mac"},{"clipboard",true},{"drop",true},{"control",true},{"agent",true}}}});
            }
            foreach(var r in new[]{("win","1",0,900,1728,1080),("mac","1",1728,900,1920,1080),("win","2",3648,900,1440,1080),("tab","1",2030,0,1440,900)}){
                s.Add(new JsonObject{{"node",r.Item1},{"id",r.Item2},{"x",r.Item3},{"y",r.Item4},{"w",r.Item5},{"h",r.Item6}});
            }
            p.State=new JsonObject{{"id","win"},{"name","电脑 A"},{"os","Windows"},{"active",true},{"is_leader",true},{"leader_alive",true},{"connected",true},{"status","共享中"},{"devices",devices},
                {"layout",new JsonObject{{"lead","win"},{"source","mac"},{"keys",true},{"mouse",true},{"screens",s}}},
                {"profiles",new JsonObject{{"origin","mac"},{"active","office"},{"name","示例方案"},{"items",new JsonArray(new JsonObject{{"id","office"},{"name","示例方案"}})}}},
                {"prefs",new JsonObject{{"text",true},{"image",true},{"files",true},{"drop",true},{"manual_text",true},{"clipboard",true},{"adapt_keys",true},{"scroll_lock",true},{"inbox","下载 / 屏间"}}}};
            p.State["agent_local"]=true;p.State["codex"]="ready";
            p.State["codex_card"]=new JsonObject{{"title","已接入 Codex"},{"note","在 Codex 里直接说出设备和按钮。若旧对话还没看到屏间，请在 Codex 刷新 MCP 服务。"},{"action","重新检查"}};
            Directory.CreateDirectory(path);
            for(int turn=0;turn<2;turn++){
            UI.Dark=turn==1;
            var w=new DeskWindow(p);
            for(int i=0;i<titles.Length;i++){
                p.State["transfers"]=i==2?JsonNode.Parse("""[{"id":"preview","peer":"mac","type":"inbox","direction":"in","started":false,"count":2,"folders":1,"total":3145728,"name":"会议记录.pdf","items":[{"name":"会议记录.pdf","size":1048576},{"name":"设计稿","folder":{"files":3,"folders":1},"size":2097152}]}]"""):new JsonArray();
                if(p.WaitingFiles!=(i==2?1:0))throw new InvalidOperationException("file request badge");
                w.Navigate(i);var v=w.root;v.Width=960;v.Height=682;v.Measure(new Size(960,682));v.Arrange(new Rect(0,0,960,682));v.UpdateLayout();
                var bmp=new RenderTargetBitmap(960,682,96,96,PixelFormats.Pbgra32);bmp.Render(v);
                var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
                using var stream=File.Create(Path.Combine(path,(UI.Dark?"windows-dark-":"windows-")+i+".png"));png.Save(stream);
            }
            w.ExplainBlockedPointer();
            w.root.Measure(new Size(960,682));w.root.Arrange(new Rect(0,0,960,682));w.root.UpdateLayout();
            var blocked=new RenderTargetBitmap(960,682,96,96,PixelFormats.Pbgra32);
            blocked.Render(w.root);
            var frame=new PngBitmapEncoder();frame.Frames.Add(BitmapFrame.Create(blocked));
            using(var file=File.Create(Path.Combine(path,UI.Dark?"windows-dark-blocked.png":"windows-blocked.png")))frame.Save(file);
            // Losing an Agent target cannot select a different device, retain a
            // pending action, or silently fall back to the primary display.
            if(w.agentPeer!="")throw new InvalidOperationException("multiple targets auto-selected");
            w.showAgentManual=true;
            w.agentPeer="mac";w.agentQuery="Next";w.agentRequest="pending";
            devices[0]!["agent_ready"]=false;
            w.Navigate(6);
            if(w.agentPeer!="mac"||w.agentQuery!=""||w.agentRequest!="")throw new InvalidOperationException("agent fallback");
            devices[0]!["agent_ready"]=true;w.agentPanel="gone";w.agentQuery="Next";w.Navigate(6);
            if(w.agentQuery!=""||w.agentPanel!="gone")throw new InvalidOperationException("panel fallback");
            w.Close();
            }
            return 0;
        }catch(Exception ex){File.WriteAllText(path+"-error.txt",ex.ToString());return 1;}
    }
    void SharingView(StackPanel stack){
        if(!app.Leader)stack.Children.Add(Hint("键鼠共享由 "+app.DeviceName(app.Map.S("lead"))+" 管理。"));
        var input=Stack();
        input.Children.Add(Row("共享鼠标","沿相接的屏幕边缘移动",Toggle("共享鼠标",app.Map.B("mouse"),v=>app.Group("mouse",v),app.Leader),"\uE962"));
        input.Children.Add(Row("共享键盘",app.Map.B("mouse")?"键盘跟随鼠标所在的设备":"单独指定键盘的输入目标",Toggle("共享键盘",app.Map.B("keys"),v=>app.Group("keys",v),app.Leader),"\uE765","#8852D5",true));
        if(app.Map.B("keys")&&!app.Map.B("mouse")){
            string source=app.Map.S("source")==""?app.Map.S("lead"):app.Map.S("source");
            var targets=app.Devices.Where(d=>d.B("online")&&d.S("id")!=source).Select(d=>(d.S("name"),(Action)(()=>app.Group("target",d.S("id")))));
            input.Children.Add(Row("键盘发往","",Menu(app.Map.S("target")==""?"选择设备":app.DeviceName(app.Map.S("target")),targets,app.Leader),border:true));
        }
        input.Children.Add(Row("适配编辑快捷键","左 Command 搭配常用编辑键时用 Ctrl。单按打开开始菜单，右 Command 始终是 Win。",Pref("adapt_keys","快捷键"),"\uE765","#625CD9",true));
        stack.Children.Add(Card(input));
        bool login=Program.LoginEnabled;
        stack.Children.Add(Card(Row("登录后自动启动",login&&Program.StartupDisabled?"Windows 已禁用，请在系统的「启动应用」中允许屏间":"进入 Windows 桌面后在托盘运行。这个开关不控制登录界面。",
            Toggle("登录后自动启动",login,app.SetLogin),"\uE7E8","#138F81")));
        // Lock screen / sign-in screen keyboard and mouse from the paired Mac.
        bool loginInstalled=LoginPackage.Installed;
        bool loginBusy=app.LoginBusy||LoginPackage.Busy;
        bool loginPaused=LoginPackage.Disabled;
        string loginState=loginBusy?"正在等待 Windows 确认…":!loginInstalled?"使用已配对 Mac 的键鼠手动输入；首次启用一次性确认":
            loginPaused?"已暂停。服务仍已安装，重新启用无需再次确认。":"已启用，锁屏和开机后可碰边";
        var loginActions=Stack(true);
        void AddLoginAction(string caption,Action run,bool primary=false){
            var button=UI.Button(caption,run,primary,true);
            button.IsEnabled=!loginBusy;
            if(loginActions.Children.Count>0)button.Margin=new(8,0,0,0);
            loginActions.Children.Add(button);
        }
        if(!loginInstalled)AddLoginAction("启用",app.EnableLoginInput,true);
        else{
            if(loginPaused)AddLoginAction("重新启用",app.ResumeLoginInput,true);
            else AddLoginAction("停用",app.DisableLoginInput,false);
            AddLoginAction("更新",app.EnableLoginInput,!loginPaused);
            AddLoginAction("移除",app.RemoveLoginInput,false);
        }
        stack.Children.Add(Card(Row("锁屏和开机登录界面",loginState,loginActions,"\uE7E8","#7A4BD6")));
        var admin=Stack();
        var inputHost=app.Input;
        bool available=inputHost?.AdminEnabled??true;
        bool pending=inputHost?.AdminPending==true;
        admin.Children.Add(Row("控制管理员窗口",inputHost?.AdminLabel??"首次在本机确认，以后随屏间自动恢复",
            Toggle("控制管理员窗口",available,v=>inputHost?.SetAdminEnabled(v),inputHost!=null),"\uE72E","#2465CF"));
        if(available&&!pending&&inputHost?.AdminContinuous!=true)
            admin.Children.Add(Row("允许已配对电脑的键鼠","只控制已登录桌面的应用。解锁和系统确认请在本机完成。",AdminButtons(inputHost),border:true));
        if(inputHost?.AdminSaved==true&&!pending)
            admin.Children.Add(Row("键鼠组件","关闭可随时恢复。移除后再次启用需重新确认。文件和 Agent 权限不变。",
                UI.Button("移除组件",inputHost.RemoveAdmin,false,true),border:true));
        stack.Children.Add(Card(admin));
        stack.Children.Add(Card(Row("受阻时切回屏间","仅在碰边时确实无法移动、且没有按住键鼠时切回。",
            Toggle("受阻时切回屏间",app.Input?.RecoveryEnabled??true,v=>{if(app.Input?.SetRecovery(v)!=true)app.Notice("无法保存指针恢复设置");RefreshState();},app.Input!=null),"\uE7C9","#138F81")));
        stack.Children.Add(Card(Row("鼠标与快捷键","设置侧键、拇指轮和拇指托手势",UI.Button("打开",()=>Navigate(4),false,true),"\uE962","#357BD7")));
        Details(stack,"切屏选项",showSharing,()=>showSharing=!showSharing);
        if(showSharing){
            stack.Children.Add(Heading("本机提供键鼠时"));
            var edges=Stack();
            Button Choice(string key,string off,string unit,params int[] options){
                string Label(int n)=>n==0?off:n+" "+unit;
                return Menu(Label(app.Prefs.I(key)),options.Select(n=>(Label(n),(Action)(()=>app.Pref(key,n)))));
            }
            edges.Children.Add(Row("切屏延迟","在相邻边缘停留，移开即取消",Choice("edge_delay_ms","立即","毫秒",0,160,320),"\uE916"));
            edges.Children.Add(Row("边角防误触","保留屏幕四角，方便操作窗口",Choice("corner_size","关闭","像素",0,16,32),"\uE7C9","#138F81",true));
            edges.Children.Add(Row("锁定在当前设备","暂停跨设备移动，紧急暂停时自动解除",
                Toggle("锁定在当前设备",app.State.B("cursor_locked"),enabled=>app.Command(new{op="cursor_lock",enabled}),app.State.B("source")&&app.Map.B("mouse")),"\uE72E","#E39223",true));
            edges.Children.Add(Row("Scroll Lock 快捷键","按一次锁定光标，再按一次解除",Pref("scroll_lock","Scroll Lock 快捷键"),"\uE765","#625CD9",true));
            stack.Children.Add(Card(edges));
        }
    }
    ToggleButton Pref(string key,string title)=>Toggle(title,app.Prefs.B(key),value=>app.Pref(key,value));
    Button ShareMenu()=>Menu("手动发送剪贴板",app.Peers.Where(d=>d.B("ready")&&d.O("info").B("clipboard")).Select(d=>(d.S("name"),(Action)(()=>app.Command(new{op="read",to=d.S("id")})))),app.Prefs.B("clipboard"));
    void ClipboardView(StackPanel stack){
        var enabled=app.Prefs.B("clipboard");
        var modes=new List<string>();
        if(app.Prefs.B("text"))modes.Add(app.Prefs.B("manual_text")?"文字（手动）":"文字");
        if(app.Prefs.B("image"))modes.Add("图片");
        if(app.Prefs.B("files"))modes.Add("文件");
        string summary=!enabled?"已关闭。单独发文件可用「文件传输」。":modes.Count==0?"请选择同步内容":string.Join("、",modes);
        stack.Children.Add(Card(Row("同步剪贴板",summary,Pref("clipboard","同步剪贴板"),"\uE77F","#138F81")));
        if(enabled)stack.Children.Add(ShareMenu());
        Details(stack,"同步内容与输入法",showClip,()=>showClip=!showClip);
        if(!showClip)return;
        var c=Stack();
        var types=Stack(true);types.Margin=new(18,14,0,12);
        foreach(var entry in new[]{("text","文字"),("image","图片"),("files","文件")}){
            var cb=new CheckBox{Content=entry.Item2,IsChecked=app.Prefs.B(entry.Item1),IsEnabled=app.Prefs.B("clipboard"),Margin=new(0,0,22,0),Foreground=Muted,FontSize=13};
            cb.Click+=(_,_)=>app.Pref(entry.Item1,cb.IsChecked==true);types.Children.Add(cb);
        }
        c.Children.Add(types);
        if(enabled&&app.Prefs.B("files")){
            var blocked=app.Peers.Where(p=>p.B("ready")&&p.S("file_paste_note")!="").Select(p=>p.S("name")+" · "+p.S("file_paste_note"));
            foreach(var reason in blocked){var hint=Hint(reason);hint.Margin=new(18,0,18,10);c.Children.Add(hint);}
        }
        c.Children.Add(Row("微信输入法兼容","手动发送文字，图片和文件仍可独立同步",Pref("manual_text","微信输入法兼容"),"\uE8D2","#1FA56E",true));
        stack.Children.Add(Card(c));
    }
    static string FileSize(double n)=>n>=1e9?$"{n/1e9:0.##} GB":n>=1e6?$"{n/1e6:0.#} MB":n>=1e3?$"{n/1e3:0.#} KB":$"{n:0} 字节";
    internal static bool AcceptsFiles(IDataObject data,DragDropEffects effects)=>
        (effects&DragDropEffects.Copy)!=0&&data.GetDataPresent(DataFormats.FileDrop);
    static bool AcceptsFiles(DragEventArgs e)=>AcceptsFiles(e.Data,e.AllowedEffects);
    void BindFiles(Border target,JsonObject peer){
        string mode=peer.S("file_send"),id=peer.S("id"),epoch=app.Map.S("epoch");
        target.AllowDrop=mode is "inbox" or "drop";
        if(!target.AllowDrop)return;
        var original=target.Background;
        target.DragOver+=(_,e)=>{
            bool allowed=AcceptsFiles(e);
            e.Effects=allowed?DragDropEffects.Copy:DragDropEffects.None;
            target.Background=allowed?AccentLight:original;
            e.Handled=true;
        };
        target.DragLeave+=(_,_)=>target.Background=original;
        target.Drop+=(_,e)=>{
            target.Background=original;
            e.Handled=true;e.Effects=DragDropEffects.None;
            try{
                if(AcceptsFiles(e)&&e.Data.GetData(DataFormats.FileDrop) is string[] paths&&app.SendFiles(id,mode,epoch,paths))
                    e.Effects=DragDropEffects.Copy;
            }catch(Exception){Status("无法读取拖入的项目，请用选择按钮重试");}
        };
    }
    void TransferRow(StackPanel stack,JsonObject job){
        string id=job.S("id"),peer=app.DeviceName(job.S("peer"));
        bool incoming=job.S("direction")=="in",waiting=Program.WaitingForFile(job),started=job.B("started");
        var actions=Stack(true);
        if(waiting)actions.Children.Add(UI.Button("接收文件",()=>app.Command(new{op="accept_file",id}),true,true));
        else if(incoming&&!started&&job.S("type")=="files")actions.Children.Add(UI.Button("粘贴到…",()=>app.Board.Choose(id),true,true));
        var cancel=UI.Button(waiting?"拒收":"取消",()=>app.Command(new{op="cancel",id}),false,true);
        cancel.Margin=new(6,0,0,0);actions.Children.Add(cancel);
        var item=Stack();
        bool preparing=job.B("preparing");
        var caption=job.B("auto_accepting")?"正在准备自动接收…":preparing?"正在读取文件夹…":waiting?$"{peer} 发来文件":!started&&job.S("type")=="inbox"?$"等待 {peer} 接收":job.S("name");
        int folders=job.I("folders"),files=job.I("count")-folders;
        var counts=folders==0?$"{files} 个文件":files==0?$"{folders} 个文件夹":$"{folders} 个文件夹、{files} 个文件";
        var detail=counts+" · "+FileSize(job.D("total"));
        detail=preparing?$"准备发往 {peer}":(!started&&!job.B("auto_accepting")&&job.S("type")=="inbox")?detail+" · 10 分钟内有效":(incoming?"来自 ":"发往 ")+peer+" · "+detail;
        item.Children.Add(Row(caption,detail,actions,incoming?"\uE896":"\uE898"));
        if(job.A("items").Any()){
            var names=Stack();
            foreach(var file in job.A("items")){
                var size=preparing?"":FileSize(file.D("size"));
                var label=file.S("name");
                if(file["folder"] is JsonObject folder){
                    label="文件夹  "+label;
                    if(!preparing)size=folder.I("files")==0&&folder.I("folders")==0?"空文件夹":$"{folder.I("files")} 个文件 · {size}";
                }
                names.Children.Add(Split(Hint(label),Hint(size)));
            }
            item.Children.Add(new ScrollViewer{Content=names,MaxHeight=108,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new(59,0,17,12)});
        }
        if(started){
            var bar=new ProgressBar{Height=5,Margin=new(16,0,16,12),Maximum=Math.Max(job.D("total"),1),Value=job.D("bytes"),Foreground=Accent};
            transferBars[id]=bar;item.Children.Add(bar);
        }
        stack.Children.Add(Card(item));
    }
    void FilesView(StackPanel stack){
        var jobs=app.State.A("transfers").ToArray();
        if(jobs.Length>0){
            stack.Children.Add(Heading(app.WaitingFiles>0?"待接收与当前传输":"当前传输"));
            foreach(var job in jobs.OrderByDescending(Program.WaitingForFile))TransferRow(stack,job);
        }
        stack.Children.Add(Heading("文件中转"));
        var recipients=Stack();
        foreach(var peer in app.Peers.OrderByDescending(d=>d.S("file_send")=="inbox").ThenByDescending(d=>d.B("ready"))){
            string mode=peer.S("file_send"),id=peer.S("id"),epoch=app.Map.S("epoch");
            bool direct=mode=="drop",available=direct||mode=="inbox";
            bool folders=mode=="inbox"&&peer.B("file_folders");
            var hint=direct?"仅文件，旧版会直接保存，无需对方确认。":!available?peer.S("file_inbox_note","请等待对方连接就绪"):
                folders?"把文件或文件夹拖到这里，对方接收后开始传输。":"可发文件。发送文件夹需更新对方的屏间。";
            var buttons=Stack(true);
            var pick=UI.Button(direct?"直接发送…":"选文件…",()=>{
                var dialog=new OpenFileDialog{Multiselect=true,DereferenceLinks=false,Title=(direct?"直接发送到 ":"发送文件给 ")+peer.S("name")};
                if(dialog.ShowDialog(this)==true)app.SendFiles(id,mode,epoch,dialog.FileNames);
            },available&&!direct,true);
            pick.IsEnabled=available;buttons.Children.Add(pick);
            if(folders){
                var choose=UI.Button("选文件夹…",()=>{
                    var dialog=new OpenFolderDialog{Multiselect=true,DereferenceLinks=false,Title="发送文件夹给 "+peer.S("name")};
                    if(dialog.ShowDialog(this)==true)app.SendFiles(id,mode,epoch,dialog.FolderNames);
                },false,true);
                choose.Margin=new(6,0,0,0);buttons.Children.Add(choose);
            }
            var row=Row(peer.S("name"),hint,buttons,UI.Icon(peer.S("os")),available?"#2974DB":"#89909C",recipients.Children.Count>0);
            row.Background=Brushes.Transparent;
            BindFiles(row,peer);recipients.Children.Add(row);
        }
        if(recipients.Children.Count==0)recipients.Children.Add(Row("添加接收设备","先配对另一台电脑，再选择文件或文件夹。",UI.Button("添加设备",app.Pair,false,true),"\uE710"));
        stack.Children.Add(Card(recipients));
        stack.Children.Add(Heading("接收设置"));
        var group=Stack();var folder=Stack(true);
        group.Children.Add(Row("自动接收文件","本机解锁时，自动保存长期配对设备发来的文件和文件夹。",
            Pref("auto_accept_files","自动接收文件"),"\uE896","#2286DD",true));
        folder.Children.Add(UI.Button("更改…",()=>{var panel=new OpenFolderDialog{Title="选择接收文件夹"};if(panel.ShowDialog(this)==true)app.Pref("inbox",panel.FolderName);},false,true));
        var open=UI.Button("打开",app.OpenInbox,false,true);open.Margin=new(7,0,0,0);folder.Children.Add(open);
        group.Children.Add(Row("接收文件夹",app.Prefs.S("inbox"),folder,"\uE8B7"));
        if(app.Peers.Any(d=>d.B("ready")&&!d.O("info").B("file_inbox")))
            group.Children.Add(Row("旧版直传","仅用于尚不支持接收确认的设备。开启后对方可直接发送文件。",Pref("drop","旧版直传"),"\uE7F4","#2286DD",true));
        stack.Children.Add(Card(group));
    }
    void CheckCodex(bool connect)=>app.Command(new{op="agent_setup",connect});
    void OpenUv(){
        try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://docs.astral.sh/uv/getting-started/installation/"){UseShellExecute=true});}
        catch{Status("未能打开 uv 安装指南");}
    }
    void CopyMcp(string format){
        if(app.Core==null)return;
        var result=app.Core.Send(new{op="mcp_config",format});
        needsUv=result.S("reason")=="no_uv";
        if(needsUv){RefreshState();return;}
        var text=result.S("text");
        if(!result.B("ok")||text.Length==0){Status(result.S("error","无法准备 MCP 配置"));return;}
        try{
            System.Windows.Clipboard.SetDataObject(ClipboardBridge.LocalConfiguration(text),true);
            RefreshState();
            Status(format=="vscode"?"已复制，粘贴到 VS Code 的 mcp.json":format=="entry"?"已复制 screenweave 服务条目":"已复制，粘贴到助手的 MCP 设置");
        }catch{Status("剪贴板正忙，请重新复制");}
    }
    void CodexSetup(StackPanel stack){
        Details(stack,"Codex 快捷接入",showCodex,()=>{
            showCodex=!showCodex;
            if(showCodex)CheckCodex(false);
        });
        if(!showCodex)return;
        var card=app.State.O("codex_card");
        var action=card.S("action");
        var buttons=Stack(true);
        bool need=app.State.S("codex")=="no_uv";
        if(action!="")buttons.Children.Add(UI.Button(action,()=>{
            if(need)OpenUv();else CheckCodex(card.B("connect"));
        },card.B("connect"),true));
        if(need)buttons.Children.Add(UI.Button("重新检查",()=>CheckCodex(false),false,true));
        stack.Children.Add(Card(Row(card.S("title"),card.S("note"),buttons,"\uE8BD")));
    }
    void AgentView(StackPanel stack){
        bool enabled=app.State.B("agent_local");
        var peers=app.Peers.Where(d=>!d.B("temporary")).ToList();
        var ready=peers.Where(d=>d.B("agent_ready")).ToList();
        var main=Stack();
        if(!enabled){
            main.Children.Add(Row("本机接口已关闭","开启后，本机助手可操作已授权的设备。",
                UI.Button("开启接口",()=>app.Command(new{op="agent_local",enabled=true}),true,true),"\uE72E"));
        }else{
            var buttons=Stack(true);
            var copy=UI.Button("复制 MCP 配置",()=>CopyMcp("json"),true);
            copy.Margin=new(0,0,8,0);
            buttons.Children.Add(copy);
            buttons.Children.Add(UI.Menu("其他格式",new (string,Action)[]{
                ("VS Code · mcp.json",()=>CopyMcp("vscode")),
                ("仅服务条目 · command 和 args",()=>CopyMcp("entry"))
            }));
            main.Children.Add(Row("连接 AI 助手","把配置粘贴到助手的 MCP 设置，只需一次。",buttons,"\uE8BD"));
            if(needsUv)main.Children.Add(Row("需要安装 uv","安装完成后，再点一次「复制 MCP 配置」。",UI.Button("安装指南",OpenUv,false,true),"\uE946","#E39223",true));
        }
        if(enabled&&ready.Count>0){
            var unique=ready.FirstOrDefault(d=>peers.Count(p=>p.S("os")==d.S("os"))==1);
            string example=unique==null?"列出屏间可操作的设备":"帮我点 "+(unique.S("os")=="Android"?"安卓":unique.S("os"))+" 上的「下一页」";
            var prompt=Stack();prompt.Margin=new(18,3,18,16);
            prompt.Children.Add(Hint("接入后，试着对助手说"));
            prompt.Children.Add(Text("“"+example+"”",15,Ink,true));
            main.Children.Add(prompt);
        }
        stack.Children.Add(Card(main));
        if(enabled)CodexSetup(stack);
        stack.Children.Add(Heading("可以操作的设备 · "+ready.Count));
        var targets=Stack();
        if(peers.Count==0)targets.Children.Add(Row("连接一台设备","长期配对后即可在这里查看。",UI.Button("添加设备",app.Pair)));
        foreach(var d in peers){
            bool live=d.B("agent_ready");
            targets.Children.Add(Row(d.S("name"),live?d.S("os")+" · 只操作前台普通按钮":d.S("agent_note"),
                Text(live?"可操作":"暂不可用",13,live?Good:Muted),UI.Icon(d.S("os")),"#148577",targets.Children.Count>0));
        }
        stack.Children.Add(Card(targets));
        Details(stack,"在屏间里查找和点击按钮",showAgentManual,()=>showAgentManual=!showAgentManual);
        if(showAgentManual)AgentControls(stack);
        else ClearUnavailableAgentTarget();
        if(peers.Count>0){
            stack.Children.Add(Heading("允许操作本机"));
            var trusted=Stack();
            foreach(var d in peers){
                string id=d.S("id");
                trusted.Children.Add(Row(d.S("name"),d.B("agent_allowed")?"已允许读取并点击前台普通按钮":"未允许",
                    Toggle("允许此设备使用 Agent",d.B("agent_allowed"),v=>app.Command(new{op="agent_grant",id,enabled=v}),d.B("agent_allowed")||app.Prefs.B("control")),
                    UI.Icon(d.S("os")),"#148577",trusted.Children.Count>0));
            }
            stack.Children.Add(Card(trusted));
        }
        Details(stack,"接入与新设备权限",showMcp,()=>showMcp=!showMcp);
        if(showMcp){
            stack.Children.Add(Card(Row("本机 Agent 接口","供本机助手使用。关闭后仍可在屏间里操作其他设备。",Toggle("本机 Agent 接口",enabled,v=>{
                app.Command(new{op="agent_local",enabled=v});
            }))));
            stack.Children.Add(Card(Row("新配对设备允许 Agent","只影响以后的长期配对，已关闭的设备保持关闭。",Pref("agent_for_new","新配对设备允许 Agent"))));
        }
        stack.Children.Add(Hint("锁屏或暂停共享后停止。敏感操作由你完成。"));
    }
    void PrivacyView(StackPanel stack){
        ShowSoftware(stack);
        stack.Children.Add(Heading("本机权限"));
        stack.Children.Add(Card(Row("允许已配对设备控制本机","关闭后拒绝远程键鼠输入，仍可管理屏幕布局。",Pref("control","允许其他已配对设备控制本机"),"\uE72E","#E39223")));
        stack.Children.Add(Split(Heading("受信任的设备"),UI.Button("添加设备",app.Pair)));
        foreach(var d in app.Peers){
            string id=d.S("id");
            stack.Children.Add(Card(Row(d.S("name"),d.S("os")+(d.B("bluetooth")?" · 蓝牙":"")+" · "+d.S("detail",d.B("online")?"已连接":"离线"),UI.Button(d.B("temporary")?"结束临时连接":"取消配对",()=>{
                if(d.B("temporary")){app.Command(new{op="end_guest",id});return;}
                if(MessageBox.Show(this,"取消与 "+d.S("name")+" 的配对？","屏间",MessageBoxButton.YesNo)==MessageBoxResult.Yes)app.Command(new{op="forget",id});
            }),UI.Icon(d.S("os")),"#625CD9")));
        }
        Details(stack,"更多设置 · 蓝牙与地址",showPrivacy,()=>showPrivacy=!showPrivacy);
        if(showPrivacy){
            if(app.Peers.Any(d=>d.S("os")=="Android"&&d.B("online"))){
                stack.Children.Add(Card(Row("安卓系统关联","通过低功耗蓝牙临时广播 2 分钟，不包含设备名和配对码。",UI.Button("供平板发现",app.Advertise),"\uE702","#126EDB")));
            }
            stack.Children.Add(Hint("本机地址   "+string.Join("    ",app.State.Strings("addresses"))));
        }
        stack.Children.Add(Hint("锁屏、系统安全桌面和需要管理员权限的应用可能拒绝输入。此时请使用本机键鼠。"));
    }
}
sealed partial class PairWindow : Window {
    readonly Program app;readonly StackPanel peers=Stack();readonly TextBlock status=Hint("");
    readonly HashSet<string> compare=new();
    readonly Dictionary<string,string> entered=new();
    string lastList="";
    readonly TextBox address=new(){Padding=new(10,7,10,7),FontSize=14,BorderBrush=Line,Foreground=Ink,Background=Tile,CaretBrush=Ink,VerticalContentAlignment=VerticalAlignment.Center};
    internal PairWindow(Program p){
        app=p;Title="屏间 · 添加设备";Width=540;Height=Math.Min(790,SystemParameters.WorkArea.Height-24);MinWidth=490;MinHeight=540;WindowStartupLocation=WindowStartupLocation.CenterScreen;Background=UI.Page;FontFamily=Font;
        SourceInitialized+=(_,_)=>UI.ApplyFrame(this);
        var body=new DockPanel{Margin=new(23)};
        var title=Split(Text("添加设备",21,Ink,true),UI.Button("完成",Close));title.Margin=new(0,0,0,10);
        DockPanel.SetDock(title,Dock.Top);body.Children.Add(title);var note=Split(Hint("仅本次配对 · 断开或满 2 小时自动解除"),Toggle("仅本次配对",app.State.B("pair_temporary"),enabled=>app.Command(new{op="temporary",enabled})));
        note.Margin=new(0,0,0,14);DockPanel.SetDock(note,Dock.Top);body.Children.Add(note);
        if(app.State.S("pair_hint")!=""&&!app.State.B("pair_temporary")){
            var info=Hint(app.State.S("pair_hint"));DockPanel.SetDock(info,Dock.Top);body.Children.Add(info);
        }
        var footer=Stack();AddLinks(footer);footer.Children.Add(Heading("手动连接"));
        void Connect(){app.Command(new{op="connect",addr=address.Text.Trim()});}
        address.KeyDown+=(_,e)=>{if(e.Key==Key.Return)Connect();};
        footer.Children.Add(Split(address,UI.Button("连接",Connect,true)));
        var ips=Hint("本机  "+string.Join("    ",p.State.Strings("addresses")));ips.Margin=new(2,10,0,5);footer.Children.Add(ips);footer.Children.Add(status);
        DockPanel.SetDock(footer,Dock.Bottom);body.Children.Add(footer);body.Children.Add(new ScrollViewer{Content=peers,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        Content=body;RefreshPeers();
    }
    internal void Status(string message){status.Text=message;}
    internal void RefreshPeers(){
        string revision=app.State.S("pair_pin")+"#"+app.State["pending"]?.ToJsonString()+"/"+app.State["nearby"]?.ToJsonString();
        if(revision==lastList)return;lastList=revision;
        peers.Children.Clear();
        if(!app.State.A("pending").Any(p=>p.B("outbound")&&p.B("quick"))){
            var welcome=Stack();var digits=app.State.S("pair_pin");
            welcome.Children.Add(Hint("本机配对码 · 90 秒内有效"));
            welcome.Children.Add(Split(Text(digits.Length==4?string.Join(" ",digits.ToCharArray()):"已失效",32,Accent,true),UI.Button("刷新",()=>app.Command(new{op="refresh_pin"}))));
            welcome.Children.Add(Hint("在另一台设备上选择本机，输入上方四位数字。"));
            peers.Children.Add(Card(welcome,15));
        }
        foreach(var item in app.State.A("pending")){
            var card=Stack();string code=item.S("code"),id=item.S("id");
            var heading=Text(item.S("name")+(item.B("bluetooth")?" · 蓝牙":"")+(item.B("temporary")?" · 仅本次":" · 长期配对"),14,Ink,true);heading.HorizontalAlignment=HorizontalAlignment.Center;card.Children.Add(heading);
            if(item.B("quick")&&!compare.Contains(id)){
                bool busy=item.B("waiting")||item.B("checking");
                if(item.B("outbound")){
                    var edit=new TextBox{Text=entered.GetValueOrDefault(id,""),MaxLength=4,FontSize=20,Padding=new(10,5,10,5),IsEnabled=!busy,Background=Tile,Foreground=Ink,BorderBrush=Line,CaretBrush=Ink};
                    void Pair(){
                        string value=edit.Text;
                        if(busy||value.Length!=4||value.Any(c=>c<'0'||c>'9'))return;
                        entered.Remove(id);app.Command(new{op="verify_pin",id,pin=value});
                    }
                    var send=UI.Button(busy?"正在验证…":"配对",Pair,true);
                    edit.TextChanged+=(_,_)=>{entered[id]=edit.Text;send.IsEnabled=!busy&&edit.Text.Length==4&&edit.Text.All(c=>c>='0'&&c<='9');};
                    send.IsEnabled=!busy&&edit.Text.Length==4;
                    edit.PreviewTextInput+=(_,e)=>e.Handled=!e.Text.All(c=>c>='0'&&c<='9');
                    edit.KeyDown+=(_,e)=>{if(e.Key==Key.Enter)Pair();};
                    card.Children.Add(Heading("输入对方的四位码"));card.Children.Add(Split(edit,send));
                }else card.Children.Add(Hint("等待对方输入本机配对码"));
                var bar=Split(UI.Button("取消连接",()=>app.Command(new{op="reject",id}),false,true),UI.Button("改用双端核对",()=>{compare.Add(id);lastList="";RefreshPeers();},false,true));
                bar.Margin=new(0,12,0,0);card.Children.Add(bar);peers.Children.Add(Card(card,15));continue;
            }
            var pin=Text(code.Length==8?code[..4]+"  "+code[4..]:code,31,Ink,true);pin.Margin=new(0,7,0,10);pin.HorizontalAlignment=HorizontalAlignment.Center;card.Children.Add(pin);
            var actions=Stack(true);actions.HorizontalAlignment=HorizontalAlignment.Center;
            actions.Children.Add(UI.Button("拒绝",()=>app.Command(new{op="reject",id})));
            var ok=UI.Button(item.B("waiting")?"等待对方确认":"数字一致，配对",()=>app.Command(new{op="approve",id,code}),true);
            ok.IsEnabled=!item.B("waiting");ok.Margin=new(10,0,0,0);actions.Children.Add(ok);card.Children.Add(actions);
            peers.Children.Add(Card(card,16));
        }
        foreach(var d in app.State.A("nearby"))peers.Children.Add(Card(Row(d.S("name"),d.S("os"),UI.Button("连接",()=>app.Command(new{op="connect",id=d.S("id"),addr=d.S("addr")})),UI.Icon(d.S("os")))));
        if(peers.Children.Count==0){var blank=Hint("正在寻找附近的设备…");blank.HorizontalAlignment=HorizontalAlignment.Center;blank.Margin=new(0,52,0,12);peers.Children.Add(blank);}
    }
}
