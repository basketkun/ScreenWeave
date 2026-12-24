using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using static ScreenWeave.UI;

namespace ScreenWeave;

static class AgentAccess {
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
    static readonly HashSet<ControlType> Clickable=new(){ControlType.Button,ControlType.CheckBox,ControlType.RadioButton,
        ControlType.Hyperlink,ControlType.TabItem,ControlType.MenuItem,ControlType.ListItem,ControlType.SplitButton};
    static readonly string[] Restricted={"systemsettings","credential","logonui","consent","lockapp","security","wallet",
        "authenticator","password","bank","taskmgr","regedit","administrator","powershell","cmd","windowsterminal","screenweave","installer","keepass","1password"};
    static bool Invoke(AutomationElement el){
        if(el.TryGetCurrentPattern(InvokePattern.Pattern,out var act)){((InvokePattern)act).Invoke();return true;}
        if(el.TryGetCurrentPattern(SelectionItemPattern.Pattern,out var select)){((SelectionItemPattern)select).Select();return true;}
        if(el.TryGetCurrentPattern(TogglePattern.Pattern,out var toggle)){((TogglePattern)toggle).Toggle();return true;}
        return false;
    }
    internal static void Scan(Engine core,JsonObject request){
        // UI Automation belongs on an MTA worker, never on the input hook.
        var destination=request.S("panel");var job=request.S("request");
        Task.Run(()=>{
            void Deny()=>core.Send(new{op="agent_resolve",request=job,@protected=true,items=Array.Empty<object>()});
            bool resolved=false;
            try{
                var h=GetForegroundWindow();
                if(h==IntPtr.Zero||GetWindowThreadProcessId(h,out var pid)==0||pid==Environment.ProcessId){Deny();return;}
                using var process=Process.GetProcessById((int)pid);
                string exe=process.ProcessName.ToLowerInvariant();
                if(Restricted.Any(k=>exe.Contains(k))){Deny();return;}
                var monitor=Displays.Read().FirstOrDefault(d=>d.id==destination);
                if(destination!=""&&monitor==null){Deny();return;}
                var root=AutomationElement.FromHandle(h);
                var title=root.Current.Name;
                var watch=Stopwatch.StartNew();
                var queue=new Queue<AutomationElement>();
                queue.Enqueue(root);int count=1;
                var actions=new List<AutomationElement>();
                var frames=new List<System.Windows.Rect>();
                var labels=new List<string>();
                var items=new List<object>();
                var tree=TreeWalker.ControlViewWalker;
                while(queue.Count>0&&actions.Count<160&&watch.ElapsedMilliseconds<2300){
                    var node=queue.Dequeue();var state=node.Current;
                    if(state.IsOffscreen)continue;
                    if(state.IsPassword){Deny();return;}
                    if(Clickable.Contains(state.ControlType)&&state.IsEnabled){
                        var b=state.BoundingRectangle;
                        double x=b.Left+b.Width/2,y=b.Top+b.Height/2;
                        var inPanel=monitor==null||x>=monitor.x&&y>=monitor.y&&x<monitor.x+monitor.w&&y<monitor.y+monitor.h;
                        if(!b.IsEmpty&&b.Width>0&&b.Height>0&&inPanel){
                            string label=state.Name?.Trim()??"";
                            var key=pid+"/"+h+"/"+string.Join(".",node.GetRuntimeId())+"/"+b.X+"/"+b.Y;
                            if(label.Length>0&&label.Length<=80&&key.Length<=420){items.Add(new{key,label});labels.Add(label);actions.Add(node);frames.Add(b);}
                        }
                    }
                    if(count>=520)continue;
                    for(var n=tree.GetFirstChild(node);n!=null&&count<520;n=tree.GetNextSibling(n)){
                        queue.Enqueue(n);++count;
                        if(watch.ElapsedMilliseconds>=2300)break;
                    }
                }
                if(h!=GetForegroundWindow()||root.Current.Name!=title){Deny();return;}
                var result=core.Send(new{op="agent_resolve",request=job,context=title.Length>240?title.Substring(0,240):title,items,more=count>=520||queue.Count>0});
                int i=result.I("index");
                if(!result.B("ok")||i<0||i>=actions.Count)return;
                resolved=true;
                var action=actions[i];
                var now=action.Current;
                bool success=GetForegroundWindow()==h && root.Current.Name==title && now.IsEnabled && !now.IsOffscreen && !now.IsPassword &&
                    now.BoundingRectangle==frames[i] && now.Name?.Trim()==labels[i] && Clickable.Contains(now.ControlType) && Invoke(action);
                core.Send(new{op="agent_done",request=job,success});
            }catch{
                if(resolved)core.Send(new{op="agent_done",request=job,success=false});else Deny();
            }
        });
    }
}

