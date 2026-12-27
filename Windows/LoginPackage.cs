using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace ScreenWeave;

internal enum LoginChange { Done, Cancelled, Failed }

// Desktop-side owner of the privileged login component. The embedded
// ScreenWeave.Login.exe is extracted to a private temp folder and started
// elevated (one UAC) to install/update or remove the LocalSystem service.
// The identity travels through a short-lived file inside this user's own
// LocalAppData folder and is deleted afterwards; it is never logged.
internal static class LoginPackage {
    internal const string Image="ScreenWeave.Login.exe";
    const string InstallParent="ScreenWeave.Login";
    const string OffFile="login-input.off";
    const string ServicePrefix="ScreenWeave.Login.";
    static volatile bool busy;
    internal static bool Busy=>busy;
    internal static string DisabledPath=>Path.Combine(Engine.Folder,OffFile);
    internal static bool Disabled=>File.Exists(DisabledPath);

    // Mirrors LoginSvcPaths/LoginSetup in Windows/Installer (inbox CLR code).
    internal static string CurrentSid { get { using var who=WindowsIdentity.GetCurrent(); return who.User?.Value ?? ""; } }
    internal static string ServiceName(string sid)=>ServicePrefix+Hash(sid).Substring(0,12);
    internal static string InstallDir(string sid)=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),InstallParent,sid);
    internal static string DataDir(string sid)=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"ScreenWeave","Login",sid);
    static string Hash(string text){
        var bytes=SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var sb=new StringBuilder(bytes.Length*2);
        foreach(var b in bytes)sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    // Read-only status usable without elevation. Only the protected Program
    // Files copies are probed: the identity in ProgramData is deliberately
    // unreadable to a standard (non-elevated) desktop token, so probing it
    // would always report "not installed" under UAC.
    internal static bool Installed {
        get {
            try{
                string sid=CurrentSid;
                if(sid.Length==0)return false;
                string dir=InstallDir(sid);
                return File.Exists(Path.Combine(dir,Image))&&File.Exists(Path.Combine(dir,"screenweave.dll"));
            }catch{return false;}
        }
    }

    static byte[] ResourceBytes(){
        using var source=Assembly.GetExecutingAssembly().GetManifestResourceStream(Image);
        if(source==null||source.Length<8192||source.Length>64L*1024*1024)throw new InvalidDataException("login resource missing");
        var bytes=new byte[(int)source.Length];
        int off=0;
        while(off<bytes.Length){int n=source.Read(bytes,off,bytes.Length-off);if(n<=0)break;off+=n;}
        if(off!=bytes.Length||bytes[0]!=(byte)'M'||bytes[1]!=(byte)'Z')throw new InvalidDataException("login resource invalid");
        return bytes;
    }

    static (string folder,string exe,string hash) Extract(byte[] bytes){
        string folder=Path.Combine(Path.GetTempPath(),"ScreenWeave.Login-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string exe=Path.Combine(folder,Image);
        try{
            using(var target=new FileStream(exe,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                target.Write(bytes,0,bytes.Length);target.Flush(true);
            }
            using var check=File.Open(exe,FileMode.Open,FileAccess.Read,FileShare.Read);
            var hash=Convert.ToHexString(SHA256.HashData(check));
            return (folder,exe,hash);
        }catch{try{Directory.Delete(folder,true);}catch{}throw;}
    }

    static LoginChange Launch(string exe,string arguments,string workDir,out int code){
        code=-1;
        try{
            var start=new ProcessStartInfo{FileName=exe,Arguments=arguments,WorkingDirectory=workDir,UseShellExecute=true,Verb="runas"};
            using var child=Process.Start(start);
            if(child==null)return LoginChange.Failed;
            if(!child.WaitForExit(60000)){
                try{if(!child.HasExited)child.Kill();}catch{}
                return LoginChange.Failed;
            }
            code=child.ExitCode;
            return code==0?LoginChange.Done:LoginChange.Failed;
        }catch(Win32Exception e)when(e.NativeErrorCode==1223){return LoginChange.Cancelled;}
        catch{return LoginChange.Failed;}
    }

    // Only called from an explicit user click on the settings card.
    internal static LoginChange Install(string identity){
        if(busy)return LoginChange.Failed;
        busy=true;
        string? work=null,identityDir=null;
        try{
            if(String.IsNullOrEmpty(identity)||identity.Length>16*1024||identity.Length<8)return LoginChange.Failed;
            foreach(char c in identity)if(c<0x21||c>0x7E)return LoginChange.Failed;
            byte[] bytes=ResourceBytes();
            Directory.CreateDirectory(Engine.Folder);
            Directory.CreateDirectory(Path.GetTempPath());
            var extracted=Extract(bytes);work=extracted.folder;string exe=extracted.exe;
            identityDir=Path.Combine(Engine.Folder,"login-setup-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(identityDir);
            string identityFile=Path.Combine(identityDir,"identity.v1");
            using(var target=new FileStream(identityFile,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                var text=Encoding.UTF8.GetBytes(identity);target.Write(text,0,text.Length);target.Flush(true);
            }
            int pid=Environment.ProcessId;
            return Launch(exe,"--install "+pid+" \""+identityFile+"\"",work,out _);
        }catch{return LoginChange.Failed;}
        finally{
            busy=false;
            try{if(identityDir!=null&&Directory.Exists(identityDir))Directory.Delete(identityDir,true);}catch{}
            try{if(work!=null&&Directory.Exists(work))Directory.Delete(work,true);}catch{}
        }
    }

    internal static LoginChange Remove(){
        if(busy)return LoginChange.Failed;
        busy=true;
        string? work=null;
        try{
            byte[] bytes=ResourceBytes();
            var extracted=Extract(bytes);work=extracted.folder;string exe=extracted.exe;
            return Launch(exe,"--remove",work,out _);
        }catch{return LoginChange.Failed;}
        finally{
            busy=false;
            try{if(work!=null&&Directory.Exists(work))Directory.Delete(work,true);}catch{}
        }
    }

    // Pure read-only check used by the packaged self-test: the embedded helper
    // is a managed ScreenWeave.Login assembly and round-trips its bytes.
    internal static bool SelfTest(){
        string? folder=null;
        try{
            byte[] bytes=ResourceBytes();
            folder=Path.Combine(Path.GetTempPath(),"sw-login-check-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string file=Path.Combine(folder,Image);
            File.WriteAllBytes(file,bytes);
            var names=AssemblyName.GetAssemblyName(file);
            if(names.Name!="ScreenWeave.Login")return false;
            return SHA256.HashData(bytes).AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(file)));
        }catch{return false;}
        finally{try{if(folder!=null&&Directory.Exists(folder))Directory.Delete(folder,true);}catch{}}
    }
}
