// Compiled with the .NET Framework 4.x C# compiler shipped with Windows.
// Per-user, no elevation, a visible login choice and no firewall changes.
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
    static bool ReadOnlyTest=false;
    static readonly string[] Files={Exe,"screenweave.dll","ScreenWeave.Bluetooth.exe",
        "ScreenWeave.Desktop.dll","ScreenWeave.Desktop.runtimeconfig.json","ScreenWeave.Desktop.deps.json",
        "THIRD-PARTY-LICENSES.txt","DOTNET-NOTICES.txt"};
    static void ExtractRemover(string path){
        using(var resource=Assembly.GetExecutingAssembly().GetManifestResourceStream("remove.exe"))
        using(var target=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
            if(resource==null||resource.Length>1024*1024)throw new InvalidDataException("卸载程序无效。");
            resource.CopyTo(target);
        }
    }
    static bool Running(){return Process.GetProcessesByName("ScreenWeave.Desktop").Any();}
    static void Unpack(string stage){
        Directory.CreateDirectory(stage);
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("bundle.zip"))
        using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)){
            var remaining=new HashSet<string>(Files,StringComparer.Ordinal);
            foreach(var e in zip.Entries){
                if(!remaining.Remove(e.FullName)||e.Length==0)throw new InvalidDataException("安装包包含无效文件。");
                e.ExtractToFile(Path.Combine(stage,e.FullName));
            }
            if(remaining.Count!=0)throw new InvalidDataException("安装包不完整。");
        }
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
        if(!ShellLinks.LoginTest(dir,target))throw new InvalidDataException("启动项自检失败");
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
    static bool ConfirmInstall(string exe,out bool login){
        using(var dialog=new Form()){
            dialog.Text=Name;
            dialog.StartPosition=FormStartPosition.CenterScreen;
            dialog.FormBorderStyle=FormBorderStyle.FixedDialog;
            dialog.MaximizeBox=dialog.MinimizeBox=false;
            dialog.AutoScaleDimensions=new System.Drawing.SizeF(96,96);
            dialog.AutoScaleMode=AutoScaleMode.Dpi;
            dialog.ClientSize=new System.Drawing.Size(460,205);
            var info=new Label{Left=20,Top=18,Width=424,Height=82,AutoEllipsis=true,
                Text="为当前用户安装屏间，并在右键「发送到」中显示在线设备。\r\n\r\n"+Base};
            var start=ShellLinks.LoginPath();
            bool own=ShellLinks.LoginOwned(start,exe);
            bool allow=!String.IsNullOrEmpty(start)&&(!File.Exists(start)||own);
            var option=new CheckBox{Left=20,Top=104,Width=424,Height=28,
                Text=allow?"开机自启，登录后在托盘运行":"已有其他同名启动项，将保留原样",
                Checked=allow&&(own||!File.Exists(exe)),Enabled=allow};
            var install=new Button{Left=242,Top=154,Width=94,Height=32,Text="安装",DialogResult=DialogResult.OK};
            var cancel=new Button{Left=346,Top=154,Width=94,Height=32,Text="取消",DialogResult=DialogResult.Cancel};
            dialog.Controls.AddRange(new Control[]{info,option,install,cancel});
            dialog.AcceptButton=install;dialog.CancelButton=cancel;
            bool confirmed=dialog.ShowDialog()==DialogResult.OK;
            login=option.Checked;
            return confirmed;
        }
    }
    static void Install(){
        if(Running())throw new InvalidOperationException("请先在托盘退出屏间，然后重新安装。");
        bool login;
        if(!ConfirmInstall(Path.Combine(PayloadDir,Exe),out login))return;
        var stage=Path.Combine(Base,"stage-"+Guid.NewGuid().ToString("N"));
        var backup=Path.Combine(Base,"previous-"+Guid.NewGuid().ToString("N"));
        var exe=Path.Combine(PayloadDir,Exe);
        var remover=Path.Combine(Base,"remove-"+Guid.NewGuid().ToString("N")+".exe");
        bool backed=false,moved=false;
        try{
            Unpack(stage);
            ExtractRemover(remover);
            if(Directory.Exists(PayloadDir)){
                if(!File.Exists(exe))throw new InvalidOperationException("安装目录已有其他内容，请先检查。");
                Directory.Move(PayloadDir,backup);backed=true;
            }
            Directory.Move(stage,PayloadDir);moved=true;
            var self=Path.Combine(Base,"Remove.exe");
            if(File.Exists(self))File.Replace(remover,self,null);
            else File.Move(remover,self);
            ShellLinks.Shortcut(Start,exe,"");
            using(var key=Registry.CurrentUser.CreateSubKey(UninstallKey)){
                key.SetValue("DisplayName",Name);key.SetValue("DisplayVersion","0.3.5");
                key.SetValue("InstallLocation",Base);key.SetValue("DisplayIcon",exe);
                key.SetValue("UninstallString","\""+self+"\" /uninstall");key.SetValue("NoModify",1);key.SetValue("NoRepair",1);
            }
        }catch{
            if(moved&&Directory.Exists(PayloadDir))Directory.Move(PayloadDir,stage);
            if(backed)Directory.Move(backup,PayloadDir);throw;
        }finally{File.Delete(remover);if(Directory.Exists(stage))Directory.Delete(stage,true);}
        if(backed)try{Directory.Delete(backup,true);}catch{}
        var startup=ShellLinks.LoginPath();
        bool loginOk=(!login&&!ShellLinks.LoginOwned(startup,exe))||ShellLinks.Login(startup,exe,login,"");
        bool integrated=SendTo(SendLink(),exe,true);
        if(!loginOk)MessageBox.Show("安装已完成。未能更改开机自启，请在「键鼠共享」中检查。",Name,MessageBoxButtons.OK,MessageBoxIcon.Warning);
        if(MessageBox.Show(integrated?"安装完成。现在打开屏间？":"安装完成。右键「发送到」快捷方式未能添加，仍可在屏间中发送。现在打开屏间？",Name,MessageBoxButtons.YesNo,MessageBoxIcon.Information)==DialogResult.Yes)Process.Start(exe);
    }
    static void Remove(){
        if(Running())throw new InvalidOperationException("请先在托盘退出屏间。");
        if(MessageBox.Show("卸载当前用户的屏间？已接收文件和配对设置会保留。",Name,MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
        using(var who=System.Security.Principal.WindowsIdentity.GetCurrent()){
            var folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ScreenWeave.Input."+who.User.Value);
            var approval=Path.Combine(folder,"desktop.v1");
            if(File.Exists(approval)&&new FileInfo(approval).Length<=65536){
                var lines=File.ReadAllLines(approval);
                if(lines.Length==6&&lines[0]=="ScreenWeave.Input.v1"&&lines[1]==who.User.Value
                    &&String.Equals(lines[2],Path.Combine(PayloadDir,Exe),StringComparison.OrdinalIgnoreCase)){
                    if(MessageBox.Show("这份屏间已启用持续允许。卸载将移除键鼠组件，请在 Windows 上确认。",Name,MessageBoxButtons.OKCancel,MessageBoxIcon.Information)!=DialogResult.OK)return;
                    InputPackage.Confirm(true);
                }
            }
        }
        try{ShellLinks.Sync(ShellLinks.SendFolder(),Path.Combine(PayloadDir,Exe),new Dictionary<string,string>(),false);}catch{}
        ShellLinks.Login(ShellLinks.LoginPath(),Path.Combine(PayloadDir,Exe),false,"");
        // Delete only files that this installer shipped.
        foreach(var file in Files)File.Delete(Path.Combine(PayloadDir,file));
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
#if REMOVE_ONLY
            Remove();
#else
            ReadOnlyTest=args.Length>0&&args[0]=="/verify";
            if(ReadOnlyTest){
                var p=Path.Combine(Path.GetTempPath(),"sw-verify-"+Guid.NewGuid().ToString("N"));
                try{
                    Unpack(p);
                    ExtractRemover(Path.Combine(p,"Remove.exe"));
                    VerifyLinks(p);
                    var log=Path.Combine(p,"self-test.json");
                    var start=new ProcessStartInfo(Path.Combine(p,Exe),"--self-test \""+log+"\"");
                    start.UseShellExecute=false;
                    start.EnvironmentVariables["DOTNET_ROOT"]=start.EnvironmentVariables["DOTNET_ROOT_X64"]=Path.Combine(p,"empty");
                    start.EnvironmentVariables["DOTNET_MULTILEVEL_LOOKUP"]="0";
                    start.EnvironmentVariables["DOTNET_DISABLE_GUI_ERRORS"]="1";
                    using(var proc=Process.Start(start)){
                        return proc.WaitForExit(30000)&&proc.ExitCode==0&&File.Exists(log)?0:3;
                    }
                }finally{if(Directory.Exists(p))Directory.Delete(p,true);}
            }
            if(args.Length>0&&args[0]=="/uninstall")Remove();else Install();
#endif
            return 0;
        }catch(Exception e){if(!ReadOnlyTest)MessageBox.Show(e.Message,Name,MessageBoxButtons.OK,MessageBoxIcon.Warning);return 1;}
    }
}
