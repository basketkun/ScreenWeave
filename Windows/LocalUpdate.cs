using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace ScreenWeave;

// Explicit same-account updates for locally installed test builds. The pipe
// accepts a version and digest only, never a path, arbitrary arguments or URLs.
internal sealed class LocalUpdate : IDisposable {
    const string Exe="ScreenWeave.Desktop.exe";
    static readonly string Root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs");
    static readonly string[] Files={Exe,"ScreenWeave.Desktop.dll","ScreenWeave.Desktop.deps.json",
        "ScreenWeave.Desktop.runtimeconfig.json","screenweave.dll","ScreenWeave.Bluetooth.exe"};
    readonly CancellationTokenSource closed=new();
    static string Name(int pid)=>"ScreenWeave.LocalUpdate."+pid;
    static string Folder(Version v)=>Path.Combine(Root,"ScreenWeave-Test-"+v);
    static string App(Version v)=>Path.Combine(Folder(v),Exe);
    static bool IsVersion(string s,out Version v){
        if(Version.TryParse(s,out var parsed)&&parsed.Revision>=0&&s==parsed.ToString()&&s.Length<=32){
            v=parsed;return true;
        }
        v=new Version();return false;
    }
    static bool Plain(string path)=>(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
    static bool IsTrial(string? path,out Version v){
        v=new Version();
        if(path==null||!IsVersion(FileVersionInfo.GetVersionInfo(path).FileVersion??"",out v))return false;
        return string.Equals(path,App(v),StringComparison.OrdinalIgnoreCase)&&Plain(Folder(v))&&Plain(path);
    }
    // The per-user trial updater always uses a versioned Programs folder.
    // This is intentionally distinct from arbitrary portable copies.
    internal static bool ManagedTrial(){
        try{return IsTrial(Environment.ProcessPath,out _);}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){return false;}
    }
    static string Digest(string dir){
        var items=Directory.GetFileSystemEntries(dir);
        if(!Plain(dir)||items.Length!=Files.Length)throw new InvalidDataException();
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach(string file in Files){
            string path=Path.Combine(dir,file);
            if(!Plain(path))throw new InvalidDataException();
            using var stream=File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    // Replacing the desktop would also end the local user's UAC grant.
    // A background update must never make them approve the same session twice.
    internal static bool Idle(JsonObject s,bool adminInUse)=>!adminInUse&&s.S("id").Length>0&&s.B("active")&&
        !s.B("remote")&&!s.B("screen_off")&&!s.B("suspended")&&!s.B("cursor_locked")&&
        !s.B("halted")&&!s.B("pairing")&&!s.B("input_busy")&&
        !s.A("transfers").Any()&&!s.A("pending").Any();
    internal static LocalUpdate? Listen(Dispatcher ui, Func<bool> idle, Action shutdown){
        try{
            if(!IsTrial(Environment.ProcessPath,out var current))return null;
            var instance=new LocalUpdate();
            _=Task.Run(()=>instance.Serve(ui,idle,shutdown,current,instance.closed.Token));
            return instance;
        }catch{return null;}
    }
    async Task Serve(Dispatcher ui,Func<bool> idle,Action shutdown,Version current,CancellationToken stop){
        while(!stop.IsCancellationRequested){
            try{
                using var pipe=new NamedPipeServerStream(Name(Environment.ProcessId),PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop);
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                byte[] header=new byte[1];
                await pipe.ReadExactlyAsync(header,timeout.Token);
                if(header[0]>97||header[0]<72)continue;
                byte[] data=new byte[header[0]];
                await pipe.ReadExactlyAsync(data,timeout.Token);
                var request=Encoding.ASCII.GetString(data).Split(' ');
                if(request.Length!=2||!IsVersion(request[0],out var candidate)||candidate<=current||
                   request[1].Length!=64||!IsTrial(App(candidate),out var actual)||actual!=candidate||
                   Digest(Folder(candidate))!=request[1])continue;
                bool accepted=await ui.InvokeAsync(()=>{
                    if(stop.IsCancellationRequested||timeout.IsCancellationRequested||
                       !idle())return false;
                    // The candidate starts in this desktop session, then waits for
                    // our clean shutdown. The active process is never force-killed.
                    var next=new ProcessStartInfo(App(candidate)){UseShellExecute=false,WorkingDirectory=Folder(candidate)};
                    next.ArgumentList.Add("--take-over");
                    next.ArgumentList.Add(Environment.ProcessId.ToString());
                    next.ArgumentList.Add(current.ToString());
                    using var child=Process.Start(next);
                    return child!=null;
                });
                try{await pipe.WriteAsync(new byte[]{accepted?(byte)1:(byte)0},timeout.Token);}
                finally{if(accepted)_=ui.BeginInvoke(shutdown);}
                if(accepted)return;
            }catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
            catch(Exception e)when(e is IOException or UnauthorizedAccessException or OperationCanceledException
                or InvalidOperationException or System.ComponentModel.Win32Exception or CryptographicException or InvalidDataException){
                if(stop.IsCancellationRequested)return;
                await Task.Delay(250);
            }
        }
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint processId);
    // The same user can run a deployment shell whose default object owner is
    // a group. An unattended request to the normal desktop must still match
    // the actual user SID, the validated running image and its live PID.
    // The desktop server always uses CurrentUserOnly. No rights are granted.
    static bool MatchesDesktop(int expected,uint actual,SecurityIdentifier? user,IdentityReference? owner)=>
        expected>0 && actual==expected && user!=null && user.Equals(owner);
    static NamedPipeClientStream ConnectToDesktop(Process old){
        using var caller=WindowsIdentity.GetCurrent();
        using var self=Process.GetCurrentProcess();
        bool fromDeployment=self.Id!=old.Id&&self.SessionId==0
            &&old.SessionId>0&&caller.User!=null&&caller.Owner!=null&&!caller.Owner.Equals(caller.User);
        var pipe=new NamedPipeClientStream(".",Name(old.Id),
            PipeDirection.InOut,
            PipeOptions.Asynchronous|(fromDeployment?PipeOptions.None:PipeOptions.CurrentUserOnly),
            TokenImpersonationLevel.Identification,HandleInheritability.None);
        try{
            pipe.Connect(2500);
            if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out var actual)||old.HasExited||actual!=old.Id)
                throw new UnauthorizedAccessException();
            if(fromDeployment&&!MatchesDesktop(old.Id,actual,caller.User,
                pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
                throw new UnauthorizedAccessException();
            return pipe;
        }catch{pipe.Dispose();throw;}
    }
    internal static int Request(int pid){
        try{
            if(!IsTrial(Environment.ProcessPath,out var next))return 2;
            using var old=Process.GetProcessById(pid);
            if(!IsTrial(old.MainModule?.FileName,out var current)||next<=current)return 2;
            using var pipe=ConnectToDesktop(old);
            var bytes=Encoding.ASCII.GetBytes(next+" "+Digest(Folder(next)));
            pipe.WriteByte(checked((byte)bytes.Length));pipe.Write(bytes);pipe.Flush();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var reply=new byte[1];
            pipe.ReadExactlyAsync(reply,timeout.Token).AsTask().GetAwaiter().GetResult();
            return reply[0]==1?0:3;
        }catch(UnauthorizedAccessException){return 6;}
        catch(TimeoutException){return 7;}
        catch{return 4;}
    }
    // One-time migration for the last build without a receiver. This path is
    // used only by a locally staged shortcut on a normal interactive launch.
    // Check the old build's read-only status before signalling its quit event.
    static bool LegacyReady(JsonObject? state)=>state!=null&&state.B("ok")&&state.B("active")&&
        state.B("source")&&state["remote"]?.GetValue<bool>()==false&&state["locked"]?.GetValue<bool>()==false;
    static async Task<bool> LegacyIdle(){
        using var deadline=new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var token=deadline.Token;
        string path=Path.Combine(Engine.Folder,"agent-session.json");
        if(!Plain(path)||new FileInfo(path).Length>4096)return false;
        var info=JsonNode.Parse(await File.ReadAllTextAsync(path,token))?.AsObject();
        if(info==null||info.S("ticket").Length==0)return false;
        using var client=new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback,info.I("port"),token);
        using var io=client.GetStream();
        var line=JsonSerializer.Serialize(new{ticket=info.S("ticket"),action="input_health"})+"\n";
        await io.WriteAsync(Encoding.UTF8.GetBytes(line),token);
        byte[] reply=new byte[4096];int count=0;
        while(count<reply.Length){
            int n=await io.ReadAsync(reply.AsMemory(count),token);
            if(n==0)return LegacyReady(JsonNode.Parse(reply.AsSpan(0,count))?.AsObject());
            count+=n;
        }
        return false;
    }
    internal static bool Migrate(string[] args,Mutex singleton,out string? fallback){
        fallback=null;
        if(args.Length!=2||args[1]!="0.3.5.2")return false;
        return MigrateFrom(new Version(args[1]),singleton,@"Local\ScreenWeave_ExitForUpdate",
            ()=>LegacyIdle().GetAwaiter().GetResult(),out fallback);
    }
    internal static bool MigrateFrom(Version expected,Mutex singleton,string quitEvent,Func<bool> idle,out string? fallback){
        fallback=null;
        try{
            if(!IsTrial(Environment.ProcessPath,out var current)||current<=expected)return false;
            using var self=Process.GetCurrentProcess();
            using var old=Process.GetProcessesByName(self.ProcessName)
                .SingleOrDefault(p=>p.Id!=self.Id&&p.SessionId==self.SessionId);
            if(old==null||!IsTrial(old.MainModule?.FileName,out var previous)||previous!=expected)return false;
            _=Digest(Folder(current));
            using var exit=EventWaitHandle.OpenExisting(quitEvent);
            if(!idle()||old.HasExited)return false;
            exit.Set();
            if(!old.WaitForExit(6500))return false;
            try{if(!singleton.WaitOne(2500))return false;}catch(AbandonedMutexException){}
            fallback=App(previous);return true;
        }catch{return false;}
    }
    internal static bool WaitForPrevious(string[] args,out string? fallback){
        fallback=null;
        if(args.Length!=3||!int.TryParse(args[1],out int pid)||pid<=0||pid==Environment.ProcessId||
            !IsVersion(args[2],out var previous)||!IsTrial(Environment.ProcessPath,out var current)||
            previous>=current||!IsTrial(App(previous),out var known)||known!=previous)return false;
        try{
            using var old=Process.GetProcessById(pid);
            using var self=Process.GetCurrentProcess();
            try{
                if(old.SessionId!=self.SessionId||
                   !string.Equals(old.MainModule?.FileName,App(previous),StringComparison.OrdinalIgnoreCase)
                   ||!old.WaitForExit(10000))return false;
            }catch(System.ComponentModel.Win32Exception)when(old.HasExited){}
        }catch(ArgumentException){/* previous process has already exited */}
        catch(InvalidOperationException){/* previous process has already exited */}
        fallback=App(previous);return true;
    }
    internal static void Restore(string? path){
        if(path==null)return;
        try{using var p=Process.Start(new ProcessStartInfo(path,"--background"){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(path)!});}catch{}
    }
    public void Dispose()=>closed.Cancel();
    internal static bool SelfTest(string temp){
        var user=new SecurityIdentifier(WellKnownSidType.LocalServiceSid,null);
        var other=new SecurityIdentifier(WellKnownSidType.NetworkServiceSid,null);
        if(!MatchesDesktop(71,71,user,user)||MatchesDesktop(71,71,user,other)||
           MatchesDesktop(71,72,user,user)||MatchesDesktop(71,71,null,null)||
           MatchesDesktop(0,0,user,user))return false;
        if(IsVersion("1.2.3.4/extra",out _)||IsVersion("1.2",out _)||!IsVersion("0.3.5.2",out _))return false;
        var s=new JsonObject{{"id","test"},{"active",true}};
        if(!Idle(s,false)||Idle(s,true)||Idle(new JsonObject{{"id","test"}},false))return false;
        foreach(var k in new[]{"remote","screen_off","suspended","input_busy","halted","pairing","cursor_locked"}){
            s[k]=true;if(Idle(s,false))return false;s[k]=false;
        }
        foreach(var k in new[]{"transfers","pending"}){
            s[k]=new JsonArray(new JsonObject{{"started",false}});
            if(Idle(s,false))return false;s.Remove(k);
        }
        var legacy=new JsonObject{{"ok",true},{"active",true},{"source",true},{"remote",false},{"locked",false}};
        if(!LegacyReady(legacy)||LegacyReady(null))return false;
        foreach(var k in new[]{"ok","active","source","remote","locked"}){
            bool value=legacy.B(k);legacy[k]=!value;
            if(LegacyReady(legacy))return false;
            legacy.Remove(k);if(LegacyReady(legacy))return false;
            legacy[k]=value;
        }
        var dir=Path.Combine(temp,"test-package");Directory.CreateDirectory(dir);
        foreach(var file in Files)File.WriteAllText(Path.Combine(dir,file),file);
        string digest=Digest(dir);
        File.AppendAllText(Path.Combine(dir,Exe),"changed");
        if(Digest(dir)==digest)return false;
        File.WriteAllText(Path.Combine(dir,"extra"),"");
        try{Digest(dir);return false;}catch(InvalidDataException){return true;}
    }
}
