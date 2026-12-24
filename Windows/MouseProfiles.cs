using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

// A sleeping Bolt mouse does not generate a USB arrival when it wakes.
// Retry on activity from that mouse, never on an idle desktop timer.
internal sealed class MouseReconnect {
    int failures;
    long earliest, lastActivity = -1;
    internal void Reset(){failures=0;earliest=0;lastActivity=-1;}
    internal void Failed(long now){
        // Repeated failures must not spin on unsupported Bolt devices.
        earliest=now+(failures switch{0=>400,1=>1500,2=>5000,_=>20000});
        failures=Math.Min(3,failures+1);
    }
    internal bool Activity(long now){
        bool resumed=lastActivity>=0 && now-lastActivity>=8000;
        lastActivity=now;
        return resumed || now>=earliest;
    }
    internal static bool SelfTest(){
        var r=new MouseReconnect();
        r.Failed(100);
        if(r.Activity(105)||!r.Activity(500))return false;
        r.Failed(600);
        if(r.Activity(900)||!r.Activity(2100))return false;
        r.Failed(2200);r.Failed(2300);
        if(r.Activity(2400)||!r.Activity(11000))return false;
        r.Reset();
        return r.Activity(11001);
    }
}

// One outstanding dispatch per same-direction burst. Button events, changes of
// focus and reversals are boundaries. A queued report never follows the cursor.
internal sealed class ThumbQueue(Action<Action> post,Action<LogitechPort.Sample,int> deliver) {
    sealed class Burst(int route,double delta) {
        internal readonly int Route=route;
        internal double Delta=delta;
        internal int Count=1;
    }
    readonly object gate=new();
    Burst? pending;
    int route;
    internal void Route(bool enabled){
        lock(gate){
            pending=null;
            route=unchecked((route+2)&~1)|(enabled?1:0);
        }
    }
    internal void Push(LogitechPort.Sample sample){
        if(sample.Code!=0){
            lock(gate)pending=null;
            post(()=>deliver(sample,1));
            return;
        }
        Burst next;
        lock(gate){
            if((route&1)==0)return;
            if(pending is {} old&&Math.Sign(old.Delta)==Math.Sign(sample.Delta)
                &&Math.Abs(old.Delta+sample.Delta)<=8){
                old.Delta+=sample.Delta;old.Count++;return;
            }
            pending=next=new(route,sample.Delta);
        }
        post(()=>{
            lock(gate){
                if(next.Route!=route)return;
                if(next==pending)pending=null;
            }
            deliver(new(0,Delta:next.Delta),next.Count);
        });
    }
    internal static bool SelfTest(){
        var work=new Queue<Action>();var events=new List<(int,double,int)>();
        var queue=new ThumbQueue(work.Enqueue,(s,n)=>events.Add((s.Code,s.Delta,n)));
        for(int i=0;i<512;i++)queue.Push(new(0,Delta:1.0/128));
        if(work.Count!=0)return false;
        queue.Route(true);
        for(int i=0;i<128;i++)queue.Push(new(0,Delta:1.0/128));
        if(work.Count!=1)return false;
        queue.Push(new(0,Delta:-.25));queue.Push(new(5,true));queue.Push(new(0,Delta:-.125));
        while(work.TryDequeue(out var run))run();
        queue.Push(new(0,Delta:1));queue.Route(false);queue.Route(true);work.Dequeue()();
        return events.SequenceEqual(new (int,double,int)[]{(0,1,128),(0,-.25,1),(5,0,1),(0,-.125,1)});
    }
}

