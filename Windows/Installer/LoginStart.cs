// Early start for installed and managed preview builds. The original per-user
// shortcut is the only on/off switch. This process has no network or input API.
using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Reflection;
using ScreenWeave;

#if !LOGIN_MANAGER
[assembly:AssemblyTitle("屏间 · 登录启动")]
[assembly:AssemblyProduct("ScreenWeave")]
[assembly:AssemblyVersion("1.0.0.0")]
#endif
internal static class LoginStart {
    const string Trial="ScreenWeave-Test-";
    const string Desktop="ScreenWeave.Desktop.exe";
    static readonly StringComparer Same=StringComparer.OrdinalIgnoreCase;
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern IntPtr FindWindow(string name,string title);

    static bool Plain(string path){
        return (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
    }
    static string Target(string link,string root,bool approved){
        if(!approved)return "";
        string path=ShellLinks.LoginTarget(link);
        if(String.IsNullOrEmpty(path)||!Same.Equals(Path.GetFileName(path),Desktop)
            ||!Same.Equals(path,Path.GetFullPath(path))||!File.Exists(path))return "";
        string dir=Path.GetDirectoryName(path),name=Path.GetFileName(dir);
        Version version;
        if(Same.Equals(dir,Path.Combine(root,"ScreenWeave","app"))){
            if(!Plain(Path.GetDirectoryName(dir)))return "";
        }else if(!Same.Equals(Path.GetDirectoryName(dir),root)
            ||!name.StartsWith(Trial,StringComparison.OrdinalIgnoreCase)
            ||!Version.TryParse(name.Substring(Trial.Length),out version))return "";
        return Plain(root)&&Plain(dir)&&Plain(path)?path:"";
    }
    internal static bool Allowed(){
        string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs");
        return Target(ShellLinks.LoginPath(),root,ShellLinks.LoginAllowed())!="";
    }
#if !LOGIN_MANAGER
    static bool Running(){
        Mutex gate;
        if(!Mutex.TryOpenExisting(@"Local\ScreenWeave_Desk_Instance_1",out gate))return false;
        gate.Dispose();
        return true;
    }
    static bool Test(){
        if(!ShellLinks.LoginApproved(null)||!ShellLinks.LoginApproved(new byte[]{2})||
            !ShellLinks.LoginApproved(new byte[]{6})||ShellLinks.LoginApproved(new byte[]{3})||
            ShellLinks.LoginApproved(new byte[]{7})||ShellLinks.LoginApproved(new byte[0])||
            ShellLinks.LoginApproved(new byte[]{42})||ShellLinks.LoginApproved("allow"))return false;
        string root=Path.Combine(Path.GetTempPath(),"ScreenWeave-LoginTest-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try{
            string link=Path.Combine(root,"屏间.lnk"),previous="";
            foreach(string name in new[]{@"ScreenWeave\app",Trial+"0.3.5.30",Trial+"0.3.5.31"}){
                string dir=Directory.CreateDirectory(Path.Combine(root,name)).FullName;
                string file=Path.Combine(dir,Desktop);
                File.WriteAllBytes(file,new byte[]{0});
                if(!ShellLinks.Login(link,file,true,previous)||!Same.Equals(Target(link,root,true),file)
                    ||Target(link,root,false)!="")return false;
                previous=file;
            }
            if(!ShellLinks.Login(link,previous,false,"")||Target(link,root,true)!="")return false;
            ShellLinks.Shortcut(link,previous,ShellLinks.Manual);
            if(Target(link,root,true)!="")return false;
            File.Delete(link);
            foreach(string other in new[]{Desktop,@"ScreenWeave-Test-abc\ScreenWeave.Desktop.exe",@"ScreenWeave\app\other.exe"}){
                string file=Path.Combine(root,other);
                Directory.CreateDirectory(Path.GetDirectoryName(file));File.WriteAllBytes(file,new byte[]{0});
                ShellLinks.Shortcut(link,file,ShellLinks.Background);
                if(Target(link,root,true)!="")return false;
                File.Delete(link);
            }
            File.Delete(previous);
            ShellLinks.Shortcut(link,previous,ShellLinks.Background);
            return Target(link,root,true)==""&&ShellLinks.LoginTest(root,Assembly.GetExecutingAssembly().Location);
        }finally{Directory.Delete(root,true);}
    }
    [STAThread]static int Main(string[] args){
        try{
            if(args.Length==1&&args[0]=="--self-test")return Test()?0:12;
            bool check=args.Length==1&&args[0]=="--check";
            if(!check&&args.Length!=0)return 2;
            string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs");
            string link=ShellLinks.LoginPath();
            if(check)return Target(link,root,ShellLinks.LoginAllowed())==""?10:0;
            using(var identity=WindowsIdentity.GetCurrent())
                if(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
                    ||Process.GetCurrentProcess().SessionId==0||!Environment.UserInteractive)return 5;
            // Give Explorer a moment to initialise the taskbar, but never wait
            // for its serialized startup queue. Re-read consent after the wait.
            for(int i=0;i<30&&FindWindow("Shell_TrayWnd",null)==IntPtr.Zero;i++)Thread.Sleep(100);
            string exe=Target(link,root,ShellLinks.LoginAllowed());
            if(exe==""||Running())return 0;
            using(var app=Process.Start(new ProcessStartInfo(exe,ShellLinks.Background){
                UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)
            }))return app==null?11:0;
        }catch{return 1;}
    }
#endif
}
