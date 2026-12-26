// Built for the Windows inbox CLR. The installed task never executes a
// user-writable desktop binary or extracts a runtime into a temporary folder.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using static ScreenWeave.InputRegistration;
[assembly: AssemblyTitle("ScreenWeave Input")]
[assembly: AssemblyProduct("ScreenWeave")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("0.3.5.29")]

namespace System.Runtime.CompilerServices { internal static class IsExternalInit {} }

namespace ScreenWeave {
sealed partial class Input {
    const int Interactive=3,Highest=1,IgnoreNew=2;
    const int CreateOrUpdate=6,KeepAcl=16,IgnoreRegistrationTriggers=32;
    const string MissingTask="The input task is not registered.";
    static readonly string Self=Assembly.GetExecutingAssembly().Location;
    [DllImport("kernel32")]static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint pid);
    static dynamic Definition(dynamic scheduler){
        dynamic d=scheduler.NewTask(0);
        d.RegistrationInfo.Description="屏间 · 当前用户允许的键鼠接收组件。仅由正在运行的屏间调用，退出即停。";
        d.Principal.UserId=Sid;
        d.Principal.LogonType=Interactive;
        d.Principal.RunLevel=Highest;
        d.Settings.Enabled=true;
        d.Settings.Hidden=false;
        d.Settings.AllowDemandStart=true;
        d.Settings.DisallowStartIfOnBatteries=false;
        d.Settings.StopIfGoingOnBatteries=false;
        d.Settings.MultipleInstances=IgnoreNew;
        d.Settings.ExecutionTimeLimit="PT0S";
        dynamic action=d.Actions.Create(0);
        action.Path=Host;
        action.Arguments=Serve;
        action.WorkingDirectory=Folder;
        return d;
    }
    static string TaskAcl=>"O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;"+Sid+")";
    static DirectorySecurity Protection(){
        var acl=new DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;GRGX;;;"+Sid+")");
        return acl;
    }
    static bool Protected(FileSystemSecurity acl){
        static bool Trusted(IdentityReference id)=>id.Value=="S-1-5-32-544"||id.Value=="S-1-5-18";
        if(!Trusted(acl.GetOwner(typeof(SecurityIdentifier))))return false;
        foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier))){
            if(rule.AccessControlType!=AccessControlType.Allow||Trusted(rule.IdentityReference))continue;
            const FileSystemRights read=FileSystemRights.ReadAndExecute|FileSystemRights.Synchronize;
            // Inherit-only generic RX rights can also be present on the directory.
            if(rule.IdentityReference.Value!=Sid||((uint)rule.FileSystemRights&~((uint)read|0xA0000000u))!=0)return false;
        }
        return true;
    }
    static void VerifyDirectory(){
        PlainDirectory(Folder);
        if(!Protected(Directory.GetAccessControl(Folder)))throw new UnauthorizedAccessException();
        foreach(string path in Directory.GetFileSystemEntries(Folder)){
            if((path!=Host&&path!=Approval)||(File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0
                ||!Protected(File.GetAccessControl(path)))throw new UnauthorizedAccessException();
        }
    }
    static bool Registered(dynamic root){
        try{
            dynamic task=root.GetTask(TaskName);
            if(!Matches(task.Definition))throw new UnauthorizedAccessException();
            return true;
        }catch(COMException ex)when(ex.ErrorCode==unchecked((int)0x80070002)){return false;}
        catch(FileNotFoundException){return false;}
    }
    static void Put(string destination,byte[] data){
        string temp=Path.Combine(Folder,Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                output.Write(data,0,data.Length);
                output.Flush(true);
            }
            var security=File.GetAccessControl(temp);
            security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null));
            File.SetAccessControl(temp,security);
            if(!Protected(File.GetAccessControl(temp)))throw new UnauthorizedAccessException();
            if(File.Exists(destination))File.Replace(temp,destination,null);
            else File.Move(temp,destination);
        }finally{File.Delete(temp);}
    }
    // No installer-supplied paths, arguments, account names or commands.
    // A local Windows confirmation applies to one exact desktop build.
    static int Install(string desktop){
        string hash=Digest(Self);
        string binding=Binding(desktop,hash);
        var scheduler=Scheduler();
        dynamic root=scheduler.GetFolder(@"\");
        bool existing=Registered(root);
        dynamic definition=Definition(scheduler);
        if(!Matches(definition))throw new InvalidDataException();
        PlainDirectory(Path.GetDirectoryName(Folder));
        bool fresh=!Directory.Exists(Folder);
        if(fresh)Directory.CreateDirectory(Folder,Protection());
        VerifyDirectory();
        var oldHost=File.Exists(Host)?File.ReadAllBytes(Host):null;
        var oldApproval=File.Exists(Approval)?File.ReadAllBytes(Approval):null;
        bool replace=oldHost==null||Digest(Host)!=hash;
        try{
            if(replace)Put(Host,File.ReadAllBytes(Self));
            Put(Approval,Encoding.UTF8.GetBytes(binding));
            VerifyDirectory();
            if(!Approved(desktop,hash))throw new UnauthorizedAccessException();
            root.RegisterTaskDefinition(TaskName,definition,CreateOrUpdate|KeepAcl|IgnoreRegistrationTriggers,Sid,null,Interactive,TaskAcl);
            if(!Registered(root))throw new InvalidOperationException(MissingTask);
            return 0;
        }catch{
            if(!existing&&Registered(root))root.DeleteTask(TaskName,0);
            if(oldApproval==null)File.Delete(Approval);else Put(Approval,oldApproval);
            if(replace){if(oldHost==null)File.Delete(Host);else Put(Host,oldHost);}
            if(fresh)Directory.Delete(Folder,false);
            throw;
        }
    }
    static int Remove(){
        dynamic root=Scheduler().GetFolder(@"\");
        if(Directory.Exists(Folder))VerifyDirectory();
        if(Registered(root))root.DeleteTask(TaskName,0);
        if(Directory.Exists(Folder)){
            File.Delete(Approval);
            // The paired link closes before removal. Let the old process exit.
            for(int i=0;;i++){
                try{File.Delete(Host);break;}
                catch(IOException)when(i<30){Thread.Sleep(100);}
                catch(UnauthorizedAccessException)when(i<30){Thread.Sleep(100);}
            }
            Directory.Delete(Folder,false);
        }
        return Installed||Registered(root)?7:0;
    }
    static int Receive(int session){
        if(!string.Equals(Self,Host,StringComparison.OrdinalIgnoreCase))return 4;
        VerifyDirectory();
        using var pipe=new NamedPipeClientStream(".",Pipe(session),PipeDirection.InOut,
            PipeOptions.None,TokenImpersonationLevel.Identification);
        pipe.Connect(4000);
        if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out uint pid))return 4;
        using var parent=Process.GetProcessById((int)pid);
        string desktop=PeerImage(pid,false);
        if(!Approved(desktop,Digest(Self))||parent.HasExited)return 4;
        pipe.WriteByte(3);
        ReceivePackets(pipe,parent);
        return 0;
    }
    // No registration, elevation, real input or desktop access in this path.
    static int Check(Guid id){
        dynamic scheduler=Scheduler();
        dynamic d=Definition(scheduler);
        if(!Matches(d)||d.Settings.ExecutionTimeLimit!="PT0S"||d.Settings.MultipleInstances!=IgnoreNew
            ||d.Settings.DisallowStartIfOnBatteries||d.Settings.StopIfGoingOnBatteries
            ||!Protected(Protection())||!MixedWindowsSelfTest())return 11;
        d.Actions[1].Arguments="--other";
        if(Matches(d))return 12;
        d.Actions[1].Arguments=Serve;
        d.Triggers.Create(9);
        if(Matches(d))return 13;
        using var pipe=new NamedPipeClientStream(".","ScreenWeave.InputCheck."+id.ToString("N"),
            PipeDirection.InOut,PipeOptions.None,TokenImpersonationLevel.Identification);
        pipe.Connect(4000);
        pipe.WriteByte(4);
        return CheckPipeReceiver(pipe)?0:14;
    }
    [STAThread]static int Main(string[] args){
        try{
            if(args.Length==2&&args[0]=="--check"&&Guid.TryParseExact(args[1],"N",out var fixture))return Check(fixture);
            using var who=WindowsIdentity.GetCurrent();
            using var self=Process.GetCurrentProcess();
            if(self.SessionId<=0||!new WindowsPrincipal(who).IsInRole(WindowsBuiltInRole.Administrator))return 3;
            if(args.Length==1&&args[0]==Serve)return Receive(self.SessionId);
            if(args.Length!=2||!uint.TryParse(args[1],out uint pid)||pid==0)return 2;
            // The consent process can start us just before Windows restores
            // the interactive desktop. Never attach to the consent desktop.
            if(!SpinWait.SpinUntil(OnUserDesktop,3000))return 4;
            string desktop=PeerImage(pid,false);
            if(args[0]=="--install")return Install(desktop);
            if(args[0]=="--remove"&&Path.GetFileName(desktop) is Desktop or "Remove.exe" or "ScreenWeave-Setup.exe")return Remove();
            return 2;
        }catch(EndOfStreamException){return args.Length==1&&args[0]==Serve?0:5;}
        catch(UnauthorizedAccessException){return 4;}
        catch(COMException){return 6;}
        catch{return 5;}
    }
}
}
