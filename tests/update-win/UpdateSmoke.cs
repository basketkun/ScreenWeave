using System;
using System.IO;
using System.Threading;
using System.Windows.Threading;

namespace ScreenWeave;

// Alternate test entry point. Runs only the local updater and dispatcher.
// No desktop hooks, WPF window, device settings, networking or clipboard.
static class UpdateSmoke {
    static string Result=>Path.Combine(Path.GetTempPath(),"sw-update-check-"+Environment.ProcessId);
    static string Endpoint(string pid)=>@"Local\ScreenWeave_QA_"+pid;
    [STAThread]static int Main(string[] args){
        if(args.Length==1&&args[0]=="--legacy"){
            string name=Endpoint(Environment.ProcessId.ToString());
            using var held=new Mutex(true,name+"_mutex");
            using var quit=new EventWaitHandle(false,EventResetMode.AutoReset,name+"_exit");
            File.WriteAllText(Result+".started","ready");
            bool signalled=quit.WaitOne(TimeSpan.FromSeconds(35));
            held.ReleaseMutex();
            return signalled?0:13;
        }
        if(args.Length==4&&args[0]=="--migrate"){
            string name=Endpoint(args[1]);
            using var held=Mutex.OpenExisting(name+"_mutex");
            bool done=LocalUpdate.MigrateFrom(new Version(args[2]),held,name+"_exit",()=>args[3]=="idle",out var fallback);
            if(!done)return 3;
            held.ReleaseMutex();
            return fallback!=null?0:14;
        }
        if(args.Length==2&&args[0]=="--request-update")return LocalUpdate.Request(int.Parse(args[1]));
        if(args.Length==3&&args[0]=="--take-over"){
            if(!LocalUpdate.WaitForPrevious(args,out var previous)||previous==null)return 12;
            File.WriteAllText(Path.Combine(Path.GetTempPath(),"sw-update-check-"+args[1]+".ready"),"PASS");return 0;
        }
        if(args.Length!=1||args[0]!="--fixture")return 10;
        var ui=Dispatcher.CurrentDispatcher;
        using var service=LocalUpdate.Listen(ui,()=>File.Exists(Result+".idle"),()=>ui.InvokeShutdown());
        if(service==null)return 11;
        var guard=new DispatcherTimer{Interval=TimeSpan.FromSeconds(35)};
        guard.Tick+=(_,_)=>ui.InvokeShutdown();guard.Start();
        File.WriteAllText(Result+".started","ready");
        Dispatcher.Run();
        return 0;
    }
}
