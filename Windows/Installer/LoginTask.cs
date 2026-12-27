// Shared by Setup and the optional source-tree maintenance tool. The exact
// same current-user task is used by both. Never run an application as SYSTEM,
// elevate it, or register a trigger that can launch before interactive logon.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using ScreenWeave;

internal sealed class LoginTask {
    const string Description="ScreenWeave: start in the tray at sign-in only when the existing user startup shortcut is enabled.";
    static readonly StringComparer Same=StringComparer.OrdinalIgnoreCase;
    static readonly string Home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ScreenWeave");
    static readonly string Folder=Path.Combine(Home,"LoginStart");
    static readonly string Launcher=Path.Combine(Folder,"ScreenWeave.Login.exe");
    readonly string sid;
    readonly string name;
    readonly dynamic service;
    readonly dynamic root;

    internal LoginTask(){
        using(var who=WindowsIdentity.GetCurrent())sid=who.User.Value;
        name="ScreenWeave Login ("+sid+")";
        service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true));
        service.Connect();
        root=service.GetFolder(@"\");
    }
    static string Account(string value){
        if(String.IsNullOrEmpty(value))return "";
        if(value.StartsWith("S-1-",StringComparison.Ordinal))return value;
        return new NTAccount(value).Translate(typeof(SecurityIdentifier)).Value;
    }
    dynamic Definition(){
        dynamic d=service.NewTask(0);
        d.RegistrationInfo.Description=Description;
        d.Principal.UserId=sid;d.Principal.LogonType=3;d.Principal.RunLevel=0;
        dynamic s=d.Settings;
        s.Hidden=false;s.DisallowStartIfOnBatteries=false;s.StopIfGoingOnBatteries=false;
        s.AllowHardTerminate=false;s.ExecutionTimeLimit="PT0S";s.MultipleInstances=2;
        s.Priority=5;s.Enabled=true;
        dynamic t=d.Triggers.Create(9);
        t.UserId=sid;t.Enabled=true;
        dynamic a=d.Actions.Create(0);
        a.Path=Launcher;a.WorkingDirectory=Folder;
        return d;
    }
    bool Owned(dynamic d){
        if((string)d.RegistrationInfo.Description!=Description ||
            d.Triggers.Count!=1 || d.Actions.Count!=1 ||
            Account((string)d.Principal.UserId)!=sid || d.Principal.LogonType!=3 || d.Principal.RunLevel!=0)return false;
        dynamic t=d.Triggers.Item(1),a=d.Actions.Item(1),s=d.Settings;
        return t.Type==9 && t.Enabled && Account((string)t.UserId)==sid
            && (String.IsNullOrEmpty((string)t.Delay)||(string)t.Delay=="PT0S")
            && String.IsNullOrEmpty((string)t.Repetition.Interval)
            && a.Type==0 && Same.Equals((string)a.Path,Launcher) && Same.Equals((string)a.WorkingDirectory,Folder)
            && String.IsNullOrEmpty((string)a.Arguments) && !s.Hidden && !s.RunOnlyIfIdle
            && !s.RunOnlyIfNetworkAvailable && !s.DisallowStartIfOnBatteries && !s.StopIfGoingOnBatteries
            && s.MultipleInstances==2 && (string)s.ExecutionTimeLimit=="PT0S";
    }
    dynamic Find(string taskName){
        try{return root.GetTask(taskName);}
        catch(FileNotFoundException){return null;}
        catch(COMException ex){if(ex.ErrorCode==unchecked((int)0x80070002))return null;throw;}
    }
    dynamic Existing(){
        dynamic task=Find(name);
        if(task==null)return null;
        if(!Owned(task.Definition))throw new InvalidOperationException("已有同名任务，已保留原状。");
        return task;
    }
    static void Plain(){
        foreach(var path in new[]{Home,Folder,Launcher}){
            if((Directory.Exists(path)||File.Exists(path))&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("登录组件的路径不是普通目录或文件。");
        }
    }
    // A stale task must not grant ownership of an unrelated replacement.
    static bool IsLauncher(string path){
        if(!File.Exists(path)||new FileInfo(path).Length>1024*1024)return false;
        var file=FileVersionInfo.GetVersionInfo(path);
        return file.ProductName=="ScreenWeave" && file.FileDescription=="屏间 · 登录启动"
            && AssemblyName.GetAssemblyName(path).Name=="ScreenWeave.Login";
    }
    static byte[] Payload(){
        using(var input=Assembly.GetExecutingAssembly().GetManifestResourceStream("login.exe"))
        using(var bytes=new MemoryStream()){
            if(input==null||input.Length<1024||input.Length>1024*1024)throw new InvalidDataException("登录组件无效。");
            input.CopyTo(bytes);return bytes.ToArray();
        }
    }
    // Validation constructs an in-memory definition only, never a task.
    internal void Verify(){
        if(Find(name+"-verify-"+Guid.NewGuid().ToString("N"))!=null)throw new InvalidDataException();
        dynamic d=Definition();
        if(!Owned(d))throw new InvalidDataException("登录启动设置有误。");
        d.Settings.Hidden=true;if(Owned(d))throw new InvalidDataException();d.Settings.Hidden=false;
        d.Principal.RunLevel=1;if(Owned(d))throw new InvalidDataException();d.Principal.RunLevel=0;
        d.Actions.Item(1).Arguments="--unexpected";if(Owned(d))throw new InvalidDataException();
        d.Actions.Item(1).Arguments="";d.Triggers.Create(9);if(Owned(d))throw new InvalidDataException();
        string dir=Path.Combine(Path.GetTempPath(),"sw-login-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try{
            string path=Path.Combine(dir,"ScreenWeave.Login.exe");
            File.WriteAllBytes(path,Payload());
            if(!IsLauncher(path))throw new InvalidDataException("内置登录组件不匹配。");
            if(IsLauncher(Assembly.GetExecutingAssembly().Location))throw new InvalidDataException();
        }finally{Directory.Delete(dir,true);}
    }
    internal bool Ready(){
        Plain();
        dynamic task=Existing();
        if(task==null)return false;
        if(!task.Enabled||!IsLauncher(Launcher)||!LoginStart.Allowed())
            throw new InvalidOperationException("登录启动项已停用或不完整，未更改原设置。");
        return true;
    }
    internal void Install(){
        if(!LoginStart.Allowed())throw new InvalidOperationException("请先在屏间开启登录启动。");
        if(Ready())return;
        if(File.Exists(Launcher)||Directory.Exists(Launcher))throw new IOException("已保留已有登录组件。");
        dynamic d=Definition();
        if(!Owned(d))throw new InvalidDataException("登录启动设置有误。");
        var bytes=Payload();
        Directory.CreateDirectory(Folder);Plain();
        bool copied=false,created=false;
        try{
            using(var output=new FileStream(Launcher,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                copied=true;output.Write(bytes,0,bytes.Length);
            }
            Plain();
            if(!File.ReadAllBytes(Launcher).SequenceEqual(bytes)||!LoginStart.Allowed())throw new InvalidDataException();
            // TASK_CREATE only. A concurrent installer or a foreign task wins.
            root.RegisterTaskDefinition(name,d,2,sid,null,3,null);
            created=true;
            if(!Ready())throw new InvalidDataException();
        }catch{
            if(created&&Existing()!=null)root.DeleteTask(name,0);
            if(copied&&Existing()==null){Plain();File.Delete(Launcher);}
            throw;
        }
    }
    internal void Remove(){
        Plain();
        if(Existing()==null)return;
        root.DeleteTask(name,0);
        if(Existing()!=null)throw new IOException("登录任务未移除。");
        Plain();
        if(IsLauncher(Launcher))File.Delete(Launcher);
        if(Directory.Exists(Folder)&&!Directory.EnumerateFileSystemEntries(Folder).Any())Directory.Delete(Folder);
    }
#if LOGIN_TOOL
    [STAThread]static int Main(string[] args){
        try{
            var task=new LoginTask();
            if(args.Length!=1)return 2;
            switch(args[0].ToLowerInvariant()){
                case "verify":task.Verify();Console.WriteLine("PASS interactive, current-user, visible logon only");break;
                case "check":Console.WriteLine(task.Ready()?"PASS verified login task and enabled shortcut":"Early startup is not installed.");break;
                case "install":task.Install();Console.WriteLine("PASS login startup ready");break;
                case "remove":task.Remove();Console.WriteLine("Early startup removed. Original Windows preference unchanged.");break;
                default:return 2;
            }
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e.Message);return 1;}
    }
#endif
}
