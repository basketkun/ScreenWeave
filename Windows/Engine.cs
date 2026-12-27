using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Threading;

namespace ScreenWeave;
static class Json {
    internal static string S(this JsonNode? j,string k,string fallback="") => j?[k]?.GetValue<string>() ?? fallback;
    internal static bool B(this JsonNode? j,string k) => j?[k]?.GetValue<bool>() ?? false;
    internal static int I(this JsonNode? j,string k) => j?[k]?.GetValue<int>() ?? 0;
    internal static double D(this JsonNode? j,string k) => j?[k] is JsonValue n ? (n.TryGetValue<double>(out var d) ? d : n.GetValue<int>()) : 0;
    internal static JsonObject O(this JsonNode? j,string k) => j?[k] as JsonObject ?? new();
    internal static IEnumerable<JsonObject> A(this JsonNode? j,string k) => (j?[k] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();
    internal static IEnumerable<string> Strings(this JsonNode? j,string k) => (j?[k] as JsonArray)?.Select(n=>n?.GetValue<string>() ?? "") ?? Enumerable.Empty<string>();
}
sealed partial class Engine : IDisposable {
    [DllImport("screenweave.dll",CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sw_call(ulong h,[MarshalAs(UnmanagedType.LPUTF8Str)]string s);
    [DllImport("screenweave.dll",CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sw_wait(ulong h,uint ms);
    [DllImport("screenweave.dll",CallingConvention=CallingConvention.Cdecl)] static extern void sw_free(IntPtr s);
    [DllImport("screenweave.dll",CallingConvention=CallingConvention.Cdecl)] static extern int sw_input(ulong h,int kind,double x,double y,double dx,double dy,int code,int down);
    static JsonObject? Decode(IntPtr p){
        if(p==IntPtr.Zero)return null;
        try{return JsonNode.Parse(Marshal.PtrToStringUTF8(p)!)!.AsObject();}
        finally{sw_free(p);}
    }
    internal static JsonObject Call(ulong handle,object o) => Decode(sw_call(handle,JsonSerializer.Serialize(o))) ?? new JsonObject();
    internal JsonObject Send(object o) => Call(handle,o);
    internal bool Input(int kind,double x=0,double y=0,double dx=0,double dy=0,int code=0,bool down=false) => sw_input(handle,kind,x,y,dx,dy,code,down?1:0)!=0;
    internal static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenWeave");
    // The login-screen service uses a copy protected for LocalSystem. It is
    // released only after the user confirms the one-time Windows prompt.
    internal static string ExportIdentity()=>Identity(Folder,false);
    static string Identity(string dir,bool test) {
        if(test)return Call(0,new{op="identity"}).S("identity");
        var f=Path.Combine(dir,"identity.dpapi");
        if(File.Exists(f))return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(f),null,DataProtectionScope.CurrentUser));
        var key=Call(0,new{op="identity"}).S("identity");
        if(key.Length==0)throw new Exception("无法生成本机身份");
        var bytes=ProtectedData.Protect(Encoding.UTF8.GetBytes(key),null,DataProtectionScope.CurrentUser);
        using(var file=new FileStream(f,FileMode.CreateNew,FileAccess.Write,FileShare.None))file.Write(bytes);
        return key;
    }
    ulong handle;
    volatile bool stopped;
    internal Engine(string? testFolder=null) {
        var local=testFolder!=null;
        var dir=testFolder??Folder;Directory.CreateDirectory(dir);
        var inbox=local?Path.Combine(dir,"inbox"):Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Downloads","屏间");
        string identity=Identity(dir,local);
        // When Windows logs in, the service first stops the boot-time login
        // core and starts its input proxy. Give that handoff time to release
        // the single LAN port instead of failing the desktop launch.
        for(int attempt=0;;attempt++){
            var r=Call(0,new{op="open",dir,inbox,identity,os="Windows",file_inbox=true,receiver_ready=local,name=Environment.MachineName,addr=local?"127.0.0.1:0":"",discover=!local,displays=Displays.Read()});
            handle=r["handle"]?.GetValue<ulong>()??0;
            if(handle!=0)break;
            string error=r.S("error","后台启动失败");
            if(attempt<32&&error.Contains("绑定")){Thread.Sleep(250);continue;}
            throw new Exception(error);
        }
    }
    internal void Listen(Dispatcher ui,Action<JsonObject,long> native,Action<JsonObject> process) {
        var h=handle;
        var delivery=new EventDelivery(ui,native,msg=>{if(!stopped)process(msg);});
        new Thread(()=>{
            while(!stopped){
                var msg=Decode(sw_wait(h,10000));if(msg==null||stopped)continue;
                try{delivery.Accept(msg);}
                catch(TaskCanceledException){break;}
                catch(InvalidOperationException)when(stopped){break;}
            }
        }){IsBackground=true,Name="ScreenWeave events"}.Start();
    }
    public void Dispose(){if(stopped)return;stopped=true;Send(new{op="close"});handle=0;}
}

// DefWindowProc can run a private tracking loop until the next mouse-up.
// Waiting on the WPF dispatcher, even for an unrelated status update, can
// then prevent delivery of the very event the window needs to exit it.
internal sealed class EventDelivery(Dispatcher ui,Action<JsonObject,long> native,Action<JsonObject> display) {
    readonly Dictionary<string,JsonObject> latest=new();
    // The Rust queue is invalidated at a session boundary. Also invalidate
    // events that already left it for a busy WPF dispatcher.
    int generation;
    internal static bool SessionEvent(string kind)=>kind is "agent_scan" or "read_clipboard" or "confirm_file"
        or "clip_begin" or "clip_text" or "clip_image" or "clip_files" or "identify" or "focus";
    internal void Accept(JsonObject message){
        string kind=message.S("kind");
        long queued=Environment.TickCount64;
        if(kind is "native_enter" or "native_poll" or "motion" or "input" or "capture" or "release"){
            // Synchronous delivery on the independent input loop bounds the
            // backlog, keeps native confirmation ordered and never waits on WPF.
            native(message,queued);
            if(kind!="release")return;
        }
        if(ui.HasShutdownStarted){ClipboardBridge.DiscardImage(message);return;}
        if(kind=="invalidate"&&!message.B("clipboard_only"))Interlocked.Increment(ref generation);
        if(kind is "changed" or "progress"){
            string key=kind=="changed"?kind:"progress:"+message.S("id");
            lock(latest){
                if(!latest.TryAdd(key,message)){latest[key]=message;return;}
            }
            ui.BeginInvoke(new Action(()=>{
                JsonObject pending;
                lock(latest){pending=latest[key];latest.Remove(key);}
                display(pending);
            }),DispatcherPriority.Input);
        }else{
            int current=Volatile.Read(ref generation);
            ui.BeginInvoke(new Action(()=>{
                if(current!=Volatile.Read(ref generation)&&SessionEvent(kind)){
                    ClipboardBridge.DiscardImage(message);
                    return;
                }
                // A queued automation request must never act on a later window.
                if(kind!="agent_scan"||Environment.TickCount64-queued<=450)display(message);
            }),DispatcherPriority.Input);
        }
    }
    internal static bool SelfTest(){
        // Hold the real WPF dispatcher without pumping. A synchronous UI
        // dependency here would strand a synthetic held button until timeout.
        using var loop=new InputLoop();
        var uiThread=Dispatcher.CurrentDispatcher;
        int calls=0,held=0;bool invalid=false;
        var observed=new List<string>();
        var delivery=new EventDelivery(uiThread,(m,_)=>loop.Run(()=>{
            if(uiThread.CheckAccess())invalid=true;
            calls++;
            if(m.S("kind")=="input")held+=m.B("down")?1:-1;
            if(m.S("kind")=="release"&&held!=0)invalid=true;
        }),m=>{if(SessionEvent(m.S("kind")))observed.Add(m.S("kind"));});
        var task=Task.Run(()=>{
            void Send(string k,bool down=false)=>delivery.Accept(new JsonObject{{"kind",k},{"down",down}});
            Send("native_enter");Send("input",true);
            for(int i=0;i<500;i++){Send("changed");Send("progress");}
            Send("motion");Send("native_poll");Send("input");Send("release");Send("capture");
            Send("agent_scan");Send("read_clipboard");Send("focus");Send("confirm_file");
            Send("invalidate");Send("identify");
        });
        if(!task.Wait(2500)||invalid||held!=0||calls!=7)return false;
        var frame=new DispatcherFrame();
        uiThread.BeginInvoke(new Action(()=>frame.Continue=false),DispatcherPriority.Background);
        Dispatcher.PushFrame(frame);
        return observed.SequenceEqual(new[]{"identify"});
    }
}
