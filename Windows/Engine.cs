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
        var r=Call(0,new{op="open",dir,inbox,identity=Identity(dir,local),os="Windows",file_inbox=true,receiver_ready=local,name=Environment.MachineName,addr=local?"127.0.0.1:0":"",discover=!local,displays=Displays.Read()});
        handle=r["handle"]?.GetValue<ulong>()??0;
        if(handle==0)throw new Exception(r.S("error","后台启动失败"));
    }
    internal void Listen(Dispatcher ui,Action<JsonObject> process) {
        var h=handle;
        new Thread(()=>{
            while(!stopped){
                var msg=Decode(sw_wait(h,10000));if(msg==null||stopped)continue;
                // Backpressure keeps stale input from accumulating in the UI dispatcher.
                long queued=Environment.TickCount64;
                try{ui.Invoke(()=>{
                    if(stopped)return;
                    if(Environment.TickCount64-queued>450 && (msg.S("kind")=="input"||
                        msg.S("kind")=="motion"&&!msg.B("warp")))msg["kind"]="native_late";
                    process(msg);
                },DispatcherPriority.Input);}
                catch(TaskCanceledException){break;}
                catch(InvalidOperationException)when(stopped){break;}
            }
        }){IsBackground=true,Name="ScreenWeave events"}.Start();
    }
    public void Dispose(){if(stopped)return;stopped=true;Send(new{op="close"});handle=0;}
}
