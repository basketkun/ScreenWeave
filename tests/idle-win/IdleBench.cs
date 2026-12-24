using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;
static class IdleBench{
    [StructLayout(LayoutKind.Sequential)]
    struct Counters{
        public uint size,faults;
        public ulong peakWorkingSet,workingSet,peakPaged,paged,peakNonPaged,nonPaged,pagefile,peakPagefile,privateBytes,privateSet,shared;
    }
    [DllImport("psapi",SetLastError=true)]static extern bool GetProcessMemoryInfo(IntPtr proc,ref Counters output,uint size);
    static double PrivateMiB(Process p){
        var size=(uint)Marshal.SizeOf<Counters>();
        var counter=new Counters{size=size};
        if(!GetProcessMemoryInfo(p.Handle,ref counter,size)||counter.privateSet==0)throw new Exception("Cannot read private working set");
        return counter.privateSet/1048576.0;
    }
    [STAThread]static int Main(string[] args){
        var temp=Directory.CreateTempSubdirectory("sw-idle-");
        var log=args[0];
        var quick=args.Contains("--quick");
        var app=new Program{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var process=Process.GetCurrentProcess();
        void say(string s)=>File.AppendAllText(log,s+Environment.NewLine);
        ulong[] handles=Array.Empty<ulong>();
        async Task Benchmark(){
            int result=1;
            try{
                var fixture=Engine.Call(0,new{op="idle_fixture",dir=temp.FullName});
                handles=fixture["handles"]!.AsArray().Select(n=>n!.GetValue<ulong>()).ToArray();
                if(handles.Length!=3)throw new Exception("fixture failed");
                var h=handles[1];
                app.State=Engine.Call(h,new{op="state"});
                if(!app.State.B("active")||app.Map.A("screens").Count()!=4)throw new Exception("incorrect topology");
                say($"pid={process.Id} nodes=3 screens=4 hooks=false discovery=false network=loopback session={process.SessionId}");
                for(int i=0;i<20;i++){
                    var w=new DeskWindow(app);
                    w.Navigate(i%4);
                    var content=(FrameworkElement)w.Content;
                    content.Width=960;content.Height=682;content.Measure(new Size(960,682));content.Arrange(new Rect(0,0,960,682));
                    content.UpdateLayout();w.Content=null;w.Close();
                    await Task.Delay(90);
                }
                var warm=quick?3:120;var samples=quick?4:60;var trials=quick?1:3;
                say($"cycles=20 private_mib_now={PrivateMiB(process):F2} warmup_s={warm}");
                long bytes()=>Engine.Call(h,new{op="metrics"})["quic_bytes"]!.GetValue<long>();
                for(int trial=1;trial<=trials;trial++){
                    await Task.Delay(1000*warm);
                    long before=bytes();
                    var timer=Stopwatch.StartNew();double c0=process.TotalProcessorTime.TotalSeconds;
                    double total=0,peak=0;
                    for(int i=0;i<samples;i++){
                        await Task.Delay(quick?1000:10000);
                        process.Refresh();double current=PrivateMiB(process);
                        peak=Math.Max(peak,current);total+=current;
                    }
                    var secs=timer.Elapsed.TotalSeconds;
                    var cpu=100*(process.TotalProcessorTime.TotalSeconds-c0)/secs;
                    var bw=(bytes()-before)/secs;
                    app.State=Engine.Call(h,new{op="state"});
                    if(!app.State.B("active")||app.Peers.Count(p=>p.B("ready"))!=2)throw new Exception("lost a peer");
                    say($"trial={trial} seconds={secs:F2} core_pct={cpu:F4} private_mean_mib={total/samples:F3} peak_mib={peak:F3} quic_bytes_s={bw:F1}");
                }
                result=0;say("PASS 3 isolated nodes, 4 screens, 20 settings window cycles");
            }catch(Exception ex){say(ex.ToString());}
            finally{
                foreach(var h in handles)Engine.Call(h,new{op="close"});
                temp.Delete(true);app.Shutdown(result);
            }
        }
        app.Dispatcher.BeginInvoke(new Action(()=>{_=Benchmark();}));
        return app.Run();
    }
}
