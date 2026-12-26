// Also compiled by the inbox C# compiler for the uninstaller.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
namespace ScreenWeave {
internal sealed class InputPackage:IDisposable {
    const string Image="ScreenWeave.InputHost.exe";
    readonly string folder;
    readonly FileStream locked;
    internal readonly string Exe;
    static Stream Resource(){
        var resource=Assembly.GetExecutingAssembly().GetManifestResourceStream(Image);
        if(resource==null||resource.Length<=0||resource.Length>1024*1024)throw new InvalidDataException();
        return resource;
    }
    internal static string Hash(){
        using(var source=Resource())
        using(var sha=SHA256.Create())return Convert.ToBase64String(sha.ComputeHash(source));
    }
    internal InputPackage(){
        folder=Path.Combine(Path.GetTempPath(),"ScreenWeave.Input-"+Guid.NewGuid().ToString("N"));
        Exe=Path.Combine(folder,Image);
        Directory.CreateDirectory(folder);
        try{
            using(var target=new FileStream(Exe,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using(var source=Resource())source.CopyTo(target);
            locked=File.Open(Exe,FileMode.Open,FileAccess.Read,FileShare.Read);
            using(var sha=SHA256.Create()){
                if(Convert.ToBase64String(sha.ComputeHash(locked))!=Hash()
                    ||(File.GetAttributes(Exe)&FileAttributes.ReparsePoint)!=0
                    ||(File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0
                    ||File.Exists(Exe+".config"))throw new InvalidDataException();
            }
        }catch{Dispose();throw;}
    }
    // Only called by explicit local Install/Remove buttons. Background
    // reconnection has no path to this API.
    internal static void Confirm(bool remove){
        using(var package=new InputPackage())
        using(var self=Process.GetCurrentProcess())
        using(var child=Process.Start(new ProcessStartInfo{
            FileName=package.Exe,UseShellExecute=true,Verb="runas",
            WorkingDirectory=Environment.SystemDirectory,
            Arguments=(remove?"--remove ":"--install ")+self.Id
        })){
            if(child==null||!child.WaitForExit(30000))throw new IOException();
            if(child.ExitCode==4)throw new UnauthorizedAccessException();
            if(child.ExitCode!=0)throw new IOException("Input component "+child.ExitCode);
        }
    }
    public void Dispose(){
        if(locked!=null)locked.Dispose();
        try{File.Delete(Exe);Directory.Delete(folder,false);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
}
