using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace ScreenWeave;

// Only the vendor-defined, long report collection for supported mice.
// This is not a keyboard or a raw HID logger. Device interface paths are
// transient. Never serialize a path, device serial or a raw report.
internal sealed class LogitechPort : IDisposable {
    [DllImport("cfgmgr32",CharSet=CharSet.Unicode)]static extern uint CM_Get_Device_Interface_List_SizeW(out uint size,ref Guid id,string? filter,uint flags);
    [DllImport("cfgmgr32",CharSet=CharSet.Unicode)]static extern uint CM_Get_Device_Interface_ListW(ref Guid id,string? filter,[Out]char[] buffer,uint size,uint flags);
    [DllImport("hid")]static extern void HidD_GetHidGuid(out Guid id);
    [DllImport("hid")]static extern bool HidD_GetPreparsedData(SafeFileHandle file,out IntPtr data);
    [DllImport("hid")]static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid")]static extern int HidP_GetCaps(IntPtr data,[Out] ushort[] caps);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]static extern SafeFileHandle CreateFileW(string path,uint access,uint shared,IntPtr attrs,uint mode,uint flags,IntPtr template);
    readonly FileStream io;
    readonly byte slot;
    internal readonly string DeviceId;
    internal byte Controls {get;private set;}
    internal byte Thumb {get;private set;}
    internal int Resolution {get;private set;}=120;
    internal int Direction {get;private set;}=1;
    internal int WheelMode {get;private set;}=-1;
    internal int WheelInvert {get;private set;}
    internal int Back {get;private set;}=-1;
    internal int Front {get;private set;}=-1;
    internal int Gesture {get;private set;}=-1;
    internal const string Bolt="046D:C548",Bluetooth="046D:B034";
    internal string Features=>$"controls={Controls>0} thumb={Thumb>0} back={Back} front={Front} gesture={Gesture} wheel={WheelMode} resolution={Resolution} direction={Direction}";
    LogitechPort(FileStream stream,byte slot,string device){io=stream;this.slot=slot;DeviceId=device;}
    static IEnumerable<(string,string)> Interfaces(){
        HidD_GetHidGuid(out var hid);
        if(CM_Get_Device_Interface_List_SizeW(out uint size,ref hid,null,0)!=0||size<2||size>2_000_000)yield break;
        var target=new char[size];
        if(CM_Get_Device_Interface_ListW(ref hid,null,target,size,0)!=0)yield break;
        foreach(var path in new string(target).Split('\0',StringSplitOptions.RemoveEmptyEntries)){
            var p=path.ToUpperInvariant();
            if(p.Contains("VID_046D&PID_C548"))yield return (path,Bolt);
            else if(p.Contains("VID_046D&PID_B034")||p.Contains("VID&0002046D_PID&B034"))yield return (path,Bluetooth);
        }
    }
    static bool LongReport(string path,Action<string>? status){
        using var h=CreateFileW(path,0,3,IntPtr.Zero,3,0,IntPtr.Zero);
        if(h.IsInvalid||!HidD_GetPreparsedData(h,out var data))return false;
        try{
            var c=new ushort[64];if(HidP_GetCaps(data,c)!=0x110000)return false;
            if(c[1]<0xff00)return false;
            status?.Invoke($"vendor page {c[1]:X4} usage={c[0]} in={c[2]} out={c[3]}");
            return c[1]==0xff00&&c[0]==2&&c[2]==20&&c[3]==20;
        }finally{HidD_FreePreparsedData(data);}
    }
    internal static async Task<LogitechPort?> Find(CancellationToken ct,Action<string>? status=null,
        bool allowBolt=true,bool allowBluetooth=true){
        foreach(var (path,id) in Interfaces()){
            ct.ThrowIfCancellationRequested();
            if(id==Bolt?!allowBolt:!allowBluetooth)continue;
            if(!LongReport(path,status))continue;
            var handle=CreateFileW(path,0xc0000000,3,IntPtr.Zero,3,0x40000000,IntPtr.Zero);
            if(handle.IsInvalid){status?.Invoke("mouse interface busy");handle.Dispose();continue;}
            FileStream? io=null;
            try{
                io=new FileStream(handle,FileAccess.ReadWrite,1,true);
                foreach(var n in id==Bolt?Enumerable.Range(1,6):new[]{255}){
                    ct.ThrowIfCancellationRequested();
                    var port=new LogitechPort(io,(byte)n,id);
                    // Query the standard device name feature, no reconfiguration.
                    var name=await port.Feature(5,ct);
                    if(name==0)continue;
                    var chunk=await port.Get(name,1,ct,0);
                    if(chunk==null)continue;
                    var text=Encoding.ASCII.GetString(chunk,4,16).TrimEnd('\0',' ');
                    if(!text.Contains("MX Master 3S",StringComparison.OrdinalIgnoreCase)){
                        status?.Invoke("different product skipped");continue;
                    }
                    port.Controls=await port.Feature(0x1b04,ct);
                    port.Thumb=await port.Feature(0x2150,ct);
                    if(port.Controls==0&&port.Thumb==0)continue;
                    if(port.Controls!=0){
                        port.Back=await port.Flags(0x53,ct);port.Front=await port.Flags(0x56,ct);port.Gesture=await port.Flags(0xc3,ct);
                    }
                    if(port.Thumb!=0){
                        var info=await port.Get(port.Thumb,0,ct);
                        var mode=await port.Get(port.Thumb,1,ct);
                        if(info!=null){
                            port.Resolution=Math.Max(1,(info[6]<<8)|info[7]);
                            port.Direction=info[8]!=0?1:-1;
                        }
                        if(mode!=null){port.WheelMode=mode[4]&1;port.WheelInvert=mode[5]&1;}
                    }
                    io=null;return port;
                }
            }catch(IOException){status?.Invoke("mouse interface not ready");}
            finally{io?.Dispose();}
        }
        return null;
    }
    async Task<int> Flags(byte control,CancellationToken ct){
        var m=await Get(Controls,2,ct,0,control);
        return m!=null&&m[4]==0&&m[5]==control?m[6]:-1;
    }
    async Task<byte> Feature(int feature,CancellationToken ct){
        var m=await Get(0,0,ct,(byte)(feature>>8),(byte)feature,0);
        return m?[4]??0;
    }
    async Task<byte[]?> Get(byte feature,byte function,CancellationToken ct,params byte[] args){
        using var wait=CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(350);
        var request=new byte[20];request[0]=0x11;request[1]=slot;request[2]=feature;
        request[3]=(byte)((function<<4)|0x0d);
        args.CopyTo(request,4);
        var reply=new byte[20];
        try{
            await io.WriteAsync(request.AsMemory(),wait.Token).ConfigureAwait(false);
            while(await io.ReadAsync(reply.AsMemory(),wait.Token).ConfigureAwait(false)==20){
                if(reply[0]!=0x11||reply[1]!=slot)continue;
                if(reply[2]==feature&&reply[3]==request[3])return reply;
                if(reply[2]==0xff&&reply[3]==feature&&reply[4]==request[3])return null;
            }
        }catch(OperationCanceledException) when(!ct.IsCancellationRequested){}
        return null;
    }
    internal readonly record struct Sample(int Code,bool Down=false,double Delta=0);
    internal sealed class Decoder(byte slot,byte controls,byte thumb,int direction,int resolution){
        int previous,gx,gy;
        static int Value(byte[] data,int start)=>unchecked((short)(data[start]<<8|data[start+1]));
        internal void Decode(byte[] data,Action<Sample> emit){
            if(data.Length!=20||data[0]!=0x11||data[1]!=slot||(data[3]&15)!=0)return;
            if(thumb!=0&&data[2]==thumb&&data[3]==0){
                int d=Value(data,4);if(d==0)return;
                emit(new(0,Delta:Math.Clamp((double)d*direction/Math.Max(1,resolution),-32,32)));
                return;
            }
            if(controls==0||data[2]!=controls)return;
            if(data[3]==0x10&&(previous&4)!=0){
                gx=Math.Clamp(gx+Value(data,4),-32000,32000);gy=Math.Clamp(gy+Value(data,6),-32000,32000);return;
            }
            if(data[3]!=0)return;
            int next=0;
            for(int i=4;i<12;i+=2)next|=Value(data,i) switch{0x53=>1,0x56=>2,0xc3=>4,_=>0};
            var change=next^previous;
            if((change&1)!=0)emit(new(4,(next&1)!=0));
            if((change&2)!=0)emit(new(5,(next&2)!=0));
            if((change&4)!=0){
                if((next&4)!=0){gx=0;gy=0;}
                else{
                    var gesture=Math.Max(Math.Abs(gx),Math.Abs(gy))<70?6:
                        Math.Abs(gx)>Math.Abs(gy)?(gx<0?7:8):(gy<0?9:10);
                    emit(new(gesture,true));
                }
            }
            previous=next;
        }
    }
    internal async Task Read(CancellationToken ct,Action<Sample> emit){
        var decode=new Decoder(slot,Controls,Thumb,Direction*(WheelInvert==1?-1:1),Resolution);
        var data=new byte[20];
        while(await io.ReadAsync(data.AsMemory(),ct).ConfigureAwait(false)==20){
            ct.ThrowIfCancellationRequested();
            decode.Decode(data,emit);
        }
    }
    internal static bool SelfTest(){
        var a=new Decoder(2,10,12,-1,120);
        var b=new byte[20];b[0]=17;b[1]=2;b[2]=10;b[5]=0x56;
        var result=new List<Sample>();
        a.Decode(b,result.Add);a.Decode(b,result.Add);b[5]=0x53;a.Decode(b,result.Add);
        b[5]=0xc3;a.Decode(b,result.Add);b[3]=16;b[5]=120;a.Decode(b,result.Add);
        b[3]=0;b[5]=0;a.Decode(b,result.Add);
        b[2]=12;b[4]=255;b[5]=196;a.Decode(b,result.Add);
        b[1]=1;a.Decode(b,result.Add);b[1]=2;b[3]=8;a.Decode(b,result.Add);
        return result.SequenceEqual(new Sample[]{new(5,true),new(4,true),new(5,false),new(4,false),new(8,true),new(0,Delta:.5)});
    }
    public void Dispose()=>io.Dispose();
}
