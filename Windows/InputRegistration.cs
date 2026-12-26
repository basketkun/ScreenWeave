using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ScreenWeave;

// This contract is shared by the desktop and the fixed, on-demand component.
// The registration takes no arguments from a caller, no triggers and no secret.
static class InputRegistration {
    internal const string Image="ScreenWeave.InputHost.exe";
    internal const string Desktop="ScreenWeave.Desktop.exe";
    internal const string Serve="--serve";
    internal static readonly string Sid=CurrentSid();
    static string CurrentSid(){using var who=WindowsIdentity.GetCurrent();return who.User!.Value;}
    internal static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ScreenWeave.Input."+Sid);
    internal static readonly string Host=Path.Combine(Folder,Image);
    internal static readonly string Approval=Path.Combine(Folder,"desktop.v1");
    internal static readonly string TaskName="ScreenWeave Input ("+Sid+")";
    internal static string Pipe(int session)=>"ScreenWeave.DesktopInput.v1."+Sid+"."+session;
    internal static bool Installed=>File.Exists(Approval)||File.Exists(Host);

    internal static string Hash(Stream stream){
        using var sha=SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(stream));
    }
    internal static string Digest(string path){
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException();
        using var f=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(f.Length<=0||f.Length>256*1024*1024)throw new InvalidDataException();
        return Hash(f);
    }
    internal static void PlainDirectory(string path){
        string full=Path.GetFullPath(path);
        if(!string.Equals(full,path,StringComparison.OrdinalIgnoreCase)||full.StartsWith(@"\")
            ||new DriveInfo(Path.GetPathRoot(full)!).DriveType!=DriveType.Fixed)throw new UnauthorizedAccessException();
        for(var node=new DirectoryInfo(full);node!=null;node=node.Parent)
            if((node.Attributes&FileAttributes.ReparsePoint)!=0)throw new UnauthorizedAccessException();
    }
    // Until the distribution is publisher-signed, pin the exact two binaries
    // and canonical location approved locally. Never load or execute either.
    internal static string Binding(string desktop,string hostDigest){
        if(!string.Equals(Path.GetFileName(desktop),Desktop,StringComparison.OrdinalIgnoreCase)
            ||!string.Equals(Path.GetFullPath(desktop),desktop,StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        string dir=Path.GetDirectoryName(desktop)!;
        PlainDirectory(dir);
        return string.Join("\n",new[]{"ScreenWeave.Input.v1",Sid,desktop,Digest(desktop),
            Digest(Path.Combine(dir,"screenweave.dll")),hostDigest});
    }
    internal static bool Approved(string desktop,string hostDigest){
        if(!File.Exists(Approval))return false;
        PlainDirectory(Folder);
        if(new FileInfo(Approval).Length>65536||(File.GetAttributes(Approval)&FileAttributes.ReparsePoint)!=0)return false;
        return File.ReadAllText(Approval)==Binding(desktop,hostDigest)&&Digest(Host)==hostDigest;
    }

    internal static dynamic Scheduler(){
        dynamic scheduler=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        scheduler.Connect();
        return scheduler;
    }
    static bool OurUser(string account){
        if(string.Equals(account,Sid,StringComparison.OrdinalIgnoreCase))return true;
        try{return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value==Sid;}
        catch{return false;}
    }
    internal static bool Matches(dynamic definition){
        if(definition.Actions.Count!=1||definition.Triggers.Count!=0||definition.Principal.LogonType!=3
            ||definition.Principal.RunLevel!=1||!OurUser((string)definition.Principal.UserId))return false;
        dynamic action=definition.Actions[1];
        return action.Type==0&&string.Equals((string)action.Path,Host,StringComparison.OrdinalIgnoreCase)
            &&(string)action.Arguments==Serve&&string.Equals((string)action.WorkingDirectory,Folder,StringComparison.OrdinalIgnoreCase)
            &&definition.Settings.AllowDemandStart&&!definition.Settings.Hidden;
    }
#if !SW_INPUT_HOST
    internal static bool BelongsTo(string desktop){
        // Only show the foreground upgrade choice for the bound installation.
        // The actual installer always performs full validation after consent.
        try{
            if(!File.Exists(Approval)||new FileInfo(Approval).Length>65536)return false;
            var lines=File.ReadAllLines(Approval);
            return lines.Length==6&&lines[0]=="ScreenWeave.Input.v1"&&lines[1]==Sid
                &&string.Equals(lines[2],desktop,StringComparison.OrdinalIgnoreCase);
        }catch{return false;}
    }
    internal static void Start(){
        using var self=Process.GetCurrentProcess();
        if(self.SessionId<=0)throw new UnauthorizedAccessException();
        dynamic task;
        try{task=Scheduler().GetFolder(@"\").GetTask(TaskName);}
        catch(FileNotFoundException){throw new UnauthorizedAccessException();}
        catch(COMException ex)when(ex.ErrorCode==unchecked((int)0x80070002)){throw new UnauthorizedAccessException();}
        if(!task.Enabled||!Matches(task.Definition))throw new UnauthorizedAccessException();
        // TASK_RUN_USE_SESSION_ID, with no runtime arguments or impersonation.
        task.RunEx(null,4,self.SessionId,null);
    }
#endif
}

sealed partial class Input {
    [DllImport("kernel32",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool QueryFullProcessImageNameW(IntPtr process,uint flags,StringBuilder path,ref int length);
    [DllImport("kernel32")]static extern bool ProcessIdToSessionId(uint pid,out uint session);
    // The kernel supplies the peer PID. Do not trust a pipe name, a claimed
    // executable name, or a command line supplied by the other process.
    static string PeerImage(uint pid,bool elevated){
        using var self=Process.GetCurrentProcess();
        if(pid==0||pid==self.Id||self.SessionId<=0||!ProcessIdToSessionId(pid,out uint session)
            ||session!=self.SessionId)throw new UnauthorizedAccessException();
        var handle=OpenProcess(0x1000,false,pid);
        if(handle==IntPtr.Zero)throw new UnauthorizedAccessException();
        try{
            if(!OpenProcessToken(handle,8,out var token))throw new UnauthorizedAccessException();
            try{
                using var user=new WindowsIdentity(token);
                if(user.User?.Value!=InputRegistration.Sid||!GetTokenInformation(token,20,out uint high,4,out _)
                    ||(high!=0)!=elevated)throw new UnauthorizedAccessException();
                int length=32768;var path=new StringBuilder(length);
                if(!QueryFullProcessImageNameW(handle,0,path,ref length))throw new UnauthorizedAccessException();
                return path.ToString();
            }finally{CloseHandle(token);}
        }finally{CloseHandle(handle);}
    }
}
