using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static ScreenWeave.UI;
namespace ScreenWeave;

sealed partial class DeskWindow {
    void AddProfiles(StackPanel roles){
        var model=app.State.O("profiles");
        var origin=model.S("origin");
        var name=model.S("name");var id=model.S("active");
        var items=model.A("items").ToList();
        if(name.Length==0)name="默认排列";
        var options=items.Select(p=>((p.S("id")==id?"✓  ":"")+p.S("name"),(Action)(()=>app.Command(new{op="profile_select",origin,id=p.S("id")})))).ToList();
        void Edit(bool copy){
            var edit=new TextBox{Text=copy?"":name,MaxLength=32,FontSize=15,Padding=new(8),BorderBrush=Line,Background=Tile,Foreground=Ink,CaretBrush=Ink};
            var dialog=new Window{Title=copy?"另存排列":"重命名方案",Owner=this,Width=380,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,Background=UI.Page,FontFamily=Font};
            var content=Stack();content.Margin=new(20);
            content.Children.Add(Heading(copy?"将当前排列复制到新方案":"修改当前方案名称"));
            content.Children.Add(edit);
            var buttons=Stack(true);buttons.HorizontalAlignment=HorizontalAlignment.Right;buttons.Margin=new(0,16,0,0);
            var cancel=UI.Button("取消",dialog.Close);cancel.IsCancel=true;cancel.Margin=new(0,0,8,0);buttons.Children.Add(cancel);
            var save=UI.Button("保存",()=>{if(edit.Text.Trim().Length>0){dialog.DialogResult=true;}},true);
            save.IsDefault=true;buttons.Children.Add(save);content.Children.Add(buttons);
            dialog.Content=content;dialog.Loaded+=(_,_)=>{edit.Focus();edit.SelectAll();};
            if(dialog.ShowDialog()==true)app.Command(new{op=copy?"profile_create":"profile_rename",origin,id,name=edit.Text.Trim()});
        }
        if(items.Count<16)options.Add(("另存为…",()=>Edit(true)));
        options.Add(("重命名…",()=>Edit(false)));
        if(items.Count>1)options.Add(("删除当前方案…",()=>{
            if(MessageBox.Show(this,"删除「"+name+"」并切回第一套排列？","屏幕方案",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes)app.Command(new{op="profile_delete",origin,id});
        }));
        roles.Children.Add(Row("屏幕方案",app.DeviceName(origin)+" 提供键鼠时自动使用",Menu(name,options,app.Leader),"\uE8A9","#168675",true));
    }
}

sealed partial class PairWindow {
    void AddLinks(StackPanel footer){
        var bt=app.Bluetooth;
        void Settings(string key){
            try{Process.Start(new ProcessStartInfo("ms-settings:"+key){UseShellExecute=true});}
            catch{app.Notice("无法打开系统设置，请从开始菜单打开");}
        }
        var actions=Stack(true);
        var hotspot=Menu("临时热点",new(string,Action)[]{
            ("加入手机或平板的热点",()=>Settings("network-wifi")),
            ("在这台电脑开启移动热点",()=>Settings("network-mobilehotspot")),
            ("刷新网络地址",()=>{app.Command(new{op="network_changed"});Status("当前地址  "+string.Join("   ",app.State.Strings("addresses")));})
        });
        hotspot.Margin=new(0,0,10,0);
        actions.Children.Add(hotspot);
        var radio=Stack(true);actions.Children.Add(radio);
        void Update(){
            radio.Children.Clear();
            if(bt.Busy){
                radio.Children.Add(UI.Button("断开蓝牙",bt.Dispose));
                Status(bt.Status);
                return;
            }
            var options=new List<(string,Action)>{("等待另一台设备连接",()=>bt.Start()),("选择已配对的设备…",Choose),("打开系统蓝牙设置",()=>Settings("bluetooth"))};
            radio.Children.Add(Menu("蓝牙直连",options));
        }
        async void Choose(){
            try{
                Status("正在读取系统已配对设备…");
                var paired=await System.Threading.Tasks.Task.Run(Radio.Paired);
                if(!IsVisible)return;
                if(paired.Count==0){Status("请先在系统蓝牙中完成两台设备的配对");return;}
                Status("请在另一台设备选择等待连接，再点选设备");
                var pop=new ContextMenu{PlacementTarget=radio,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom,FontFamily=Font};
                foreach(var (label,address) in paired){
                    var item=new MenuItem{Header=label,Padding=new(8,6,8,6)};
                    item.Click+=(_,_)=>bt.Start(address);pop.Items.Add(item);
                }
                pop.IsOpen=true;
            }catch{Status("系统蓝牙不可用，请检查蓝牙设置");}
        }
        bt.Changed+=Update;Closed+=(_,_)=>bt.Changed-=Update;Update();
        actions.Margin=new(0,10,0,7);
        footer.Children.Add(actions);
        footer.Children.Add(Hint("同一热点可按地址连接。蓝牙直连无需切换 Wi-Fi，请先在系统中配对。"));
    }
}