// Device paths may contain a serial. Only the USB vendor/product pair leaves IdFor.
sealed class MouseProfiles : IDisposable {
    internal sealed class Mapping {
        internal Mapping Snapshot()=>(Mapping)MemberwiseClone();
        public int Back {get;set;}
        public int Front {get;set;}
        public int LocalBack {get;set;}
        public int LocalFront {get;set;}
        public bool Local {get;set;}
        public bool Wheel {get;set;}=true;
        public bool DriverButtons {get;set;}
        public bool Direct {get;set;}=true;
        public bool Gestures {get;set;}
        public int Tap {get;set;}=8;
        public int Left {get;set;}=15;
        public int Right {get;set;}=16;
        public int Up {get;set;}=9;
        public int Down {get;set;}=10;
        public int ThumbSpeed {get;set;}=100;
        public bool Reverse {get;set;}
        public int Pick(int code,bool remote)=>Valid((remote,code) switch{
            (true,4)=>Back,(true,5)=>Front,(false,4) when Local=>LocalBack,(false,5) when Local=>LocalFront,
            (_,6) when Gestures=>Tap,(_,7) when Gestures=>Left,(_,8) when Gestures=>Right,
            (_,9) when Gestures=>Up,(_,10) when Gestures=>Down,_=>0
        });
        internal void Editing(){Front=LocalFront=1;Back=LocalBack=2;Local=Direct=Wheel=true;}
        internal static int Valid(int v)=>v>=0&&v<Actions.Length||Shortcut.Valid(v)?v:0;
    }
    [StructLayout(LayoutKind.Sequential)] struct Registration {public ushort page,usage;public uint flags;public IntPtr target;}
    [StructLayout(LayoutKind.Sequential)] struct Device {public IntPtr handle;public uint type;}
    // This project only targets win-x64. RAWINPUTHEADER is 24 bytes on x64.
    [StructLayout(LayoutKind.Explicit,Size=48)] struct Report {
        [FieldOffset(0)]public uint type;[FieldOffset(8)]public IntPtr handle;
        [FieldOffset(24)]public ushort mode;
        [FieldOffset(28)]public ushort flags;[FieldOffset(30)]public short data;
        [FieldOffset(36)]public int x;[FieldOffset(40)]public int y;
    }
    [DllImport("user32")]static extern bool RegisterRawInputDevices(Registration[] d,uint count,uint size);
    [DllImport("user32")]static extern uint GetRawInputData(IntPtr h,uint cmd,out Report data,ref uint size,uint header);
    [DllImport("user32")]static extern uint GetRawInputDeviceList([Out] Device[]? d,ref uint n,uint size);
    [DllImport("user32",CharSet=CharSet.Unicode)]static extern uint GetRawInputDeviceInfoW(IntPtr h,uint what,StringBuilder name,ref uint n);
    internal static readonly string[] Actions={"原始侧键","复制","粘贴","撤销","重做","剪切","全选","禁用","任务视图","截取屏幕","显示桌面","返回","前进","切换应用","主页","上一台设备","下一台设备"};
    const string Default="default";
    readonly string path;
    readonly Dictionary<string,Mapping> settings=new();
    readonly Dictionary<IntPtr,string> devices=new();
    HwndSource? sink;
    bool watching;
    internal bool Watching=>watching;
    // Only the UI changes device/profile dictionaries. The hook thread reads
    // an immutable copy and never waits for HID enumeration, disk or rendering.
    internal sealed record Route(Mapping Map,bool Direct,bool Wheel,bool Sides,bool Gesture,bool Probe,bool Waiting);
    internal volatile Route Published=new(new(),false,false,false,false,false,false);
    void Publish(){
        var map=For(Active).Snapshot();
        Published=new(map,Master!=null&&Active==Master&&map.Direct,DirectWheel,DirectSides,
            DirectGesture,probe,WaitingForMouse(Active));
    }
    string active=Default;
    internal string Active {get=>active;private set{if(value!=active){active=value;Publish();}}}
    internal string? Master {get;private set;}
    internal string Label(string id)=>id==Master?"MX Master 3S":Name(id);
    internal Action<LogitechPort.Sample,Mapping>? Hardware;
    internal int DirectWheels,DirectFront,DirectBack,DirectGestures;
    internal long LastHorizontal,LastDirect;
    internal int LastCode;
    bool probe,remote;
    internal bool Probe {get=>probe;set{if(probe!=value){probe=value;UpdateWheel();Publish();}}}
    ThumbQueue? thumb;
    internal void Focus(bool captured){remote=captured;UpdateWheel();}
    void UpdateWheel(){
        if(thumb==null||Master==null)return;
        var prefs=For(Master);
        thumb.Route(prefs.Direct&&WheelFilter.OwnsThumb(DirectWheel,remote,probe,prefs.ThumbSpeed,prefs.Reverse));
    }
    internal string Recent="按一下侧键或拨动拇指轮";
    internal string MasterStatus="标准鼠标";
    internal bool DirectWheel,DirectSides,DirectGesture;
    internal string Totals=>$"前键 {DirectFront}   后键 {DirectBack}   横轮 {DirectWheels}   手势 {DirectGestures}";
    CancellationTokenSource? reader;
    readonly MouseReconnect reconnect=new();
    string? previousMaster;
    bool WantsDirect(string id)=>(id is LogitechPort.Bolt or LogitechPort.Bluetooth)
        && (!settings.TryGetValue(id,out var mapping)||mapping.Direct);
    internal bool WaitingForMouse(string id)=>watching&&Master==null&&WantsDirect(id);
    readonly Dispatcher owner=Dispatcher.CurrentDispatcher;
    internal void BeginRead(){
        if(!watching||reader!=null)return;
        bool bolt=WantsDirect(LogitechPort.Bolt), bluetooth=WantsDirect(LogitechPort.Bluetooth);
        if(!bolt&&!bluetooth)return;
        var source=reader=new CancellationTokenSource();var ct=source.Token;
        _=Task.Run(async ()=>{
            try{
                using var port=await LogitechPort.Find(ct,allowBolt:bolt,allowBluetooth:bluetooth);
                if(port==null)return;
                var queue=new ThumbQueue(action=>owner.BeginInvoke(action,DispatcherPriority.Input),(s,count)=>{
                    if(ct.IsCancellationRequested||source!=reader||Master!=port.DeviceId)return;
                    Active=port.DeviceId;
                    var prefs=For(Active);
                    if(!prefs.Direct)return;
                    LastDirect=Environment.TickCount64;
                    if(s.Code==0){DirectWheels+=count;LastHorizontal=LastDirect;}
                    else if(s.Down){if(s.Code==4)DirectBack++;else if(s.Code==5)DirectFront++;else DirectGestures++;}
                    if(s.Code==0||s.Down)LastCode=s.Code;
                    Hardware?.Invoke(s,Published.Map);
                });
                await owner.InvokeAsync(()=>{
                    if(ct.IsCancellationRequested||source!=reader||!watching)return;
                    reconnect.Reset();
                    previousMaster=port.DeviceId;
                    Master=Active=port.DeviceId;var current=For(Active);
                    DirectWheel=port.WheelMode==1;
                    thumb=queue;UpdateWheel();
                    DirectSides=port.Back>=0&&port.Front>=0&&(port.Back&port.Front&1)!=0;
                    DirectGesture=port.Gesture>=0&&(port.Gesture&17)==17;
                    Publish();
                    MasterStatus=current.Direct?"已直连 · "+(port.DeviceId==LogitechPort.Bolt?"Bolt":"蓝牙"):"使用系统输入";
                });
                await port.Read(ct,queue.Push);
            }catch(OperationCanceledException){}catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception){}
            finally{
                if(!ct.IsCancellationRequested&&!owner.HasShutdownStarted)_=owner.BeginInvoke(()=>{
                    if(source!=reader)return;
                    EndRead();
                    reconnect.Failed(Environment.TickCount64);
                });
            }
        });
    }
    internal void EndRead(){
        thumb?.Route(false);thumb=null;
        var old=reader;reader=null;old?.Cancel();old?.Dispose();
        Master=null;DirectWheel=DirectSides=DirectGesture=false;MasterStatus="系统鼠标";Publish();
    }
    internal void Restart(){EndRead();reconnect.Reset();Scan();BeginRead();}
    internal void ResumeDirect(){
        if(!watching||reader!=null||!WantsDirect(Active))return;
        if(reconnect.Activity(Environment.TickCount64))BeginRead();
    }
    internal void Example(){
        Active=Master=BoltId;MasterStatus="已直连 · Bolt";For(Active).Editing();DirectWheel=DirectSides=DirectGesture=true;
    }
    const string BoltId=LogitechPort.Bolt;
    internal Mapping Current=>For(Active);
    internal Action<double>? RawHorizontal;
    internal Action<int,int>? RawMotion;
    internal int Horizontal,Vertical,BackCount,FrontCount;
    internal string LastSource="等待输入";
    internal string Summary=>$"水平 {Horizontal}   垂直 {Vertical}   前侧键 {FrontCount}   后侧键 {BackCount}   ·   {LastSource}";
    internal IEnumerable<string> Ids=>devices.Values.Append(Active).Append(Master??Default).Append(Default).Distinct().OrderBy(x=>x==Active?0:x==Default?2:1);
    internal MouseProfiles(string? folder=null){
        path=Path.Combine(folder??Engine.Folder,"mouse-profiles.json");
        try{
            if(File.Exists(path)&&new FileInfo(path).Length<131072){
                var saved=JsonSerializer.Deserialize<Dictionary<string,Mapping>>(File.ReadAllBytes(path));
                if(saved!=null)foreach(var p in saved)
                    if(p.Value!=null&&(p.Key==Default||Regex.IsMatch(p.Key,"^[A-F0-9]{4}:[A-F0-9]{4}$")))settings[p.Key]=p.Value;
            }
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){}
    }
    internal Mapping For(string id){
        if(!settings.TryGetValue(id,out var mapping))settings[id]=mapping=new();
        return mapping;
    }
    internal bool Save(){
        UpdateWheel();Publish();
        try{
            var data=settings.Where(x=>x.Key==Default||Regex.IsMatch(x.Key,"^[A-F0-9]{4}:[A-F0-9]{4}$")).ToDictionary();
            File.WriteAllBytes(path+".new",JsonSerializer.SerializeToUtf8Bytes(data));File.Move(path+".new",path,true);return true;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return false;}
    }
    static string ParseId(string path){
        if(path.Contains("VID&0002046D_PID&B034",StringComparison.OrdinalIgnoreCase))
            return LogitechPort.Bluetooth;
        var m=Regex.Match(path,@"VID_([0-9A-F]{4}).*?PID_([0-9A-F]{4})",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return m.Success?(m.Groups[1].Value+":"+m.Groups[2].Value).ToUpperInvariant():Default;
    }
    static string IdFor(IntPtr handle){
        uint len=1024;var b=new StringBuilder((int)len);
        return GetRawInputDeviceInfoW(handle,0x20000007,b,ref len)==uint.MaxValue?Default:ParseId(b.ToString());
    }
    internal static string Name(string id)=>id switch{
        Default=>"通用鼠标","046D:C08B"=>"罗技 G502","046D:C548"=>"罗技 Bolt 接收器",
        "046D:B034"=>"罗技 MX Master 3S",
        _=>(id[..4] switch{"046D"=>"罗技","1532"=>"雷蛇","045E"=>"微软","05AC"=>"Apple","1038"=>"赛睿","1B1C"=>"海盗船","04F2"=>"群光",_=>"鼠标"})+" "+id
    };
    internal void Scan(){
        var size=(uint)Marshal.SizeOf<Device>();uint n=0;
        if(GetRawInputDeviceList(null,ref n,size)==uint.MaxValue||n>512)return;
        var list=new Device[n];var read=GetRawInputDeviceList(list,ref n,size);
        if(read==uint.MaxValue)return;
        devices.Clear();
        foreach(var d in list.Take((int)read))if(d.type==0&&d.handle!=IntPtr.Zero)devices[d.handle]=IdFor(d.handle);
        if(!devices.ContainsValue(Active))Active=devices.Count==1?devices.Values.First():Default;
    }
    internal void RenewRawInput(){
        if(!watching)return;
        if(sink==null){watching=false;Watch(true);return;}
        RegisterRawInputDevices(new[]{new Registration{page=1,usage=2,flags=0x2100,target=sink.Handle}},1,(uint)Marshal.SizeOf<Registration>());
    }
    internal void Watch(bool enabled){
        if(watching==enabled)return;
        if(!enabled){Dispose();return;}
        watching=true;
        try{
            Scan();Publish();BeginRead();
            var s=new HwndSourceParameters("ScreenWeave.Mouse"){ParentWindow=new IntPtr(-3),WindowStyle=0};
            sink=new HwndSource(s);sink.AddHook(Receive);
            if(!RegisterRawInputDevices(new[]{new Registration{page=1,usage=2,flags=0x2100,target=sink.Handle}},1,(uint)Marshal.SizeOf<Registration>())){
                sink.Dispose();sink=null;
            }
        }catch{sink?.Dispose();sink=null;}
    }
    IntPtr Receive(IntPtr h,int msg,IntPtr w,IntPtr l,ref bool handled){
        if(msg==0x00FE){Restart();return IntPtr.Zero;}
        if(msg!=0x00FF||l==IntPtr.Zero)return IntPtr.Zero;
        uint size=48;
        if(GetRawInputData(l,0x10000003,out var data,ref size,24)!=48||data.type!=0||data.handle==IntPtr.Zero)return IntPtr.Zero;
        if((data.x|data.y|data.flags)!=0){
            if(!devices.TryGetValue(data.handle,out var id)){
                id=IdFor(data.handle);
                devices[data.handle]=id;
            }
            Active=id;
            if(reader==null && watching && (WantsDirect(id) ||
                id==Default && previousMaster!=null && WantsDirect(previousMaster))
                && reconnect.Activity(Environment.TickCount64))BeginRead();
        }
        if((data.mode&1)==0&&(data.x|data.y)!=0)RawMotion?.Invoke(data.x,data.y);
        if((data.flags&0x0800)!=0&&data.data!=0&&Current.Wheel)RawHorizontal?.Invoke(data.data/120.0);
        return IntPtr.Zero;
    }
    internal void CountButton(int code,string source){
        if(code==4)BackCount++;else if(code==5)FrontCount++;
        LastCode=code;LastSource=source;Recent=(code==5?"前侧键":"后侧键")+" · "+source;
    }
    public void Dispose(){
        watching=false;EndRead();reconnect.Reset();
        if(sink==null)return;
        RegisterRawInputDevices(new[]{new Registration{page=1,usage=2,flags=1}},1,(uint)Marshal.SizeOf<Registration>());
        sink.RemoveHook(Receive);sink.Dispose();sink=null;
    }
    internal static bool SelfTest(string dir){
        var a=ParseId(@"HID#VID_046d&PID_c548&MI_00#test-serial");
        using var p=new MouseProfiles(dir);
        var m=p.For(a);m.Front=1;m.Back=2;m.LocalBack=3;
        if(a!="046D:C548"||m.Pick(4,false)!=0||m.Pick(5,true)!=1||!p.Save())return false;
        m.Local=true;
        if(m.Pick(4,false)!=3||ParseId("unrecognized")!=Default
            ||ParseId("HID#VID&0002046D_PID&B034#example")!=LogitechPort.Bluetooth)return false;
        if(!p.WantsDirect(a)||p.WantsDirect("046D:C08B"))return false;
        m.Direct=false;
        if(p.WantsDirect(a))return false;
        using var loaded=new MouseProfiles(dir);
        return loaded.For(a).Pick(4,true)==2&&!File.ReadAllText(p.path).Contains("test-serial")
            && Marshal.SizeOf<Report>()==48&&MouseReconnect.SelfTest()&&ThumbQueue.SelfTest();
    }
}
