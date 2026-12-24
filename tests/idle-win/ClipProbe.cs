using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace ScreenWeave;
// Compiled only in the temporary test project. All events use the normal native ABI.
sealed partial class Engine {
    internal Engine(ulong testHandle){handle=testHandle;}
    internal JsonObject? Next(uint millis)=>Decode(sw_wait(handle,millis));
}
static class ClipProbe {
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr CreateWindowStation(string name,uint flags,uint access,IntPtr security);
    [DllImport("user32",SetLastError=true)] static extern bool SetProcessWindowStation(IntPtr station);
    [DllImport("user32")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,uint flags,uint access,IntPtr security);
    [DllImport("user32")] static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct StartupInfo {
        public int cb;
        public string? reserved,desktop,title;
        public int x,y,width,height,charsX,charsY,fill,flags;
        public short show,reservedSize;
        public IntPtr reservedPtr,input,output,error;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct TestProcess {public IntPtr process,thread;public uint processId,threadId;}
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateProcess(string path,StringBuilder command,IntPtr a,IntPtr b,bool inherit,uint flags,
                                    IntPtr environment,string? dir,ref StartupInfo startup,out TestProcess info);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr handle,uint timeout);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr handle,out int code);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool GetUserObjectInformation(IntPtr h,int key,StringBuilder info,int size,out int required);
    [DllImport("user32")] static extern uint GetClipboardSequenceNumber();
    static void Require(bool ok,string detail){if(!ok)throw new Exception(detail);}
    static void Win(bool ok){if(!ok)throw new Win32Exception(Marshal.GetLastWin32Error());}
    static void PrivateStation(string expected) {
        var s=new StringBuilder(260);
        Win(GetUserObjectInformation(GetProcessWindowStation(),2,s,s.Capacity*2,out _));
        Require(s.ToString().Equals(expected,StringComparison.OrdinalIgnoreCase),"test requires a private window station");
    }
    [STAThread]
    static int Main(string[] args){
        string log=args[0];
        void Report(string text)=>File.AppendAllText(log,text+Environment.NewLine);
        try{
            if(args.Length==2){
                string key=args[1];
                Require(Guid.TryParseExact(key,"N",out _),"Invalid probe name");
                PrivateStation("SWProbe"+key);
                var label=new StringBuilder(260);
                Win(GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()),2,label,label.Capacity*2,out _));
                Require(label.ToString()=="Desk"+key,"test requires a private desktop");
                Report("Private window station and desktop confirmed. No desktop hooks.");
                var ui=Dispatcher.CurrentDispatcher;int status=1;
                ui.BeginInvoke(new Action(async ()=>{
                    try{PrivateStation("SWProbe"+key);await Run(ui,Report);status=0;}
                    catch(Exception e){Report(e.ToString());}
                    finally{ui.BeginInvokeShutdown(DispatcherPriority.Normal);}
                }));
                Dispatcher.Run();return status;
            }
            // STA initializes OLE before Main, so the test process must start on
            // the new desktop. The parent owns it until the child exits.
            var id=Guid.NewGuid().ToString("N");
            var name="SWProbe"+id;
            IntPtr station=CreateWindowStation(name,1,0x2000000,IntPtr.Zero);
            Win(station!=IntPtr.Zero);Win(SetProcessWindowStation(station));
            PrivateStation(name);
            var desk=CreateDesktop("Desk"+id,IntPtr.Zero,IntPtr.Zero,0,0x2000000,IntPtr.Zero);
            Win(desk!=IntPtr.Zero);
            string exe=Environment.ProcessPath!;
            var startup=new StartupInfo{cb=Marshal.SizeOf<StartupInfo>(),desktop=name+"\\Desk"+id};
            var command=new StringBuilder("\""+exe+"\" \""+Path.GetFullPath(log)+"\" "+id);
            Win(CreateProcess(exe,command,IntPtr.Zero,IntPtr.Zero,false,0,IntPtr.Zero,null,ref startup,out var child));
            CloseHandle(child.thread);
            try{
                Require(WaitForSingleObject(child.process,35000)==0,"isolated clipboard test timed out");
                Win(GetExitCodeProcess(child.process,out int code));return code;
            }finally{CloseHandle(child.process);}
        }catch(Exception e){Report(e.ToString());return 1;}
    }
    static async Task Run(Dispatcher ui,Action<string> log){
        var temp=Directory.CreateTempSubdirectory("sw-wpf-clip-");
        ulong[] handles=Array.Empty<ulong>();
        try{
            var set=Engine.Call(0,new{op="idle_fixture",dir=temp.FullName});
            handles=set["handles"]!.AsArray().Select(n=>n!.GetValue<ulong>()).ToArray();
            var a=new Engine(handles[1]);var b=new Engine(handles[0]);
            var v=a.Send(new{op="state"});string me=v.S("id"),other=b.Send(new{op="state"}).S("id");
            var board=new ClipboardBridge(a,ui);board.Notify=_=>{};
            JsonObject? Read(Engine engine,string kind,int ms=2300){
                var sw=Stopwatch.StartNew();
                while(sw.ElapsedMilliseconds<ms){
                    var evt=engine.Next(25);if(evt?.S("kind")==kind)return evt;
                }
                return null;
            }
            JsonObject Wait(Engine engine,string kind)=>Read(engine,kind)??throw new Exception("Missing "+kind);
            void Text(string text){
                Require(b.Send(new{op="share",type="text",to=me,text,manual=true}).B("ok"),"send text");
                board.Receive(Wait(a,"clip_text"));
            }
            void Send(bool manual){
                board.Read(new JsonObject{{"to",other},{"epoch",v.O("layout").S("epoch")},{"manual",manual},
                    {"allow",new JsonArray("text","image","files")}});
            }
            void Protected(){
                var d=new DataObject();d.SetText("kept");
                d.SetData("CanIncludeInClipboardHistory",new MemoryStream(new byte[4]));Clipboard.SetDataObject(d,true);
            }
            Clipboard.SetText("earlier");board.UpdateSession(v);
            const string sample="剪贴板 · 中文🟣 123";
            Clipboard.SetText(sample);Send(false);
            Require(Read(b,"clip_text",210)==null,"manual text required");Send(true);
            Require(Wait(b,"clip_text").S("text")==sample,"manual Unicode round trip");
            Text("not local");Clipboard.SetText("local first");await Task.Delay(290);
            Require(Clipboard.GetText()=="local first","new local copy must win");
            var count=GetClipboardSequenceNumber();Text("local first");await Task.Delay(290);
            Require(count==GetClipboardSequenceNumber(),"unnecessary duplicate");
            Text("ready");await Task.Delay(290);
            Require(Clipboard.GetText()=="ready"&&Clipboard.ContainsData("ScreenWeave.LocalCopy.1"),"origin marker");
            Protected();Send(true);Require(Read(b,"clip_text",210)==null,"sensitive outbound");
            Text("skipped");await Task.Delay(290);Require(Clipboard.GetText()=="kept","sensitive inbound");
            log("PASS manual Unicode, local priority, duplicate, origin marker and protected clips");
            var src=Path.Combine(temp.FullName,"sample.png");
            var bytes=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
            File.WriteAllBytes(src,bytes);
            JsonObject Download(){
                Require(b.Send(new{op="share",type="image",to=me,manual=true,paths=new[]{src}}).B("ok"),"send image");
                board.BeginImage(Wait(a,"clip_begin"));return Wait(a,"clip_image");
            }
            Clipboard.SetText("before");var delayed=Download();Clipboard.SetText("new local");board.Receive(delayed);
            await Task.Delay(290);Require(Clipboard.GetText()=="new local"&&!File.Exists(delayed.S("path")),"late image");
            var old=Download();Text("new remote");board.Receive(old);await Task.Delay(290);
            Require(Clipboard.GetText()=="new remote"&&!File.Exists(old.S("path")),"obsolete image");
            var latest=Download();board.Receive(latest);await Task.Delay(340);
            Require(Clipboard.GetData("PNG") is MemoryStream png&&png.ToArray().SequenceEqual(bytes),"PNG round trip");
            Require(!File.Exists(latest.S("path")),"image cleanup");
            Clipboard.SetText("retain");Text("paused");a.Send(new{op="pause",paused=true});await Task.Delay(290);
            Require(Clipboard.GetText()=="retain","pause must stop pending text");
            log("PASS late PNG, supersession, PNG round trip, cache cleanup, pause");
        }finally{
            foreach(var h in handles)Engine.Call(h,new{op="close"});
            temp.Delete(true);
        }
    }
}
