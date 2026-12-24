using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Text.Json.Nodes;

namespace ScreenWeave;
static class Displays {
    [StructLayout(LayoutKind.Sequential)] internal struct Rect {public int L,T,R,B;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct MonitorInfo{
        public int cb;public Rect rect,work;public int flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string name;
    }
    [StructLayout(LayoutKind.Sequential)]struct Luid{public uint low;public int high;}
    [StructLayout(LayoutKind.Sequential)]struct Source{public Luid adapter;public uint id,mode,flags;}
    [StructLayout(LayoutKind.Sequential)]struct Target{public Luid adapter;public uint id,mode,tech,rotation,scaling,numerator,denominator,scan;public int available;public uint flags;}
    [StructLayout(LayoutKind.Sequential)]struct DisplayPath{public Source source;public Target target;public uint flags;}
    [StructLayout(LayoutKind.Explicit,Size=64)]struct Mode{[FieldOffset(0)]public uint type;}
    [StructLayout(LayoutKind.Sequential)]struct Header{public uint type,size;public Luid adapter;public uint id;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct SourceName{public Header h;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)]public string gdi;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct TargetName{public Header h;public uint flags,tech;public ushort maker,product;public uint connector;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)]public string friendly;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string path;
    }
    delegate bool EnumProc(IntPtr h,IntPtr dc,ref Rect r,IntPtr user);
    [DllImport("user32")]static extern bool EnumDisplayMonitors(IntPtr dc,IntPtr clip,EnumProc proc,IntPtr data);
    [DllImport("user32",CharSet=CharSet.Unicode)]static extern bool GetMonitorInfo(IntPtr h,ref MonitorInfo info);
    [DllImport("shcore")]static extern int GetDpiForMonitor(IntPtr h,int type,out uint x,out uint y);
    [DllImport("user32")]static extern int GetDisplayConfigBufferSizes(uint flags,out uint paths,out uint modes);
    [DllImport("user32")]static extern int QueryDisplayConfig(uint flags,ref uint paths,[Out]DisplayPath[] path,ref uint modes,[Out]Mode[] mode,IntPtr topology);
    [DllImport("user32",EntryPoint="DisplayConfigGetDeviceInfo")]static extern int DeviceSource(ref SourceName request);
    [DllImport("user32",EntryPoint="DisplayConfigGetDeviceInfo")]static extern int DeviceTarget(ref TargetName request);
    [DllImport("user32")]static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int height,uint flags);
    [DllImport("user32")]internal static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    private record Panel(string Id,string Name,int Rotation,string? Serial=null);
    internal record Screen(string id,string name,int x,int y,int w,int h,int pixels_w,int pixels_h,double scale,int rotation,bool primary,string[] mirrors,bool ambiguous);
    static Dictionary<string,List<Panel>> Paths(){
        var groups=new Dictionary<string,List<Panel>>(StringComparer.OrdinalIgnoreCase);
        const uint active=2;
        for(int tries=0;tries<3;tries++){
            if(GetDisplayConfigBufferSizes(active,out var n,out var k)!=0||n==0||n>128||k>512)break;
            var paths=new DisplayPath[n];var modes=new Mode[k];
            int status=QueryDisplayConfig(active,ref n,paths,ref k,modes,IntPtr.Zero);
            if(status==122)continue;if(status!=0)break;
            foreach(var path in paths.Take((int)n)){
                SourceName s=new(){h=new(){type=1,size=(uint)Marshal.SizeOf<SourceName>(),id=path.source.id,adapter=path.source.adapter}};
                TargetName t=new(){h=new(){type=2,size=(uint)Marshal.SizeOf<TargetName>(),id=path.target.id,adapter=path.target.adapter}};
                if(DeviceSource(ref s)!=0||DeviceTarget(ref t)!=0)continue;
                string id=string.IsNullOrEmpty(t.path)?s.gdi:t.path;
                string name=string.IsNullOrWhiteSpace(t.friendly)?s.gdi:t.friendly;
                if(!groups.TryGetValue(s.gdi,out var g))groups[s.gdi]=g=new();
                g.Add(new Panel(id,name,Math.Clamp((int)path.target.rotation-1,0,3)*90,MonitorIdentity.FromPath(t.path)));
            }
            break;
        }
        return groups;
    }
    internal static List<Screen> Read(){
        var groups=Paths();var list=new List<Screen>();
        EnumDisplayMonitors(IntPtr.Zero,IntPtr.Zero,(IntPtr h,IntPtr dc,ref Rect bounds,IntPtr tag)=>{
            MonitorInfo info=new(){cb=Marshal.SizeOf<MonitorInfo>()};
            if(!GetMonitorInfo(h,ref info))return true;
            var group=groups.GetValueOrDefault(info.name)??new();
            var p=group.FirstOrDefault()??new Panel(info.name,"显示器 "+(list.Count+1),0);
            bool stable=p.Serial!=null&&groups.Values.SelectMany(x=>x).Count(x=>x.Serial==p.Serial)==1;
            var id=stable?p.Serial!:MonitorIdentity.Digest(p.Id);
            if(list.Any(item=>item.id==id)){id=MonitorIdentity.Digest(p.Id+"-"+info.name);stable=false;}
            var r=info.rect;
            double scale=GetDpiForMonitor(h,0,out uint dpi,out _)==0?dpi/96.0:1;
            list.Add(new(id,p.Name,r.L,r.T,r.R-r.L,r.B-r.T,r.R-r.L,r.B-r.T,scale,p.Rotation,(info.flags&1)!=0,
                group.Skip(1).Select(t=>t.Name).ToArray(),group.Count==0||!stable&&groups.Values.SelectMany(x=>x).Count(x=>x.Name==p.Name)>1));
            return true;
        },IntPtr.Zero);
        return list.OrderByDescending(d=>d.primary).ThenBy(d=>d.x).ThenBy(d=>d.y).ToList();
    }
    internal static void Identify(JsonObject state){
        var screens=state.O("layout").A("screens").ToList();
        foreach(var d in Read()){
            var n=screens.FindIndex(s=>s.S("node")==state.S("id")&&s.S("id")==d.id)+1;
            var p=new StackPanel{VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center};
            p.Children.Add(new TextBlock{Text=n.ToString(),Foreground=Brushes.White,FontSize=66,HorizontalAlignment=HorizontalAlignment.Center});
            p.Children.Add(new TextBlock{Text=d.name,Foreground=Brushes.White,FontSize=15,HorizontalAlignment=HorizontalAlignment.Center});
            var w=new Window{ShowInTaskbar=false,ShowActivated=false,Topmost=true,WindowStyle=WindowStyle.None,AllowsTransparency=true,
                Width=240,Height=168,Background=Brushes.Transparent,Content=new Border{Background=new SolidColorBrush(Color.FromArgb(215,22,25,32)),CornerRadius=new(22),Child=p}};
            w.Show();int width=(int)(240*d.scale),height=(int)(168*d.scale);
            SetWindowPos(new WindowInteropHelper(w).Handle,new IntPtr(-1),d.x+(d.w-width)/2,d.y+(d.h-height)/2,width,height,0x0010);
            var t=new DispatcherTimer{Interval=TimeSpan.FromSeconds(2.6)};t.Tick+=(_,_)=>{t.Stop();w.Close();};t.Start();
        }
    }
}
