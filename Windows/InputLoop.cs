using System;
using System.Threading;
using System.Windows.Threading;

namespace ScreenWeave;

// Low-level Windows callbacks are delivered to the thread that installed them.
// This dispatcher never renders windows and must never wait on the UI thread.
internal sealed class InputLoop : IDisposable {
    readonly Thread thread;
    readonly Dispatcher dispatcher;
    internal InputLoop(){
        using var started=new ManualResetEventSlim();
        Dispatcher? ready=null;
        thread=new Thread(()=>{
            ready=Dispatcher.CurrentDispatcher;
            started.Set();
            Dispatcher.Run();
        }){Name="ScreenWeave input",IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        started.Wait();
        dispatcher=ready!;
    }
    internal void Run(Action work)=>dispatcher.Invoke(work,DispatcherPriority.Send);
    internal void Post(Action work){
        if(!dispatcher.HasShutdownStarted)dispatcher.BeginInvoke(work,DispatcherPriority.Input);
    }
    public void Dispose(){
        if(!dispatcher.HasShutdownStarted)dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
        if(Thread.CurrentThread!=thread)thread.Join(TimeSpan.FromSeconds(2));
    }
    internal static bool SelfTest(){
        // Block this caller (the UI) while its independent input loop drains.
        // No real mouse, keyboard, desktop or hooks in this test.
        using var loop=new InputLoop();
        using var done=new ManualResetEventSlim();
        int owner=0,processed=0;
        loop.Run(()=>owner=Environment.CurrentManagedThreadId);
        if(owner==Environment.CurrentManagedThreadId)return false;
        for(int i=0;i<500;i++)loop.Post(()=>{if(Environment.CurrentManagedThreadId==owner)processed++;});
        loop.Post(done.Set);
        return done.Wait(2000)&&processed==500;
    }
}

// WM_INPUT continues arriving when Windows removes a timed-out low-level hook.
// Compare activity only. Never save event contents, cursor paths or identifiers.
internal sealed class MouseHookHealth {
    long seen;
    long firstMissing=-1, retryAt;
    int misses,previous;
    int sequence;
    int lastSample,changes;
    int? repairedAt;
    // Keep one repair per uninterrupted raw-only stream. A short burst of
    // callbacks (1..7) followed by a second loss cannot satisfy an eight-event
    // gate. Allow it to rearm after a longer quiet period or a foreground
    // change. Both routes still require fresh, sustained movement.
    bool CanRepair(long now,int current){
        if(now<retryAt)return false;
        if(repairedAt is not int previousRepair)return true;
        uint resumed=unchecked((uint)(current-previousRepair));
        return resumed>=8||resumed!=0&&now-Volatile.Read(ref seen)>=5000;
    }
    internal void ForegroundChanged(){
        repairedAt=null;
        firstMissing=-1;misses=changes=0;
        lastSample=previous=Volatile.Read(ref sequence);
    }
    internal void Deferred(int expected,long now){
        if(repairedAt!=expected)return;
        ForegroundChanged();
        retryAt=now+1500;
    }
    bool MarkRepair(long now,int current){
        repairedAt=current;previous=lastSample=current;changes=misses=0;
        firstMissing=-1;retryAt=now+10000;
        return true;
    }
    long lastRaw;
    internal bool Quiet(long now)=>now-Volatile.Read(ref seen)>=250;
    // The dispatcher may queue a repair while the actual hook thread is
    // already catching up. An intervening callback invalidates that request.
    internal int RepairSequence=>repairedAt??-1;
    internal bool StillMissing(int expected,long now)=>
        expected==Volatile.Read(ref sequence)&&Quiet(now);
    internal bool SilentWhileMoving(long now,bool moved){
        int current=Volatile.Read(ref sequence);
        bool lost=CanRepair(now,current)&&now-lastRaw>=750&&Quiet(now)&&moved&&current==lastSample;
        lastSample=current;
        changes=lost?changes+1:0;
        if(changes<2)return false;
        return MarkRepair(now,current);
    }
    internal void Observed(long now){
        Volatile.Write(ref seen,now);
        Interlocked.Increment(ref sequence);
    }
    internal void Reset(long now){
        repairedAt=null;previous=lastSample=Volatile.Read(ref sequence);changes=0;
        firstMissing=-1;misses=0;retryAt=now+1500;
    }
    internal bool Missing(long now){
        lastRaw=now;
        int current=Volatile.Read(ref sequence);
        if(previous!=current||!CanRepair(now,current)||!Quiet(now)){
            previous=current;firstMissing=-1;misses=0;return false;
        }
        if(firstMissing<0)firstMissing=now;
        if(++misses<8||now-firstMissing<450)return false;
        return MarkRepair(now,current);
    }
    internal static bool SelfTest(){
        var h=new MouseHookHealth();
        h.Reset(0);
        for(int i=0;i<3000;i++){
            h.Observed(i);
            if(h.Missing(i))return false;
        }
        // A quiet desktop, then a late report, must never trigger a reset.
        if(h.Missing(20000))return false;
        h.Observed(20001);
        if(h.Missing(20002))return false;
        int repairs=0;
        for(int i=21000;i<141000;i+=10)if(h.Missing(i))repairs++;
        if(repairs!=1)return false;
        int queued=h.RepairSequence;
        if(!h.StillMissing(queued,141000))return false;
        // A single delayed message cannot trigger another installation.
        h.Observed(141000);
        if(h.StillMissing(queued,141500))return false;
        for(int i=142000;i<146000;i+=10)if(h.Missing(i))return false;
        for(int i=0;i<32;i++)h.Observed(146000+i);
        for(int i=147000;i<149000;i+=10)if(h.Missing(i))repairs++;
        if(repairs!=2)return false;
        h=new MouseHookHealth();
        h.Reset(31000);
        if(h.SilentWhileMoving(34000,false)||h.SilentWhileMoving(34500,true))return false;
        if(!h.SilentWhileMoving(35000,true)||h.SilentWhileMoving(35500,true))return false;
        for(int i=0;i<100;i++){
            h.Observed(41000+i*500);
            if(h.SilentWhileMoving(41001+i*500,true))return false;
        }
        for(int resumed=1;resumed<=8;resumed++){
            h=new MouseHookHealth();h.Reset(0);
            repairs=0;
            for(int i=2000;i<5000;i+=10)if(h.Missing(i))repairs++;
            if(repairs!=1)return false;
            for(int j=0;j<resumed;j++)h.Observed(5000+j);
            for(int i=6000;i<126000;i+=10)if(h.Missing(i))repairs++;
            if(repairs!=2)return false;
        }
        // Raw-only reporting must not produce a loop. Changing foreground
        // allows one new attempt, only if input is still arriving.
        h.ForegroundChanged();
        if(h.SilentWhileMoving(127000,false)||h.Missing(127010))return false;
        for(int i=127020;i<247000;i+=10)if(h.Missing(i))repairs++;
        if(repairs!=3)return false;
        int pending=h.RepairSequence;
        h.Deferred(pending,247000);
        for(int i=247010;i<248500;i+=10)if(h.Missing(i))return false;
        for(int i=248500;i<258500;i+=10)if(h.Missing(i))repairs++;
        return repairs==4;
    }
}

// The foreground application can change between a local down and up. Remember
// only buttons seen by this hook, and require two independent unpressed samples.
// A live physical hold never expires. Never infer a remote release this way.
internal sealed class LocalMouseButtons {
    int tracked,up;
    long lastSample=-1;
    internal bool Pending=>Volatile.Read(ref tracked)!=0;
    internal void Clear(){tracked=up=0;lastSample=-1;}
    internal void Observe(int code,bool down){
        if(code is <1 or >5)return;
        int bit=1<<(code-1);
        up&=~bit;
        if(down)tracked|=bit;else tracked&=~bit;
    }
    internal int Sample(long now,int? physical){
        if(physical==null){up=0;lastSample=-1;return 0;}
        if(lastSample>=0&&now-lastSample<200)return 0;
        lastSample=now;
        int missing=tracked&~physical.Value;
        int released=missing&up;
        tracked&=~released;
        up=missing&tracked;
        return released;
    }
    internal static bool SelfTest(){
        var b=new LocalMouseButtons();
        for(int code=1;code<=5;code++){
            int bit=1<<(code-1);
            b.Clear();b.Observe(code,true);
            if(b.Sample(0,bit)!=0||b.Sample(120000,bit)!=0)return false;
            if(b.Sample(121000,0)!=0||b.Sample(121001,0)!=0)return false;
            if(b.Sample(122000,null)!=0||b.Sample(123000,0)!=0)return false;
            if(b.Sample(124000,0)!=bit||b.Pending||b.Sample(125000,0)!=0)return false;
            b.Observe(code,true);b.Sample(126000,0);
            b.Observe(code,false);b.Observe(code,true);
            if(b.Sample(127000,0)!=0||b.Sample(128000,bit)!=0)return false;
            b.Clear();
            if(b.Sample(129000,0)!=0||b.Pending)return false;
        }
        b.Clear();b.Observe(1,true);b.Observe(3,true);
        return b.Sample(0,4)==0&&b.Sample(500,4)==1&&b.Pending&&b.Sample(1000,4)==0;
    }
}
