using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using static ScreenWeave.UI;
namespace ScreenWeave;

internal static class Shortcut {
    internal static bool Valid(int n)=>n is >=0x10000 and <=0x10fff && (n&255) is >=4 and <=115 && KeyMap.ToVk.ContainsKey(n&255);
    internal static int Encode(int vk,ModifierKeys mods){
        if(!KeyMap.FromVk.TryGetValue(vk,out var hid)||hid is <4 or >115)return 0;
        int n=0x10000|hid;
        if(mods.HasFlag(ModifierKeys.Control))n|=0x100;
        if(mods.HasFlag(ModifierKeys.Shift))n|=0x200;
        if(mods.HasFlag(ModifierKeys.Alt))n|=0x400;
        if(mods.HasFlag(ModifierKeys.Windows))n|=0x800;
        return n;
    }
    internal static int[] Chord(int action){
        if(!Valid(action))return action switch{
            1=>[162,67],2=>[162,86],3=>[162,90],4=>[162,89],5=>[162,88],6=>[162,65],
            8=>[91,9],9=>[91,160,83],10=>[91,68],11=>[164,37],12=>[164,39],13=>[164,9],14=>[36],_=>[]
        };
        var list=new List<int>(5);
        if((action&0x100)!=0)list.Add(162);
        if((action&0x200)!=0)list.Add(160);
        if((action&0x400)!=0)list.Add(164);
        if((action&0x800)!=0)list.Add(91);
        list.Add(KeyMap.ToVk[action&255]);return list.ToArray();
    }
    internal static string Label(int n){
        if(!Valid(n))return MouseProfiles.Actions[MouseProfiles.Mapping.Valid(n)];
        return string.Join(" + ",Chord(n).Select(v=>v switch{
            162=>"Ctrl",160=>"Shift",164=>"Alt",91=>"Win",_=>KeyInterop.KeyFromVirtualKey(v).ToString()
        }));
    }
    internal static void Record(Window owner,Action<int> select){
        var text=Text("请按下组合键",19,Accent,true);
        var dialog=new Window{Owner=owner,WindowStartupLocation=WindowStartupLocation.CenterOwner,ResizeMode=ResizeMode.NoResize,
            Title="录制快捷键",Width=400,Height=240,Background=UI.Page,FontFamily=Font,ShowInTaskbar=false};
        int choice=0;
        var contents=Stack();contents.Margin=new(22,19,22,18);
        contents.Children.Add(Card(text,16));
        contents.Children.Add(Hint("只接收此窗口内的一组快捷键。按 Esc 取消。"));
        var save=UI.Button("应用",()=>dialog.DialogResult=true,true);save.IsEnabled=false;
        var row=Split(UI.Button("取消",()=>dialog.DialogResult=false),save);row.Margin=new(0,14,0,0);contents.Children.Add(row);
        dialog.Content=contents;
        dialog.PreviewKeyDown+=(_,e)=>{
            e.Handled=true;if(e.IsRepeat)return;
            var key=e.Key==Key.System?e.SystemKey:e.Key;
            if(key==Key.Escape){dialog.DialogResult=false;return;}
            var value=Encode(KeyInterop.VirtualKeyFromKey(key),Keyboard.Modifiers);
            if(value==0)return;
            choice=value;text.Text=Label(choice);save.IsEnabled=true;
        };
        if(dialog.ShowDialog()==true&&Valid(choice))select(choice);
    }
    internal static bool SelfTest(){
        var n=Encode(67,ModifierKeys.Control|ModifierKeys.Shift);
        return n==0x10306&&Chord(n).SequenceEqual(new[]{162,160,67})&&Chord(2).SequenceEqual(new[]{162,86})
            &&!Valid(0x11006)&&!Valid(0x100e0)&&Encode(162,ModifierKeys.None)==0;
    }
}
