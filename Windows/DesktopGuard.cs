using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace ScreenWeave;

// Observe only the desktop boundary. Never attach to another desktop, read
// its windows or attempt to forward input into a system consent prompt.
sealed partial class Input {
    const uint DesktopSwitch=0x0020;
    delegate void DesktopEvent(IntPtr hook,uint kind,IntPtr window,int obj,int child,uint thread,uint time);
    [DllImport("user32")] static extern IntPtr SetWinEventHook(uint min,uint max,IntPtr module,DesktopEvent callback,uint pid,uint thread,uint flags);
    [DllImport("user32")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32")] static extern IntPtr OpenInputDesktop(uint flags,bool inherit,uint access);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformationW(IntPtr handle,int index,StringBuilder name,int length,out int needed);
    static bool OnUserDesktop(){
        var desktop=OpenInputDesktop(0,false,1); // DESKTOP_READOBJECTS
        if(desktop==IntPtr.Zero)return false;
        try{
            var name=new StringBuilder(64);
            return GetUserObjectInformationW(desktop,2,name,name.Capacity*2,out _)
                &&string.Equals(name.ToString(),"Default",StringComparison.OrdinalIgnoreCase);
        }finally{CloseDesktop(desktop);}
    }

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
        if(ready)retryDesktop?.Stop();
        else retryDesktop?.Start();
        return ready;
    }
    void StopWatchingDesktop(){
        retryDesktop?.Stop();retryDesktop=null;
        if(desktopHook!=IntPtr.Zero)UnhookWinEvent(desktopHook);
        desktopHook=IntPtr.Zero;desktopEvent=null;
    }
}
