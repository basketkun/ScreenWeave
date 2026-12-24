using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace ScreenWeave;

// Classic Bluetooth RFCOMM. The optional low-energy companion advertisement
// in Installer/Beacon.cs serves a different purpose and is never started here.
sealed class Radio(Program app) : IDisposable {
    static readonly Guid Service=new("128c5d96-21d2-482f-8762-6b3d121db713");
    const AddressFamily Bth=(AddressFamily)32;
    const int Rfcomm=3;
    sealed class Point(ulong address,Guid service,uint channel):EndPoint {
        internal readonly ulong Address=address;
        internal readonly uint Channel=channel;
        public override AddressFamily AddressFamily=>Bth;
        internal byte[] Bytes()=>BitConverter.GetBytes((ushort)Bth).Concat(BitConverter.GetBytes(Address))
            .Concat(service.ToByteArray()).Concat(BitConverter.GetBytes(Channel)).ToArray();
        public override SocketAddress Serialize(){
            var b=Bytes();var sa=new SocketAddress(Bth,b.Length);
            for(int i=2;i<b.Length;i++)sa[i]=b[i];
            return sa;
        }
        public override EndPoint Create(SocketAddress sa){
            if(sa.Family!=Bth||sa.Size<30)throw new InvalidDataException();
            var b=Enumerable.Range(0,30).Select(i=>sa[i]).ToArray();
            return new Point(BitConverter.ToUInt64(b,2),new Guid(b.AsSpan(10,16)),BitConverter.ToUInt32(b,26));
        }
        public override string ToString()=>"Bluetooth";
    }
    [StructLayout(LayoutKind.Sequential)] struct DeviceSearch {
        public int Size,Authenticated,Remembered,Unknown,Connected,Inquiry;
        public byte Timeout;public IntPtr RadioHandle;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)] struct Device {
        public int Size;public ulong Address;public uint Class;
        public int Connected,Remembered,Authenticated;
        public long Seen1,Seen2,Used1,Used2;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=248)] public string Name;
    }
    [DllImport("bthprops.cpl")] static extern IntPtr BluetoothFindFirstDevice(ref DeviceSearch search,ref Device device);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindNextDevice(IntPtr handle,ref Device device);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindDeviceClose(IntPtr handle);
    internal static List<(string name,ulong address)> Paired(){
        var result=new List<(string,ulong)>();
        var q=new DeviceSearch{Size=Marshal.SizeOf<DeviceSearch>(),Authenticated=1,Remembered=1,Connected=1};
        var d=new Device{Size=Marshal.SizeOf<Device>(),Name=""};
        var h=BluetoothFindFirstDevice(ref q,ref d);
        if(h==IntPtr.Zero)return result;
        try{do{
            if(d.Authenticated!=0 && d.Address!=0 && !result.Any(p=>p.Item2==d.Address))
                result.Add((string.IsNullOrWhiteSpace(d.Name)?"已配对设备":d.Name,d.Address));
        }while(BluetoothFindNextDevice(h,ref d));}finally{BluetoothFindDeviceClose(h);}
        return result;
    }
    [StructLayout(LayoutKind.Sequential)] struct AddressInfo {
        public IntPtr Local;public int LocalSize;public IntPtr Remote;public int RemoteSize;
        public int Type,Protocol;
    }
    [StructLayout(LayoutKind.Sequential)] struct Query {
        public int Size;public IntPtr Name,ServiceId,Version,Comment;
        public int Namespace;public IntPtr Provider,Context;public int ProtocolCount;
        public IntPtr Protocols,QueryString;public int Count;public IntPtr Addresses;public int Flags;public IntPtr Blob;
    }
    [DllImport("ws2_32.dll",SetLastError=true)]static extern int WSASetServiceW(ref Query q,int operation,int flags);
    static void Register(Point point,bool publish){
        var address=Marshal.AllocHGlobal(30);
        var name=Marshal.StringToHGlobalUni("ScreenWeave");
        var uuid=Marshal.AllocHGlobal(16);
        var info=Marshal.AllocHGlobal(Marshal.SizeOf<AddressInfo>());
        try{
            Marshal.Copy(point.Bytes(),0,address,30);
            Marshal.Copy(Service.ToByteArray(),0,uuid,16);
            Marshal.StructureToPtr(new AddressInfo{Local=address,LocalSize=30,Protocol=Rfcomm,Type=(int)SocketType.Stream},info,false);
            var q=new Query{Size=Marshal.SizeOf<Query>(),Name=name,ServiceId=uuid,Namespace=16,Count=1,Addresses=info};
            if(WSASetServiceW(ref q,publish?0:2,0)!=0 && publish)throw new SocketException(Marshal.GetLastWin32Error());
        }finally{foreach(var p in new[]{address,name,uuid,info})Marshal.FreeHGlobal(p);}
    }
    static Socket NewSocket(){
        var s=new Socket(Bth,SocketType.Stream,(ProtocolType)Rfcomm);
        try{
            s.SetSocketOption((SocketOptionLevel)Rfcomm,(SocketOptionName)unchecked((int)0x80000001),1);
            s.SetSocketOption((SocketOptionLevel)Rfcomm,(SocketOptionName)2,1);
            return s;
        }catch{s.Dispose();throw;}
    }
    internal static bool SelfTest(){
        var p=new Point(1234567890UL,Service,27);
        return ((Point)p.Create(p.Serialize())).Bytes().SequenceEqual(p.Bytes()) &&
            Marshal.SizeOf<Device>()==560 && Marshal.SizeOf<DeviceSearch>()==40 &&
            Marshal.SizeOf<AddressInfo>()==40 && Marshal.SizeOf<Query>()==120;
    }
    Socket? listener,radio;
    TcpClient? loop;
    Point? record;
    int generation;
    string instance="";
    internal string Status{get;private set;}="";
    internal event Action? Changed;
    internal bool Busy=>Status.Length>0;
    void Show(string text){Status=text;Changed?.Invoke();}
    public void Dispose(){
        ++generation;
        Unregister();
        listener?.Dispose();listener=null;
        loop?.Dispose();loop=null;
        radio?.Dispose();radio=null;
        if(instance!=""){app.Core.Send(new{op="bt_close",instance});instance="";}
        Show("");
    }
    void Unregister(){if(record==null)return;try{Register(record,false);}catch{}record=null;}
    internal void Dismiss(){
        if(!app.Peers.Any(d=>d.B("online")&&d.B("bluetooth")))Dispose();
    }
    internal async void Start(ulong? target=null){
        if(Busy)return;
        int n=++generation;
        Show(target==null?"正在等待蓝牙连接 · 90 秒":"正在连接蓝牙…");
        _=Timeout(n,target==null?90:22);
        try{
            if(target==null){
                var server=listener=NewSocket();
                server.Bind(new Point(0,Guid.Empty,uint.MaxValue));server.Listen(1);
                var point=(Point)server.LocalEndPoint!;
                Register(point,true);record=point;
                var client=await Task.Run(server.Accept);
                if(n!=generation){client.Dispose();return;}
                radio=client;
                Unregister();server.Dispose();listener=null;
                var address=((Point)client.RemoteEndPoint!).Address;
                if(!Paired().Any(p=>p.address==address))throw new InvalidOperationException("请先在系统蓝牙中完成配对");
            }else{
                var client=radio=NewSocket();
                await Task.Run(()=>client.Connect(new Point(target.Value,Service,0)));
            }
            if(n!=generation)return;
            var info=app.Core.Send(new{op="bt_open",dial=target.HasValue});
            if(!info.B("ok"))throw new InvalidOperationException(info.S("error"));
            instance=info.S("instance");
            var tcp=loop=new TcpClient(AddressFamily.InterNetwork){NoDelay=true};
            await tcp.ConnectAsync(IPAddress.Loopback,info.I("port"));
            if(n!=generation)return;
            using var pipe=tcp.GetStream();
            await pipe.WriteAsync(Encoding.ASCII.GetBytes(info.S("ticket")));
            if(n!=generation)return;
            using var wire=new NetworkStream(radio!,false);
            Show("蓝牙通道已连接");
            var read=wire.CopyToAsync(pipe,2048);var write=pipe.CopyToAsync(wire,2048);
            await Task.WhenAny(read,write);
            if(n==generation)Dispose();
            try{await Task.WhenAll(read,write);}catch{}
        }catch(Exception ex){
            if(n!=generation)return;
            Dispose();
            app.Notice(ex switch {
                SocketException se=>"蓝牙连接失败（"+se.ErrorCode+"），请确认已配对且对方正在等待",
                InvalidOperationException=>ex.Message,
                _=>"无法使用蓝牙，请检查系统蓝牙和配对状态"
            });
        }
    }
    async Task Timeout(int n,int seconds){
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        if(generation==n&&instance==""){Dispose();app.Notice("等待超时，请在另一端打开蓝牙直连后重试");}
    }
}
