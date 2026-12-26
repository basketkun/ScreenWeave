using System;
using System.Collections.Generic;
using System.Linq;

namespace ScreenWeave;

// Resolve only the left Mac Command when its purpose is known. There is no
// timeout or background hook. Right Command always gives the native Win key.
sealed class SharedKeyboard {
    const int LeftCommand=227, LeftControl=162, LeftWin=91;
    readonly Dictionary<int,int> held=new();
    bool pending;
    internal bool Busy=>pending||held.Count!=0;
    internal bool Control=>held.ContainsValue(LeftControl)||held.ContainsValue(163);
    bool Shift=>held.ContainsKey(225)||held.ContainsKey(229);
    bool OtherModifier=>Control||held.ContainsKey(226)||held.ContainsKey(230)||held.ContainsKey(231);
    bool Edit(int vk)=>!OtherModifier&&(vk is 65 or 67 or 70 or 86 or 88 or 89 or 90 || vk==83&&!Shift);
    void Resolve(bool edit,Action<int,bool> send){
        if(!pending)return;
        pending=false;
        int vk=edit?LeftControl:LeftWin;
        held[LeftCommand]=vk;
        send(vk,true);
    }
    internal void PointerChord(Action<int,bool> send)=>Resolve(!OtherModifier,send);
    internal void CancelTap()=>pending=false;
    internal void Forget(){pending=false;held.Clear();}
    internal void Key(int code,bool down,bool adapt,Action<int,bool> send){
        if(!KeyMap.ToVk.TryGetValue(code,out int vk))return;
        if(!down){
            if(code==LeftCommand&&pending){
                // Only a real matching key-up can open Start. ReleaseAll on
                // leave, timeout, or a desktop switch must cancel the tap.
                Resolve(false,send);
            }
            if(held.Remove(code,out int old)&&!held.ContainsValue(old))send(old,false);
            return;
        }
        if(code==LeftCommand&&adapt){
            if(!held.ContainsKey(code))pending=true;
            return;
        }
        // Shift may precede either Paste as plain text or the screenshot
        // shortcut. Decide on the first non-Shift key, then keep that mapping
        // until key-up, even if settings change or a key auto-repeats.
        if(pending&&code is not (225 or 229 or LeftCommand)){
            Resolve(Edit(vk),send);
            if(!held.ContainsKey(LeftCommand))return; // a denied send reset the route
        }
        if(held.TryGetValue(code,out int repeat)){
            if(code is <224 or >231)send(repeat,true);
            return;
        }
        bool shared=held.ContainsValue(vk);
        held[code]=vk;
        if(!shared)send(vk,true);
    }
    internal void Release(Action<int,bool> send){
        pending=false;
        if(held.Count==0)return;
        // Dictionary slots can be reused after key-up. Release normal
        // keys before their modifiers regardless of insertion order.
        var released=held.Values.Distinct().OrderBy(v=>v is 91 or 92 or >=160 and <=165).ToArray();
        held.Clear();
        foreach(int vk in released)send(vk,false);
    }

    // Only record the fixed synthetic cases below. No key hook, injection,
    // network, clipboard or real user input is involved in a build check.
    internal static bool SelfTest(){
        var route=new SharedKeyboard();
        var events=new List<int>();
        void Send(int v,bool down)=>events.Add(down?v:-v);
        void Press(int c,bool adapt=true)=>route.Key(c,true,adapt,Send);
        void Up(int c)=>route.Key(c,false,false,Send);
        bool Is(params int[] wanted){
            bool ok=events.SequenceEqual(wanted)&&!route.Busy;
            events.Clear();
            return ok;
        }
        Press(227);route.Forget();Up(227);
        if(!Is())return false;
        Press(227);Press(6);route.Forget();Up(6);Up(227);
        if(!Is(162,67))return false;
        Press(227);
        if(!route.Busy||events.Count!=0)return false;
        Up(227);Up(227);
        if(!Is(91,-91))return false;
        Press(231);Up(231);
        if(!Is(92,-92))return false;
        Press(227);Press(6);Up(6);Press(25);Up(25);Up(227);
        if(!Is(162,67,-67,86,-86,-162))return false;
        foreach(int key in new[]{65,67,70,83,86,88,89,90,68,69,82,76,9,37,38,39,40,32}){
            int hid=KeyMap.FromVk[key];
            int mod=key is 65 or 67 or 70 or 83 or 86 or 88 or 89 or 90?162:91;
            Press(227);Press(hid);Up(hid);Up(227);
            if(!Is(mod,key,-key,-mod))return false;
        }
        Press(227);Press(225);Press(22);Up(22);Up(225);Up(227);
        if(!Is(160,91,83,-83,-160,-91))return false;
        Press(225);Press(227);Press(25);Up(25);Up(227);Up(225);
        if(!Is(160,162,86,-86,-162,-160))return false;
        Press(227);Press(227);route.Release(Send);Up(227);
        if(!Is())return false;
        Press(227);route.CancelTap();Up(227);
        if(!Is())return false;
        Press(227);route.PointerChord(Send);Up(227);
        if(!Is(162,-162))return false;
        Press(227,false);Press(6,false);Up(6);Up(227);
        if(!Is(91,67,-67,-91))return false;
        Press(231);Press(25);Up(25);Up(231);
        if(!Is(92,86,-86,-92))return false;
        Press(227);Press(6);Press(6);Press(224);Up(227);Up(6);Up(224);
        if(!Is(162,67,67,-67,-162))return false;
        for(int i=0;i<32;i++){
            Press(227);Press(25);route.Release(Send);Up(227);Up(25);
            if(!Is(162,86,-86,-162))return false;
            Press(225);Up(225);
            if(!Is(160,-160))return false;
        }
        return true;
    }
}
