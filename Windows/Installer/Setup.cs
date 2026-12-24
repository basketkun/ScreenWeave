// Compiled with the .NET Framework 4.x C# compiler shipped with Windows.
// Per-user, no elevation, no startup entry or firewall changes.
using System;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Reflection;
using System.Linq;
using System.Windows.Forms;
using System.Collections.Generic;
using Microsoft.Win32;
using ScreenWeave;
class Setup {
    static readonly string Base=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","ScreenWeave");
    static readonly string Start=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),"屏间.lnk");
    static readonly string UninstallKey=@"Software\Microsoft\Windows\CurrentVersion\Uninstall\ScreenWeave";
    const string Exe="ScreenWeave.Desktop.exe";
    const string Name="屏间 · ScreenWeave";
    static string PayloadDir {get{return Path.Combine(Base,"app");}}
    static bool ReadOnlyTest;
    static bool ExistsRuntime(){
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","shared","Microsoft.WindowsDesktop.App");
        return Directory.Exists(root)&&Directory.GetDirectories(root,"8.*").Length>0;
    }
    static bool Running(){return Process.GetProcessesByName("ScreenWeave.Desktop").Any();}
    static void Unpack(string stage){
        Directory.CreateDirectory(stage);
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("bundle.zip"))
        using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)){
            foreach(var e in zip.Entries){
                if(e.Name!=e.FullName||String.IsNullOrWhiteSpace(e.Name)||e.Name.IndexOfAny(Path.GetInvalidFileNameChars())!=-1)throw new InvalidDataException("安装包包含无效路径。");
                e.ExtractToFile(Path.Combine(stage,e.Name));
            }
        }
        if(!File.Exists(Path.Combine(stage,Exe))||!File.Exists(Path.Combine(stage,"screenweave.dll")))throw new InvalidDataException("安装包不完整。");
    }
    static string SendLink(){
        string dir=ShellLinks.SendFolder();
        return String.IsNullOrEmpty(dir)?null:Path.Combine(dir,"屏间.lnk");
    }
    static bool SendTo(string path,string exe,bool install){
        return ShellLinks.ManualLink(path,exe,install);
    }
    static void VerifyLinks(string dir){
        var target=Path.Combine(dir,Exe);
        var path=Path.Combine(dir,"屏间.lnk");
        if(!SendTo(path,target,true)||!File.Exists(path)||!SendTo(path,target,true)
            ||!SendTo(path,target,false)||File.Exists(path))throw new InvalidDataException();
        ShellLinks.Shortcut(path,target,"--background");
        if(SendTo(path,target,true)||SendTo(path,target,false)||!File.Exists(path))
            throw new InvalidDataException();
        var live=new Dictionary<string,string>();
        live["工作平板"]=Guid.NewGuid().ToString("N");
        live["Mac"]=Guid.NewGuid().ToString("N");
        string other=Path.Combine(dir,"屏间 · 测试.lnk");
        ShellLinks.Shortcut(other,target,"--background");
        if(ShellLinks.Sync(dir,target,live,true)!=2)throw new InvalidDataException();
        live.Remove("Mac");
        if(ShellLinks.Sync(dir,target,live,true)!=1||File.Exists(Path.Combine(dir,"屏间 · Mac.lnk")))
            throw new InvalidDataException();
        ShellLinks.Sync(dir,target,live,false);
        if(!File.Exists(path)||!File.Exists(other)||File.Exists(Path.Combine(dir,"屏间 · 工作平板.lnk")))
            throw new InvalidDataException();
    }
    static void Install(){
        if(!ExistsRuntime()){
            if(MessageBox.Show("需要 Microsoft 已发布的 .NET 8 桌面运行时（x64）。打开官方下载页面？",Name,MessageBoxButtons.YesNo,MessageBoxIcon.Information)==DialogResult.Yes)
                Process.Start("https://dotnet.microsoft.com/download/dotnet/8.0");
            return;
        }
        if(Running())throw new InvalidOperationException("请先在托盘退出屏间，然后重新安装。");
        if(MessageBox.Show("为当前用户安装屏间并在右键「发送到」中显示在线设备？\r\n\r\n"+Base+"\r\n\r\n不会修改已有键鼠工具、开机启动或防火墙。",Name,MessageBoxButtons.OKCancel,MessageBoxIcon.Question)!=DialogResult.OK)return;
        var stage=Path.Combine(Base,"stage-"+Guid.NewGuid().ToString("N"));
        var backup=Path.Combine(Base,"previous-"+Guid.NewGuid().ToString("N"));
        var exe=Path.Combine(PayloadDir,Exe);
        bool backed=false,moved=false;
        try{
            Unpack(stage);
            if(Directory.Exists(PayloadDir)){
                if(!File.Exists(exe))throw new InvalidOperationException("安装目录已有其他内容，请先检查。");
                Directory.Move(PayloadDir,backup);backed=true;
            }
            Directory.Move(stage,PayloadDir);moved=true;
            var self=Path.Combine(Base,"Remove.exe");
            File.Copy(Assembly.GetExecutingAssembly().Location,self,true);
            ShellLinks.Shortcut(Start,exe,"");
            using(var key=Registry.CurrentUser.CreateSubKey(UninstallKey)){
                key.SetValue("DisplayName",Name);key.SetValue("DisplayVersion","0.3.5");
                key.SetValue("InstallLocation",Base);key.SetValue("DisplayIcon",exe);
                key.SetValue("UninstallString","\""+self+"\" /uninstall");key.SetValue("NoModify",1);key.SetValue("NoRepair",1);
            }
        }catch{
            if(moved&&Directory.Exists(PayloadDir))Directory.Move(PayloadDir,stage);
            if(backed)Directory.Move(backup,PayloadDir);throw;
        }finally{if(Directory.Exists(stage))Directory.Delete(stage,true);}
        if(backed)try{Directory.Delete(backup,true);}catch{}
        bool integrated=SendTo(SendLink(),exe,true);
        if(MessageBox.Show(integrated?"安装完成。现在打开屏间？":"安装完成。右键「发送到」快捷方式未能添加，仍可在屏间中发送。现在打开屏间？",Name,MessageBoxButtons.YesNo,MessageBoxIcon.Information)==DialogResult.Yes)Process.Start(exe);
    }
    static void Remove(){
        if(Running())throw new InvalidOperationException("请先在托盘退出屏间。");
        if(MessageBox.Show("卸载当前用户的屏间？已接收文件和配对设置会保留。",Name,MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
        try{ShellLinks.Sync(ShellLinks.SendFolder(),Path.Combine(PayloadDir,Exe),new Dictionary<string,string>(),false);}catch{}
        // Delete only files that this installer shipped.
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("bundle.zip"))
        using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)){
            foreach(var e in zip.Entries)if(e.Name==e.FullName)File.Delete(Path.Combine(PayloadDir,e.Name));
        }
        if(Directory.Exists(PayloadDir)&&!Directory.EnumerateFileSystemEntries(PayloadDir).Any())Directory.Delete(PayloadDir);
        File.Delete(Start);Registry.CurrentUser.DeleteSubKeyTree(UninstallKey,false);
        var temp=Path.Combine(Path.GetTempPath(),"ScreenWeave-uninstalled-"+Guid.NewGuid().ToString("N")+".exe");
        var self=Path.Combine(Base,"Remove.exe");
        if(File.Exists(self))try{File.Move(self,temp);}catch{}
        if(!Directory.EnumerateFileSystemEntries(Base).Any())Directory.Delete(Base);
        MessageBox.Show("已卸载屏间，个人文件和配对设置已保留。",Name);
    }
    [STAThread]static int Main(string[] args){
        try{
            ReadOnlyTest=args.Length>0&&args[0]=="/verify";
            if(ReadOnlyTest){
                var p=Path.Combine(Path.GetTempPath(),"sw-verify-"+Guid.NewGuid().ToString("N"));
                try{Unpack(p);VerifyLinks(p);return ExistsRuntime()?0:3;}finally{if(Directory.Exists(p))Directory.Delete(p,true);}
            }
            if(args.Length>0&&args[0]=="/uninstall")Remove();else Install();
            return 0;
        }catch(Exception e){if(!ReadOnlyTest)MessageBox.Show(e.Message,Name,MessageBoxButtons.OK,MessageBoxIcon.Warning);return 1;}
    }
}
