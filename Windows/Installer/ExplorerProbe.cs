// Build-time test only. Exercise the real per-user shortcut generator and
// Windows Shell drop handler in a private directory with a dummy recipient.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ComData=System.Runtime.InteropServices.ComTypes.IDataObject;
class ExplorerProbe {
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ShellItem {
        void BindToHandler(IntPtr ctx, ref Guid handler, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out DropTarget target);
    }
    [ComImport,Guid("00000122-0000-0000-C000-000000000046"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface DropTarget {
        void DragEnter(ComData data,int state,long point,ref int effect);
        void DragOver(int state,long point,ref int effect);
        void DragLeave();
        void Drop(ComData data,int state,long point,ref int effect);
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,PreserveSig=false)]
    static extern void SHCreateItemFromParsingName(string path,IntPtr ctx,ref Guid iid,[MarshalAs(UnmanagedType.Interface)]out ShellItem item);
    [STAThread]static int Main(string[] args){
        var exe=Assembly.GetExecutingAssembly().Location;
        if(Path.GetFileName(exe)=="Choice.exe"){
            File.WriteAllLines(exe+".tmp",args);
            File.Move(exe+".tmp",exe+".args");
            return 0;
        }
        var dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"sw-explorer-"+Guid.NewGuid().ToString("N")));
        try{
            string target=Path.Combine(dir.FullName,"Choice.exe");
            File.Copy(exe,target);
            string shortcut=Path.Combine(dir.FullName,"屏间 · 资料平板.lnk");
            var ticket=Guid.NewGuid().ToString("N");
            var live=new Dictionary<string,string>{{"资料平板",ticket},{"Mac",Guid.NewGuid().ToString("N")}};
            var links=Assembly.LoadFrom(Path.GetFullPath("ScreenWeave-Setup.exe")).GetType("ScreenWeave.ShellLinks");
            var sync=links.GetMethod("Sync",BindingFlags.Static|BindingFlags.Public);
            if((int)sync.Invoke(null,new object[]{dir.FullName,target,live,true})!=2||
                File.Exists(Path.Combine(dir.FullName,"屏间.lnk")))throw new Exception("target shortcut");
            string[] paths={"论文 A.pdf","综述 & 参考文献 (2).pdf","附录 文件夹"};
            paths=paths.Select(s=>Path.Combine(dir.FullName,s)).ToArray();
            File.WriteAllText(paths[0],"A");File.WriteAllText(paths[1],"B");Directory.CreateDirectory(paths[2]);
            var shellId=typeof(ShellItem).GUID;
            var dropId=typeof(DropTarget).GUID;
            var handler=new Guid("3981e225-f559-11d3-8e3a-00c04f6837d5");
            ShellItem item;
            SHCreateItemFromParsingName(shortcut,IntPtr.Zero,ref shellId,out item);
            DropTarget drop;
            item.BindToHandler(IntPtr.Zero,ref handler,ref dropId,out drop);
            ComData selected=new DataObject(DataFormats.FileDrop,paths);
            int effect=7;
            drop.DragEnter(selected,1,0,ref effect);
            if(effect==0)throw new Exception("Shell rejected selection");
            effect=7;drop.Drop(selected,0,0,ref effect);
            for(int i=0;i<80&&!File.Exists(target+".args");i++)Thread.Sleep(100);
            var actual=File.ReadAllLines(target+".args");
            if(!actual.SequenceEqual(new[]{"--send-to",ticket}.Concat(paths)))throw new Exception("SendTo arguments mismatch");
            live.Clear();
            sync.Invoke(null,new object[]{dir.FullName,target,live,true});
            if(File.Exists(shortcut)||!File.Exists(Path.Combine(dir.FullName,"屏间.lnk")))throw new Exception("stale destination");
            Console.WriteLine("PASS installer shortcut via Windows Shell IDropTarget, direct ticket, two PDFs and folder, offline removal");
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
        finally{for(int i=0;i<20;i++){try{dir.Delete(true);break;}catch(IOException){Thread.Sleep(100);}}}
    }
}
