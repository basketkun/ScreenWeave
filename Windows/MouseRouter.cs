using System;
using System.Collections.Generic;
using System.Windows.Threading;

namespace ScreenWeave;

// Forward the first report immediately. Consume only its matching twin.
internal sealed class WheelFilter {
    readonly List<(long ts,double delta)> hooks=new(),raw=new();
    static bool Match(List<(long ts,double delta)> samples,long now,double delta){
        samples.RemoveAll(s=>now-s.ts>36);
        var i=samples.FindIndex(s=>s.delta==delta);
        if(i<0)return false;
        samples.RemoveAt(i);return true;
    }
    static void Add(List<(long ts,double delta)> samples,long now,double d){
        if(samples.Count>=64)samples.RemoveAt(0);
        samples.Add((now,d));
    }
    internal bool Hook(long now,double delta){
        if(Match(raw,now,delta))return false;
        Add(hooks,now,delta);return true;
    }
    internal bool Raw(long now,double delta){
        if(Match(hooks,now,delta))return false;
        Add(raw,now,delta);return true;
    }
    // The driver owns default local scrolling. Never replay its HID++ mirror.
    internal static bool OwnsThumb(bool diverted,bool remote,bool probe,int speed,bool reverse)
        =>diverted&&(remote||probe||speed!=100||reverse);
    internal void Clear(){hooks.Clear();raw.Clear();}
    internal static bool SelfTest(){
        var f=new WheelFilter();
        if(!f.Hook(1,.125)||f.Raw(2,.125)||!f.Raw(4,.125)||f.Hook(5,.125))return false;
        if(!f.Raw(6,-.25)||!f.Raw(7,-.25)||!f.Hook(8,-.5)||f.Hook(9,-.25)||f.Hook(10,-.25))return false;
        if(!f.Raw(50,-.5))return false;
        f.Clear();
        if(!f.Hook(51,-.5))return false;
        for(int i=0;i<240;i++){
            double d=(i<120?1:-1)/120.0;
            if(!f.Raw(60+i,d)||f.Hook(61+i,d))return false;
        }
        return !OwnsThumb(true,false,false,100,false)&&OwnsThumb(true,true,false,100,false)
            &&OwnsThumb(true,false,true,100,false)&&OwnsThumb(true,false,false,125,false)
            &&OwnsThumb(true,false,false,100,true)&&!OwnsThumb(false,true,false,100,false);
    }
}
sealed partial class Input {
    internal MouseProfiles Profiles {get;}=new();
    readonly WheelFilter wheels=new();
    readonly HashSet<int> sideDown=new(),driverDown=new();
    bool driverCtrl,driverShift;
    System.Drawing.Rectangle bounds;
    internal void DisplaysChanged()=>loop.Run(()=>{bounds=default;checkEdge=false;});
    int lastHandled;long lastHandledAt;string lastPath="";
    bool DirectActive=>Profiles.Published.Direct;
    bool Duplicate(int code,string source){
        var now=Environment.TickCount64;
        if(lastHandled==code&&lastPath!=source&&now-lastHandledAt<=95)return true;
        lastHandled=code;lastPath=source;lastHandledAt=now;return false;
    }
    void Hardware(LogitechPort.Sample sample,MouseProfiles.Mapping pref){
        if(!mouseSharing)return;
        var code=sample.Code;
        if(code==0){
            var delta=sample.Delta*Math.Clamp(pref.ThumbSpeed,25,400)/100.0*(pref.Reverse?-1:1);
            Profiles.Recent=delta>0?"拇指轮向右 · 直连":"拇指轮向左 · 直连";
            Profiles.LastSource="拇指轮直连";Profiles.Horizontal++;
            if(!OwnsThumb(pref)||(Profiles.Published.Probe&&!captured))return;
            if(captured)engine.Input(2,dx:delta);
            else Scroll(delta,ref residualX,0x1000);
            return;
        }
        if(!sample.Down){
            if(nativeHeld.Remove(code)){
                if(captured)engine.Input(1,code:code,down:false);else Button(code,false);
            }
            return;
        }
        int action=pref.Pick(code,captured);
        var title=code switch{4=>"后侧键",5=>"前侧键",6=>"拇指托单击",7=>"向左手势",8=>"向右手势",9=>"向上手势",_=>"向下手势"};
        if(code is 4 or 5)Profiles.CountButton(code,"设备直连");
        Profiles.Recent=title+"   →   "+(code>=6&&!pref.Gestures?"沿用系统手势":Shortcut.Label(action));
        if(Profiles.Published.Probe&&!captured)return;
        if(code>=6&&!pref.Gestures)return;
        if(code<6&&Duplicate(code,"设备直连"))return;
        if(action is 15 or 16){engine.Input(6,code:action,down:true);return;}
        if(captured){
            if(action!=0)engine.Input(6,code:action,down:true);
            else if(code<6&&engine.Input(1,code:code,down:true))nativeHeld.Add(code);
        }else if(action>0){
            if(driverCtrl||driverShift)DelayLocal(action);
            else LocalButton(action);
        }
    }
    readonly HashSet<int> nativeHeld=new();
    void DelayLocal(int action){
        var timer=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(25)};
        timer.Tick+=(_,_)=>{timer.Stop();if(mouseSharing&&!captured&&!Profiles.Published.Probe)LocalButton(action);};
        timer.Start();
    }
    void InitMouse(){
        Profiles.Hardware=(sample,map)=>loop.Post(()=>Hardware(sample,map));
        Profiles.RawMotion=CheckMouse;
        Profiles.RawHorizontal=d=>loop.Post(()=>{
            if(!captured||!mouseSharing||(DirectActive&&Profiles.Published.Wheel)||!wheels.Raw(Environment.TickCount64,d))return;
            Wheel(true,d,"原始输入");
        });
    }
    bool OwnsThumb(MouseProfiles.Mapping prefs)=>WheelFilter.OwnsThumb(
        Profiles.Published.Wheel,captured,Profiles.Published.Probe,prefs.ThumbSpeed,prefs.Reverse);
    void ClearWheel(){wheels.Clear();}
    void StopMouse(){
        ClearWheel();checkEdge=false;driverCtrl=driverShift=false;
        nativeHeld.Clear();sideDown.Clear();driverDown.Clear();bounds=default;lastHandled=0;
    }
    bool Wheel(bool horizontal,double delta,string source){
        if(delta==0)return false;
        if(horizontal)Profiles.Horizontal++;else Profiles.Vertical++;
        Profiles.LastSource=source;
        return engine.Input(2,dx:horizontal?delta:0,dy:horizontal?0:delta);
    }
    bool LocalButton(int action){
        if(action==7)return true;
        if(action is 15 or 16)return engine.Input(6,code:action,down:true);
        var chord=Shortcut.Chord(action);
        if(chord.Length==0)return false;
        if(Held(17)||Held(16)||Held(18)||Held(91)||Held(92)||Held(chord[^1]))return true;
        if(action==2&&board.PasteInExplorer())return true;
        foreach(var key in chord)RawKey(key,true);
        for(int i=chord.Length-1;i>=0;i--)RawKey(chord[i],false);
        return true;
    }
    bool Side(int code,bool down,string source){
        if(!down){
            if(sideDown.Remove(code))return true;
            return engine.Input(1,code:code,down:false);
        }
        if(sideDown.Contains(code))return true;
        if((DirectActive&&Profiles.Published.Sides||Profiles.Published.Waiting)
           &&Duplicate(code,source)){sideDown.Add(code);return true;}
        Profiles.CountButton(code,source);
        var action=Profiles.Published.Map.Pick(code,captured);
        Profiles.Recent=(code==5?"前侧键":"后侧键")+"   →   "+Shortcut.Label(action);
        if(Profiles.Published.Probe&&!captured){sideDown.Add(code);return true;}
        if(action!=0){
            bool consumed=captured?engine.Input(6,code:action,down:true):LocalButton(action);
            if(consumed||captured){sideDown.Add(code);return true;}
        }
        return engine.Input(1,code:code,down:true);
    }
    // Opt-in only. The driver has already converted these buttons to a
    // shortcut. Never reinterpret a physical key or forward unrelated input.
    bool DriverKey(int vk,bool down){
        if(vk is 17 or 162 or 163){driverCtrl=down;return false;}
        if(vk is 16 or 160 or 161){driverShift=down;return false;}
        if(!down)return driverDown.Remove(vk);
        if(!mouseSharing)return false;
        if(DirectActive&&Profiles.Published.Gesture&&Profiles.Published.Map.Gestures&&vk is >=124 and <=126){
            driverDown.Add(vk);return true;
        }
        if(DirectActive&&Profiles.Published.Gesture&&Profiles.Published.Map.Gestures&&vk is 120 or 121&&driverCtrl&&Held(18)){
            driverDown.Add(vk);return true;
        }
        if(DirectActive&&Profiles.Published.Sides&&(captured||Profiles.Published.Map.Local||Profiles.Published.Probe)
           && (vk is 166 or 167||driverCtrl&&vk is 67 or 86)&&!driverShift&&!Held(18)&&!Held(91)&&!Held(92)){
            // The matching physical HID++ report owns this action. A driver
            // can represent the same press as a second shortcut.
            driverDown.Add(vk);return true;
        }
        if(!captured||!Profiles.Published.Map.DriverButtons)return false;
        if(driverDown.Contains(vk))return true;
        var code=vk switch{166=>4,167=>5,67 when driverCtrl=>5,86 when driverCtrl=>4,_=>0};
        if(code==0||driverShift||Held(18)||Held(91)||Held(92))return false;
        if(Profiles.Published.Waiting){
            OnUI(Profiles.ResumeDirect);
            if(Duplicate(code,"鼠标驱动")){driverDown.Add(vk);return true;}
        }
        Profiles.CountButton(code,"鼠标驱动");
        int action=Profiles.Published.Map.Pick(code,true);
        if(action==0&&driverCtrl)action=vk==67?1:2;
        if(action>0)engine.Input(6,code:action,down:true);
        else if(engine.Input(1,code:code,down:true))engine.Input(1,code:code,down:false);
        driverDown.Add(vk);return true;
    }
}
