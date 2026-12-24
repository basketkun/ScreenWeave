// Shared by the .NET 8 desktop and the .NET Framework per-user installer.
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
            link.Description=arguments.StartsWith(Direct+" ",StringComparison.Ordinal)?Owner:"屏间 · ScreenWeave";
            link.IconLocation=exe+",0";link.Save();
        }finally{Marshal.FinalReleaseComObject(link);Marshal.FinalReleaseComObject(shell);}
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
