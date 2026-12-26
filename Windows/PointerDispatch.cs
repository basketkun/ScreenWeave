using System;
using System.Diagnostics;

namespace ScreenWeave;

sealed partial class Input {
    // Tencent's Android host consumes whole wheel detents. Keep high
    // resolution deltas everywhere else, including the local thumb wheel.
    struct WheelAxis {
        double remainder;
        long last;
        internal int Take(double delta,bool stepped,long now){
            if(!double.IsFinite(delta)||delta==0)return 0;
            if(stepped&&(now-last>500||remainder*delta<0))remainder=0;
            last=now;
            remainder+=Math.Clamp(delta,-100,100)*120;
            int quantum=stepped?120:1;
            int units=(int)Math.Truncate((remainder+Math.CopySign(1e-8,remainder))/quantum)*quantum;
            remainder-=units;
            if(Math.Abs(remainder)<1e-8)remainder=0;
            return units;
        }
    }
    struct WheelRoute {
        uint process;
        bool stepped;
        long checkedAt;
        WheelAxis x,y;
        internal static bool WholeDetents(string name)=>name.Equals("Androws",StringComparison.OrdinalIgnoreCase);
        static bool Check(uint pid){
            if(pid==0)return false;
            try{using var proc=Process.GetProcessById((int)pid);return WholeDetents(proc.ProcessName);}
            catch{return false;}
        }
        internal void Target(uint pid,long now,Func<uint,bool> check){
            if(process==pid&&now-checkedAt<2000)return;
            bool mode=check(pid);
            if(pid!=process||stepped!=mode){x=default;y=default;}
            process=pid;stepped=mode;checkedAt=now;
        }
        internal (int x,int y) Take(uint pid,double dx,double dy,long now){
            Target(pid,now,Check);
            return (x.Take(dx,stepped,now),y.Take(dy,stepped,now));
        }
    }
    WheelRoute remoteWheel;
    void RemoteScroll(double dx,double dy){
        var window=InputWindow(ActionKind.Vertical,buttons.Count!=0,pointerWriter==null?null:requestedPoint);
        if(window==IntPtr.Zero||GetWindowThreadProcessId(window,out var pid)==0){remoteWheel=default;return;}
        var steps=remoteWheel.Take(pid,dx,dy,Environment.TickCount64);
        int generation=actionGeneration;
        if(steps.x!=0)PhysicalInput(ActionKind.Horizontal,steps.x,0,WheelPacket(steps.x,0x1000),window);
        if(accepted&&generation==actionGeneration&&steps.y!=0)PhysicalInput(ActionKind.Vertical,steps.y,0,WheelPacket(steps.y,0x800),window);
    }

    // Synthetic windows only. Never click, scroll, or inspect the user's desktop.
    internal static bool PointerDispatchSelfTest(){
        IntPtr ordinary=new(1),host=new(2),child=new(3),title=new(4);
        IntPtr Target(ActionKind kind,bool drag=false)=>ChooseWindow(kind,drag,ordinary,host,child,title);
        if(Target(ActionKind.Button)!=host||Target(ActionKind.Vertical)!=host||Target(ActionKind.Horizontal)!=host
            ||Target(ActionKind.Key,true)!=ordinary||Target(ActionKind.Position)!=ordinary
            ||Target(ActionKind.Button,true)!=title||Target(ActionKind.Position,true)!=title
            ||ChooseWindow(ActionKind.Button,true,ordinary,host,child,default)!=child
            ||ChooseWindow(ActionKind.Button,false,default,host,child,title)!=IntPtr.Zero
            ||ChooseWindow(ActionKind.Button,false,host,ordinary,default,default)!=ordinary
            ||!SameOwner(12,12)||SameOwner(12,13)||SameOwner(0,0))return false;
        Packet move=new(ActionKind.Position,300,40,2,12,10);
        Packet up=new(ActionKind.Button,1,0,2,12,10);
        if(!MatchesTarget(move,child,12,12,true)||!MatchesTarget(up,title,12,12,true)
            ||MatchesTarget(up,title,13,12,true)||MatchesTarget(up,title,12,12,false)
            ||MatchesTarget(up with { B=1 },title,12,12,true)
            ||MatchesTarget(move with { Kind=ActionKind.Key },child,12,12,true)
            ||MatchesTarget(up,host,13,12,true)||!MatchesTarget(up,host,12,12,false))return false;
        WheelRoute wheel=default;
        bool Profile(uint id)=>id==2;
        (int,int) Step(uint pid,double x,double y,long now){
            wheel.Target(pid,now,Profile);
            return wheel.Take(pid,x,y,now);
        }
        if(!WheelRoute.WholeDetents("ANDROWS")||WheelRoute.WholeDetents("explorer"))return false;
        for(int i=0;i<11;i++)if(Step(2,0,1.0/12,i)!=(0,0))return false;
        return Step(2,0,1.0/12,11)==(0,120)
            &&Step(2,0.5,-0.75,20)==(0,0)&&Step(2,0.5,-0.25,21)==(120,-120)
            &&Step(2,0,-0.8,22)==(0,0)&&Step(2,0,0.5,23)==(0,0)&&Step(2,0,0.5,24)==(0,120)
            &&Step(2,0,0.75,25)==(0,0)&&Step(2,0,0.25,800)==(0,0)
            &&Step(1,-0.125,0.25,801)==(-15,30)&&Step(2,0,0.75,802)==(0,0)
            &&Step(2,0,-2,803)==(0,-240)&&Step(2,0,double.NaN,804)==(0,0);
    }
}
