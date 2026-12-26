using System;
using System.Collections.Generic;
using System.IO;

namespace ScreenWeave;

sealed partial class Input {
    // Drive the production receiver with a synthetic foreground, pointer,
    // capture and output sink. No hooks, real user input or elevation.
    sealed class TestDesktop:IDesktop {
        internal static readonly WindowIdentity Normal=new(new IntPtr(1),10);
        internal static readonly WindowIdentity Admin=new(new IntPtr(2),20);
        internal static readonly WindowIdentity Frame=new(new IntPtr(3),20);
        internal static readonly WindowIdentity Restricted=new(new IntPtr(4),30);
        public bool Ready{get;set;}=true;
        public WindowIdentity Front{get;set;}=Normal;
        internal WindowIdentity hit=Normal,capture;
        internal bool refuse;
        internal readonly List<(ActionKind,int,int)> events=new();
        public WindowIdentity Target(ActionKind kind,bool drag){
            if(kind==ActionKind.Key||kind==ActionKind.Position&&!drag)return Front;
            return drag&&capture.Present?capture:hit;
        }
        public WindowAccess Inspect(WindowIdentity w)=>w==Normal?WindowAccess.Standard:
            w==Admin||w==Frame?WindowAccess.Administrator:WindowAccess.Denied;
        public bool Emit(ActionKind kind,int a,int b){
            if(refuse)return false;
            events.Add((kind,a,b));return true;
        }
    }
    // The non-elevating package test traverses the real pipe in both
    // directions. The helper accepts this fixed script only.
    static IEnumerable<(Packet packet,WindowIdentity front,WindowIdentity hit,Receipt expected)> PipeCases(){
        var a=TestDesktop.Admin;var n=TestDesktop.Normal;
        foreach(var from in new[]{a,n})foreach(var to in new[]{n,a}){
            Packet Make(ActionKind kind,int x,int y,WindowIdentity w)=>new(kind,x,y,w.Window.ToInt64(),w.Pid,0);
            yield return (Make(ActionKind.CheckedPosition,120,320,from),from,to,Receipt.Applied);
            yield return (Make(ActionKind.Button,1,1,to),from,to,Receipt.Applied);
            yield return (Make(ActionKind.Position,175,340,to),to,to,Receipt.Applied);
            yield return (Make(ActionKind.Button,1,0,to),to,to,Receipt.Applied);
            yield return (Make(ActionKind.Vertical,120,0,to),to,to,Receipt.Applied);
            // Activation can have no foreground window for one sample.
            // No event may be delivered into the gap, and the grip survives.
            yield return (Make(ActionKind.Button,1,1,to),from,to,Receipt.Applied);
            yield return (Make(ActionKind.CheckedPosition,177,345,to),default,to,Receipt.Skipped);
            yield return (Make(ActionKind.CheckedPosition,178,346,to),to,to,Receipt.Applied);
            yield return (Make(ActionKind.Button,1,0,to),to,to,Receipt.Applied);
            yield return (Make(ActionKind.Button,1,1,to),to,TestDesktop.Restricted,Receipt.Skipped);
            yield return (default,to,to,Receipt.Skipped);
        }
    }
    static bool CheckPipeReceiver(Stream pipe){
        var desktop=new TestDesktop();
        var receiver=new Receiver(desktop);
        byte[] buffer=new byte[Packet.Size];
        foreach(var step in PipeCases()){
            ReadPacket(pipe,buffer);
            var packet=Packet.Read(buffer);
            if((packet with {Time=0})!=step.packet)return false;
            desktop.Front=step.front;desktop.hit=step.hit;
            if(!receiver.Apply(packet)||receiver.Result!=step.expected)return false;
            if(NeedsReceipt(packet.Kind))pipe.WriteByte((byte)receiver.Result);
        }
        return desktop.events.Count==32;
    }
    internal static bool MixedWindowsSelfTest(){
        var normal=TestDesktop.Normal;var admin=TestDesktop.Admin;
        var desk=new TestDesktop();var receiver=new Receiver(desk);
        bool Dispatch(ActionKind kind,int a,int b,WindowIdentity to,long age=0){
            var msg=new Packet(kind,a,b,to.Window.ToInt64(),to.Pid,GetTickCount64()-age);
#if SW_INPUT_HOST
            return receiver.Apply(msg);
#else
            var buf=new byte[Packet.Size];msg.Write(buf);
            return receiver.Apply(Packet.Read(buf));
#endif
        }
        bool Button(WindowIdentity s,bool down)=>Dispatch(ActionKind.Button,1,down?1:0,s);
        bool Move(WindowIdentity s)=>Dispatch(ActionKind.Position,128,320,s);
        bool Scroll(WindowIdentity s)=>Dispatch(ActionKind.Vertical,120,0,s);
        bool Is(params (ActionKind,int,int)[] wanted){
            bool same=desk.events.Count==wanted.Length;
            for(int i=0;same&&i<wanted.Length;i++)same=desk.events[i]==wanted[i];
            desk.events.Clear();return same;
        }
        var down=(ActionKind.Button,1,1);var up=(ActionKind.Button,1,0);
        var motion=(ActionKind.Position,128,320);var wheel=(ActionKind.Vertical,120,0);
        // The first click activates a different window. Windows can update
        // focus before button-up, or leave the original window active.
        foreach(var source in new[]{normal,admin}){
            foreach(var dest in new[]{normal,admin}){
                foreach(bool activate in new[]{false,true}){
                    desk.Front=source;desk.hit=dest;
                    if(!Move(source)||!Button(dest,true))return false;
                    if(activate)desk.Front=dest;
                    if(!Button(dest,false)||!Scroll(dest)||!Is(motion,down,up,wheel))return false;
                    for(int i=0;i<16;i++){
                        if(!Button(dest,true)||!Button(dest,true)||!Button(dest,false)
                            ||!Button(dest,false)||!Is(down,up))return false;
                    }
                    desk.Front=source;desk.hit=dest;
                    if(!Button(dest,true))return false;
                    desk.Front=dest;desk.capture=dest;desk.hit=source;
                    if(!Move(dest)||!Move(dest)||!Button(dest,false)||!Is(down,motion,motion,up))return false;
                    desk.capture=default;
                }
            }
        }
        // Start the drag from an inactive window and let Windows report
        // a transient NULL foreground. No click may reach another process.
        foreach(var dest in new[]{normal,admin}){
            desk.Front=dest==admin?normal:admin;
            desk.hit=dest;
            if(!Button(dest,true)||!Is(down))return false;
            desk.Front=default;
            if(!Move(dest)||receiver.Result!=Receipt.Skipped||!Is())return false;
            desk.Front=desk.capture=dest;
            if(!Move(dest)||!Button(dest,false)||!Is(motion,up))return false;
            desk.capture=default;
            if(!Button(dest,true)||!Is(down))return false;
            desk.Front=default;
            if(!Button(dest,false)||!Is(up))return false;
            desk.Front=dest;
            if(!Button(dest,false)||!Is())return false;
            if(!Button(dest,true)||!Is(down))return false;
            desk.Front=TestDesktop.Restricted;
            if(!Move(dest)||!Is(up))return false;
            desk.Front=dest;
            if(!Button(dest,false)||!Is())return false;
        }
        desk.Front=admin;desk.hit=admin;
        if(!Button(admin,true))return false;
        desk.capture=TestDesktop.Frame;
        if(!Move(admin)||!Button(admin,false)||!Is(down,motion,up))return false;
        desk.capture=default;
        desk.hit=normal;desk.Front=admin;
        if(!Dispatch(ActionKind.Key,65,1,admin)||!Dispatch(ActionKind.Key,65,0,admin)
            ||!Is((ActionKind.Key,65,1),(ActionKind.Key,65,0)))return false;
        if(!Button(admin,true)||!Is())return false; // wrong hit, no redirection
        desk.hit=TestDesktop.Restricted;
        if(!Button(desk.hit,true)||!Is())return false;
        desk.Front=TestDesktop.Restricted;desk.hit=normal;
        if(!Button(normal,true)||!Is())return false;
        desk.Front=normal;
        if(!Button(normal,true)||!receiver.Apply(default)||!Button(normal,false)||!Is(down,up))return false;
        if(!Dispatch(ActionKind.Button,1,1,normal,500)||!Is())return false;
        desk.refuse=true;
        if(!Scroll(normal)||receiver.Result!=Receipt.Refused||!Is())return false;
        desk.refuse=false;
        if(!Scroll(normal)||receiver.Result!=Receipt.Applied||!Is(wheel))return false;
        desk.Ready=false;
        if(!Button(normal,true)||!Move(normal)||!Scroll(normal)||!Is())return false;
        desk.Ready=true;
        return Button(normal,false)&&Is()&&Button(normal,true)&&Button(normal,false)&&Is(down,up);
    }
}