sealed partial class DeskWindow {
    string agentPeer="",agentPanel="",agentQuery="",agentRequest="";
    void ClearUnavailableAgentTarget(){
        var peer=app.Peers.FirstOrDefault(p=>p.S("id")==agentPeer&&p.B("agent_ready"));
        if(peer==null||agentPanel!=""&&!peer.O("info").A("displays").Any(d=>d.S("id")==agentPanel)){
            agentQuery="";agentRequest="";
        }
    }
    void AgentControls(StackPanel stack){
        stack.Children.Add(Heading("操作其他设备"));
        var choices=app.Peers.Where(p=>p.B("agent_ready")).ToList();
        if(agentPeer==""&&choices.Count==1)agentPeer=choices[0].S("id");
        var target=choices.FirstOrDefault(d=>d.S("id")==agentPeer);
        var id=agentPeer;var body=Stack();
        void Select(string next,string panel){agentPeer=next;agentPanel=panel;agentRequest="";agentQuery="";RefreshState();}
        var targets=new List<(string,Action)>();
        foreach(var peer in choices){
            var ds=peer.O("info").A("displays").ToList();
            targets.Add((peer.S("name"),()=>Select(peer.S("id"),"")));
            if(ds.Count>1)foreach(var d in ds)targets.Add((peer.S("name")+" · "+d.S("name"),()=>Select(peer.S("id"),d.S("id"))));
        }
        if(target==null||agentPanel!=""&&!target.O("info").A("displays").Any(d=>d.S("id")==agentPanel)){
            agentQuery="";agentRequest="";
            string note=id!=""?"原屏幕不可用，请重新选择。":"请选择要操作的设备。";
            if(targets.Count==0)stack.Children.Add(Card(Hint("请先连接可接收键鼠的长期配对设备。"),16));
            else stack.Children.Add(Card(Row("目标屏幕",note,Menu("选择屏幕",targets),"\uE7F4","#148577")));
            return;
        }
        var displays=target.O("info").A("displays").ToList();
        var labelText=target.S("name")+(displays.Count>1?" · "+displays.FirstOrDefault(d=>d.S("id")==agentPanel).S("name","当前屏幕"):"");
        body.Children.Add(Row("目标屏幕","",targets.Count==1?Text(labelText,13,Ink):Menu(labelText,targets),"\uE7F4","#148577"));
        var result=app.State.O("agent_result");var relevant=agentRequest!=""&&result.S("request")==agentRequest && result.S("id")==id;
        bool busy=relevant&&result.B("pending");
        void Send(string action,string query){
            var r=app.Core.Send(new{op="agent_run",id,panel=agentPanel,action,query});
            agentRequest=r.S("request");
            if(r.S("error")!="")app.Notice(r.S("error"));
            RefreshState();
        }
        bool Empty()=>string.IsNullOrWhiteSpace(agentQuery);
        void Submit(){if(!busy)Send("find",agentQuery);}
        var click=UI.Button(Empty()?"查看可点击项":"查找按钮",Submit,true,true);
        click.IsEnabled=!busy;click.Margin=new(8,0,0,0);
        var exact=UI.Button("点击同名按钮",()=>Send("click",agentQuery),false,true);
        exact.IsEnabled=!busy;exact.Visibility=Empty()?Visibility.Collapsed:Visibility.Visible;
        var actions=Stack(true);actions.Children.Add(click);actions.Children.Add(exact);
        var results=Stack();
        var field=new TextBox{IsEnabled=!busy,Text=agentQuery,MaxLength=56,Padding=new(8,5,8,5),Background=Tile,Foreground=Ink,CaretBrush=Ink,FontSize=14,
            BorderBrush=Line,ToolTip="输入按钮名称，例如 下一页"};
        field.TextChanged+=(_,_)=>{agentQuery=field.Text;agentRequest="";results.Children.Clear();exact.Visibility=Empty()?Visibility.Collapsed:Visibility.Visible;click.Content=Empty()?"查看可点击项":"查找按钮";};
        field.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;Submit();}};
        var form=Split(field,actions);form.Margin=new(17,5,17,10);body.Children.Add(form);
        var reply=result.O("result");
        var tip=Hint(busy?"正在操作…":relevant?reply.S("note"):"输入控件名称，或留空查看可点击的控件。");
        if(tip.Text!=""){tip.Margin=new(17,0,17,12);results.Children.Add(tip);}
        if(relevant&&!busy&&reply["items"] is JsonArray rows){
            int index=0;
            foreach(var pair in rows.OfType<JsonArray>()){
                if(pair.Count!=2)continue;
                string key=pair[0]!.GetValue<string>(),label=pair[1]!.GetValue<string>();
                var line=Split(Text("#"+(++index)+"   "+label,13,Ink),UI.Button("点击",()=>Send("click",key),false,true));
                line.Margin=new(17,2,17,7);results.Children.Add(line);
            }
            if(reply.B("more"))results.Children.Add(Hint("还有其他控件，请输入名称缩小范围。"));
        }
        body.Children.Add(results);
        stack.Children.Add(Card(body));
    }
}
