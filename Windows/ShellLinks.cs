// Shared by the .NET desktop and the .NET Framework per-user installer.
// Keep this file compatible with the Windows-supplied C# compiler.
using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
namespace ScreenWeave {
internal static class ShellLinks {
    public const string Manual="--send-files";
    public const string Direct="--send-to";
    const string Prefix="屏间 · ";
    const string Owner="屏间 · 已配对的在线设备";
    static readonly StringComparer Same=StringComparer.OrdinalIgnoreCase;

    public static string SendFolder(){return Environment.GetFolderPath(Environment.SpecialFolder.SendTo);}
    public static bool Ticket(string value){
        Guid id;
        return Guid.TryParseExact(value,"N",out id)&&id.ToString("N")==value;
    }
    static object Shell(){
        var type=Type.GetTypeFromProgID("WScript.Shell");
        if(type==null)throw new InvalidOperationException("Windows Shell unavailable");
        var shell=Activator.CreateInstance(type);
        if(shell==null)throw new InvalidOperationException("Windows Shell unavailable");
        return shell;
    }
    internal static void ActivateSelf(int processId){
        dynamic shell=Shell();
        try{shell.AppActivate(processId);}
        finally{Marshal.FinalReleaseComObject(shell);}
    }
    static bool Owned(string path,string exe,bool direct,out string arguments){
        arguments="";
        if(!File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return false;
        dynamic shell=Shell();
        dynamic link=shell.CreateShortcut(path);
        try{
            if(!Same.Equals((string)link.TargetPath,exe))return false;
            arguments=(string)link.Arguments;
            return direct? (string)link.Description==Owner && arguments.StartsWith(Direct+" ",StringComparison.Ordinal)
                && Ticket(arguments.Substring(Direct.Length+1)) : arguments==Manual;
        }finally{Marshal.FinalReleaseComObject(link);Marshal.FinalReleaseComObject(shell);}
    }
    public static void Shortcut(string path,string exe,string arguments){
        var parent=Path.GetDirectoryName(path);
        if(parent==null)throw new InvalidDataException();
        Directory.CreateDirectory(parent);
        dynamic shell=Shell();
        dynamic link=shell.CreateShortcut(path);
        try{
            link.TargetPath=exe;link.Arguments=arguments;link.WorkingDirectory=Path.GetDirectoryName(exe);
            link.Description=arguments==Background?LoginOwner:arguments.StartsWith(Direct+" ",StringComparison.Ordinal)?Owner:"屏间 · ScreenWeave";
            link.IconLocation=exe+",0";link.Save();
        }finally{Marshal.FinalReleaseComObject(link);Marshal.FinalReleaseComObject(shell);}
    }
    public const string Background="--background";
    const string LoginOwner="屏间 · 登录后在托盘运行";
    public static string LoginPath(){
        var folder=Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        return String.IsNullOrWhiteSpace(folder)?"":Path.Combine(folder,"屏间.lnk");
    }
    // Only an exact shortcut created by this copy (or the verified previous
    // build) belongs to us. A matching file name alone proves nothing.
    public static bool LoginOwned(string path,string exe){
        return !String.IsNullOrEmpty(exe)&&Same.Equals(LoginTarget(path),exe);
    }
    public static string LoginTarget(string path){
        try{
            if(!File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return "";
            dynamic shell=Shell();
            dynamic link=shell.CreateShortcut(path);
            try{
                return (string)link.Arguments==Background&&(string)link.Description==LoginOwner
                    ?(string)link.TargetPath:"";
            }finally{Marshal.FinalReleaseComObject(link);Marshal.FinalReleaseComObject(shell);}
        }catch{return "";}
    }
    // Do not override a Task Manager decision. An unknown flag must not
    // start the app early. Explorer still owns the regular startup path.
    internal static bool LoginApproved(object value){
        if(value==null)return true;
        var flags=value as byte[];
        return flags!=null&&flags.Length>=1&&(flags[0]==2||flags[0]==6);
    }
    public static bool LoginAllowed(){
        try{
            const string path=@"\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
            foreach(var root in new[]{"HKEY_CURRENT_USER","HKEY_LOCAL_MACHINE"}){
                var state=Microsoft.Win32.Registry.GetValue(root+path,"屏间.lnk",null);
                if(state!=null&&!LoginApproved(state))return false;
            }
            return true;
        }catch{return false;}
    }
    public static bool Login(string path,string exe,bool enabled,string previous){
        try{
            if(String.IsNullOrEmpty(path)||String.IsNullOrEmpty(exe)||Directory.Exists(path))return false;
            bool exists=File.Exists(path);
            if(exists&&LoginOwned(path,exe)){
                if(!enabled)File.Delete(path);
                return enabled==File.Exists(path);
            }
            if(exists&&(!enabled||!LoginOwned(path,previous)))return false;
            if(!enabled)return !exists;
            if(!File.Exists(exe))return false;
            var dir=Path.GetDirectoryName(path);
            if(dir==null||dir.Length==0)return false;
            var temp=Path.Combine(dir,".screenweave-"+Guid.NewGuid().ToString("N")+".lnk");
            try{
                Shortcut(temp,exe,Background);
                if(!LoginOwned(temp,exe))return false;
                if(exists){
                    if(!LoginOwned(path,previous))return false;
                    File.Replace(temp,path,null);
                }else File.Move(temp,path);
            }finally{if(File.Exists(temp))File.Delete(temp);}
            return LoginOwned(path,exe);
        }catch{return false;}
    }
    public static bool LoginTest(string folder,string exe){
        var path=Path.Combine(folder,"startup-test.lnk");
        var other=Path.Combine(folder,"previous.exe");
        if(File.Exists(other)||File.Exists(path))return false;
        File.WriteAllBytes(other,new byte[]{0});
        try{
            if(!Login(path,other,true,"")||!Login(path,other,true,"")||!LoginOwned(path,other)
                ||Login(path,exe,false,"")||Login(path,exe,true,"")||!LoginOwned(path,other)
                ||!Login(path,exe,true,other)||!LoginOwned(path,exe)||!Login(path,exe,false,"")
                ||File.Exists(path)||!Login(path,exe,false,""))return false;
            Shortcut(path,exe,Manual);
            return !Login(path,exe,true,"")&&!Login(path,exe,false,"")&&ManualLink(path,exe,false);
        }finally{File.Delete(path);File.Delete(other);}
    }
    public static bool ManualLink(string path,string exe,bool install){
        try{
            if(String.IsNullOrEmpty(path))return false;
            if(File.Exists(path)){
                string arguments;
                if(!Owned(path,exe,false,out arguments))return false;
                if(!install)File.Delete(path);
            }else if(install)Shortcut(path,exe,Manual);
            return true;
        }catch{return false;}
    }
    // Remove only our own destinations. Never overwrite an unrelated shortcut
    // even if a peer has chosen the same display name.
    public static int Sync(string folder,string exe,Dictionary<string,string> destinations,bool installed){
        if(String.IsNullOrEmpty(folder)||!Directory.Exists(folder))return 0;
        var desired=new Dictionary<string,string>(Same);
        if(installed)foreach(var pair in destinations){
            string label=pair.Key;
            if(String.IsNullOrWhiteSpace(label)||label.IndexOfAny(Path.GetInvalidFileNameChars())>=0||!Ticket(pair.Value))continue;
            desired[Path.Combine(folder,Prefix+label+".lnk")]=Direct+" "+pair.Value;
        }
        int found=0;
        foreach(string path in Directory.GetFiles(folder,Prefix+"*.lnk")){
            try{
                string current;
                if(!Owned(path,exe,true,out current))continue;
                if(desired.ContainsKey(path)&&current==desired[path]){
                    desired.Remove(path);found++;
                }else File.Delete(path);
            }catch{ /* Ignore broken or locked shortcuts belonging to other software. */ }
        }
        foreach(var item in desired){
            if(File.Exists(item.Key)||Directory.Exists(item.Key))continue;
            try{Shortcut(item.Key,exe,item.Value);found++;}catch{}
        }
        ManualLink(Path.Combine(folder,"屏间.lnk"),exe,installed&&found==0);
        return found;
    }
}
}
