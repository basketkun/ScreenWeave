using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace ScreenWeave;

// Observe only the desktop boundary. Never attach to another desktop, read
// its windows or attempt to forward input into a system consent prompt.
sealed partial class Input {
    const uint DesktopSwitch=0x0020;
    delegate void DesktopEvent(IntPtr hook,uint kind,IntPtr window,int obj,int child,uint thread,uint time);
    [DllImport("user32")] static extern IntPtr SetWinEventHook(uint min,uint max,IntPtr module,DesktopEvent callback,uint pid,uint thread,uint flags);
    [DllImport("user32")] static extern bool UnhookWinEvent(IntPtr hook);
    DesktopEvent? desktopEvent;
    IntPtr desktopHook;
    DispatcherTimer? retryDesktop;
    bool desktopReady=true;
    internal void WatchDesktop(){
        loop.Run(()=>{
            desktopEvent=(_,_,_,_,_,_,_)=>loop.Post(()=>{if(!closing)CheckDesktop();});
            desktopHook=SetWinEventHook(DesktopSwitch,DesktopSwitch,IntPtr.Zero,desktopEvent,0,0,0);
            retryDesktop=new DispatcherTimer(DispatcherPriority.Background){
                Interval=TimeSpan.FromMilliseconds(320)
            };
            retryDesktop.Tick+=(_,_)=>{if(!closing)CheckDesktop();};
            desktopReady=OnUserDesktop();
            if(!desktopReady)retryDesktop.Start();
            engine.Send(new{op="receiver_ready",enabled=desktopReady,native_ack=true});
        });
    }
    bool CheckDesktop(){
        bool ready=OnUserDesktop();
        if(ready==desktopReady)return ready;
        desktopReady=ready;
        accepted=false;
        ReleaseAll();
        engine.Send(new{op="receiver_ready",enabled=ready,reason="desktop"});
        if(ready){retryDesktop?.Stop();OnUI(RestoreAdmin);}
        else retryDesktop?.Start();
        return ready;
    }
    void StopWatchingDesktop(){
        retryDesktop?.Stop();retryDesktop=null;
        if(desktopHook!=IntPtr.Zero)UnhookWinEvent(desktopHook);
        desktopHook=IntPtr.Zero;desktopEvent=null;
    }
}
