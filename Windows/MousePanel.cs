using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Shapes;
using System.Collections.Generic;
using static ScreenWeave.UI;

namespace ScreenWeave;
sealed partial class DeskWindow {
    string? selectedMouse;
    MouseProfiles? example;
    DispatcherTimer? mouseTimer;
    bool localTab;
    void StopMousePanel(){
        if(app.Input?.Profiles is {} p)p.Probe=false;
        mouseTimer?.Stop();mouseTimer=null;
        example?.Dispose();example=null;
    }
    static Canvas MouseSketch(){
        var c=new Canvas{Width=141,Height=115,Margin=new(0,0,4,0)};
        void Path(string figure,Brush? fill,Brush? stroke=null,double size=1.3){
            c.Children.Add(new Path{Data=Geometry.Parse(figure),Fill=fill,Stroke=stroke,StrokeThickness=size,
                StrokeLineJoin=PenLineJoin.Round,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round});
        }
        var shell=new LinearGradientBrush(UI.Dark?Color.FromRgb(82,89,105):Color.FromRgb(242,245,250),UI.Dark?Color.FromRgb(47,52,64):Color.FromRgb(211,220,232),36);
        Path("M 79 7 C 111 7 119 36 115 73 Q 112 107 76 108 Q 40 109 22 92 C 14 84 26 77 29 65 L 35 36 Q 44 6 79 7 Z",shell,UI.Line);
        Path("M 77 9 L 77 44 M 42 51 Q 75 41 114 52 M 42 53 Q 35 82 21 87",null,UI.Dark?B("#939EAD"):B("#AAB6C8"));
        Path("M 76 17 Q 72 17 72 22 L 72 35 Q 72 39 76 39 Q 81 39 81 35 L 81 21 Q 81 17 76 17",Muted);
        Path("M 74 23 L 79 23 M 74 27 L 79 27 M 74 31 L 79 31",null,Tile,1);
        Path("M 36 39 L 32 52",null,Good,6);Path("M 29 60 L 27 67 M 25 72 L 22 78",null,Fill,5);
        Path("M 33 90 Q 39 94 47 95",null,Muted,3);
        return c;
    }
    void MousePanel(StackPanel stack){
        mouseTimer?.Stop();
        var mouse=app.Input?.Profiles;
        if(mouse==null){example??=new MouseProfiles(System.IO.Path.GetTempPath());example.Example();mouse=example;}
        string id=selectedMouse??mouse.Master??mouse.Active;
        var pref=mouse.For(id);
        bool master=id==mouse.Master;
        void Save(){
            if(example==null&&!mouse.Save()){Status("已应用本次调整，但未能保存到本机");return;}
            Status("已保存到这只鼠标");RefreshState();
        }
        var choices=mouse.Ids.Select(key=>(mouse.Label(key)+(key==mouse.Active?"  ·  使用中":""),(Action)(()=>{selectedMouse=key;RefreshState();})));
        var header=Stack();
        var device=Stack();device.Children.Add(Text(mouse.Label(id),18,Ink,true));
        var status=Text(master&&pref.Direct?mouse.MasterStatus:
            mouse.WaitingForMouse(id)?"等待鼠标响应 · 移动后自动重试":"标准鼠标 · 系统输入",
            12,master&&pref.Direct?Good:Muted);
        status.Margin=new(0,3,0,6);device.Children.Add(status);
        var recent=Text(mouse.Recent,14,Accent,true);device.Children.Add(recent);
        var counters=Text(master?mouse.Totals:mouse.Summary,12,Muted);counters.Margin=new(0,5,0,0);device.Children.Add(counters);
        device.VerticalAlignment=VerticalAlignment.Center;
        var tools=Stack();tools.HorizontalAlignment=HorizontalAlignment.Right;
        tools.Children.Add(Menu("切换鼠标",choices));
        var test=UI.Button(mouse.Probe?"结束测试":"测试按键",()=>{mouse.Probe=!mouse.Probe;RefreshState();},mouse.Probe,true);
        test.Margin=new(0,9,0,0);tools.Children.Add(test);
        var hero=new DockPanel{Margin=new(9,10,17,10)};
        var outline=MouseSketch();DockPanel.SetDock(outline,Dock.Left);hero.Children.Add(outline);
        hero.Children.Add(Split(device,tools));header.Children.Add(hero);
        if(mouse.Probe){
            var hint=Hint("正在测试本机按键。按侧键或做拇指托手势只显示识别结果，切到其他窗口时自动结束。");
            hint.Margin=new(20,0,16,13);header.Children.Add(hint);
        }
        if(!app.State.B("can_capture")&&example==null)header.Children.Add(Row("当前没有接管鼠标","请开启共享，将这台电脑设为键鼠来源，再连接允许被控制的设备。",UI.Button("屏幕排列",()=>Navigate(0),false,true),"\uE7F4","#C58C28",true));
        stack.Children.Add(Card(header));
        var box=Stack();
        var tabs=Stack(true);
        foreach(var value in new[]{false,true}){
            var btn=UI.Button(value?"在本机":"跨设备",()=>{localTab=value;RefreshState();},localTab==value,true);
            btn.Margin=new(0,0,5,0);tabs.Children.Add(btn);
        }
        var presets=Menu("套用方案",new (string,Action)[]{
            ("前键复制，后键粘贴 · 两端",()=>{pref.Editing();Save();}),
            ("前进和返回 · 两端",()=>{pref.Front=pref.LocalFront=12;pref.Back=pref.LocalBack=11;pref.Local=true;Save();}),
            ("对调前后侧键",()=>{if(localTab)(pref.LocalFront,pref.LocalBack)=(pref.LocalBack,pref.LocalFront);else(pref.Front,pref.Back)=(pref.Back,pref.Front);Save();}),
            ("恢复系统动作",()=>{pref.Local=false;pref.Front=pref.Back=pref.LocalFront=pref.LocalBack=0;pref.Gestures=false;pref.Direct=false;Save();})
        });
        var line=Split(tabs,presets);line.Margin=new(16,13,16,12);box.Children.Add(line);
        void Assign(StackPanel group,string title,int action,Action<int> apply,string tip="",string icon="\uE8A7"){
            void Set(int value){apply(value);Save();}
            var menu=MouseProfiles.Actions.Select((s,i)=>(s,(Action)(()=>Set(i)))).ToList();
            menu.Insert(0,("录制快捷键…",()=>Shortcut.Record(this,Set)));
            var buttons=Stack(true);
            buttons.Children.Add(Menu(Shortcut.Label(action),menu));
            var record=UI.Button("录制",()=>Shortcut.Record(this,Set),false,true);record.Margin=new(7,0,0,0);buttons.Children.Add(record);
            group.Children.Add(Row(title,tip,buttons,icon,"#347AD8",true));
        }
        if(localTab)box.Children.Add(Row("接管本机侧键","只在本机作为键鼠来源且共享运行时生效",Toggle("接管本机侧键",pref.Local,v=>{pref.Local=v;Save();}),"\uE7F4","#7660C8",true));
        if(!localTab||pref.Local){
            Assign(box,"前侧键",localTab?pref.LocalFront:pref.Front,n=>{if(localTab)pref.LocalFront=n;else pref.Front=n;},"靠近鼠标前端");
            Assign(box,"后侧键",localTab?pref.LocalBack:pref.Back,n=>{if(localTab)pref.LocalBack=n;else pref.Back=n;},"靠近手腕");
        }
        stack.Children.Add(Card(box));
        var wheel=Stack();
        if(master){
            wheel.Children.Add(Row("直接读取鼠标","由屏间识别硬件事件，普通键盘保持原样",Toggle("直接读取鼠标",pref.Direct,v=>{pref.Direct=v;mouse.Restart();Save();}),"\uE962","#108D83"));
            if(pref.Direct){
                var speeds=new[]{25,50,75,100,125,150,200,300,400};
                var opts=speeds.Select(n=>(n+"%",(Action)(()=>{pref.ThumbSpeed=n;Save();})));
                var actions=Stack(true);actions.Children.Add(Menu(pref.ThumbSpeed+"%",opts));
                var reverse=UI.Button(pref.Reverse?"反向":"标准",()=>{pref.Reverse=!pref.Reverse;Save();},pref.Reverse,true);reverse.Margin=new(7,0,0,0);actions.Children.Add(reverse);
                wheel.Children.Add(Row("水平拇指轮","平板默认转为左右滑动，可在平板单独调节",actions,"\uE8AB","#108D83",true));
                wheel.Children.Add(Row("拇指托手势",mouse.DirectGesture?"按住拇指托，再移动鼠标":"当前鼠标没有提供方向手势",Toggle("拇指托手势",pref.Gestures,v=>{pref.Gestures=v;Save();},mouse.DirectGesture),"\uE962","#785CCF",true));
                if(pref.Gestures){
                    Assign(wheel,"单击",pref.Tap,n=>pref.Tap=n);
                    Assign(wheel,"向左",pref.Left,n=>pref.Left=n);Assign(wheel,"向右",pref.Right,n=>pref.Right=n);
                    Assign(wheel,"向上",pref.Up,n=>pref.Up=n);Assign(wheel,"向下",pref.Down,n=>pref.Down=n);
                }
            }
        }
        if(!master||!pref.Direct){
            wheel.Children.Add(Row("兼容双滚轮","转发系统水平滚动及高精度滚轮",Toggle("兼容双滚轮",pref.Wheel,v=>{pref.Wheel=v;Save();}),"\uE8AB","#168A85",master));
        }
        wheel.Children.Add(Row("兼容软件模拟的侧键","直连不可用时，跨屏转发模拟的前进、后退和复制粘贴。其他软件模拟的同类按键也可能触发。",Toggle("兼容软件模拟的侧键",pref.DriverButtons,v=>{pref.DriverButtons=v;Save();}),"\uE765","#6877BE",true));
        stack.Children.Add(Card(wheel));
        stack.Children.Add(Split(Hint("编辑动作使用目标系统的快捷键。录制的组合键按原键位发送。"),UI.Button("重新检测",()=>{mouse.Restart();selectedMouse=null;RefreshState();},false,true)));
        if(example!=null)return;
        var before=mouse.Master;
        mouseTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(160)};
        mouseTimer.Tick+=(_,_)=>{
            if(!IsVisible||page!=4){mouseTimer?.Stop();return;}
            if(before!=mouse.Master){RefreshState();return;}
            recent.Text=mouse.Recent;counters.Text=master?mouse.Totals:mouse.Summary;
        };
        mouseTimer.Start();
    }
}
