using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace ScreenWeave;
/// Operates only on handoff or a visible manual action. There is no clipboard
/// listener, global paste simulation, key logging, or input method hook.
sealed class ClipboardBridge {
    const string Marker="ScreenWeave.LocalCopy.1";
    [DllImport("user32")]static extern uint GetClipboardSequenceNumber();
    [DllImport("user32")]static extern IntPtr GetForegroundWindow();
    [DllImport("user32",CharSet=CharSet.Unicode)]static extern int GetClassName(IntPtr hwnd,StringBuilder text,int count);
    [DllImport("user32")]static extern IntPtr GetClipboardOwner();
    [DllImport("user32")]static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
    readonly Engine core;readonly Dispatcher ui;
    internal Action<string>? Notify;
    sealed record PendingFiles(string id,uint sequence);
    PendingFiles? pending;
    (string id,string peer,string epoch,uint sequence)? incomingImage;
    uint baseline;int serial;
    string session="";
    readonly Dictionary<string,uint> last=new();
    internal bool HasPending=>Volatile.Read(ref pending)!=null;
    internal ClipboardBridge(Engine core,Dispatcher d){this.core=core;ui=d;}
    static bool FromWeType(){
        try{GetWindowThreadProcessId(GetClipboardOwner(),out int id);return id>0&&Process.GetProcessById(id).ProcessName.StartsWith("wetype",StringComparison.OrdinalIgnoreCase);}catch{return false;}
    }
    static bool Sensitive(IDataObject d){
        if(d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing",false)||d.GetDataPresent("Clipboard Viewer Ignore",false))return true;
        if(d.GetDataPresent("CanIncludeInClipboardHistory",false)){
            var value=d.GetData("CanIncludeInClipboardHistory",false);
            if(value is MemoryStream stream)return stream.ToArray().Take(4).All(b=>b==0);
            if(value is int n)return n==0;
        }
        return false;
    }
    // Absolute paths belong to this desktop. Never offer them to a peer
    // during the next mouse hand-off or include them in clipboard history.
    internal static DataObject LocalConfiguration(string text){
        var data=new DataObject();
        data.SetText(text,TextDataFormat.UnicodeText);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing",new MemoryStream(new byte[4]),false);
        return data;
    }
    internal static bool ConfigurationSelfTest(){
        const string sample="{\"mcpServers\":{}}";
        var data=LocalConfiguration(sample);
        return Sensitive(data)&&data.GetText(TextDataFormat.UnicodeText)==sample&&!Sensitive(new DataObject(DataFormats.UnicodeText,sample));
    }
    internal void Invalidate(bool onlyClipboard=false){serial++;incomingImage=null;if(!onlyClipboard){Volatile.Write(ref pending,null);}}
    internal void UpdateSession(JsonObject v){
        var p=v.O("prefs");
        var active=v.B("active")&&!v.B("screen_off")&&p.B("clipboard")&&v.A("devices").Any(d=>d.B("ready"));
        string next=active?v.O("layout").S("epoch")+p.B("text")+p.B("image")+p.B("files")+p.B("manual_text"):"";
        if(session!=next){session=next;serial++;incomingImage=null;last.Clear();if(active)baseline=GetClipboardSequenceNumber();}
    }
    internal void Prune(JsonObject v){
        var f=Volatile.Read(ref pending);
        if(f!=null&&!v.A("transfers").Any(j=>j.S("id")==f.id&&j.S("type")=="files"&&!j.B("started")))
            Interlocked.CompareExchange(ref pending,null,f);
    }
    internal void BeginImage(JsonObject e){
        serial++;Volatile.Write(ref pending,null);
        incomingImage=(e.S("id"),e.S("from"),e.S("epoch"),GetClipboardSequenceNumber());
    }
    internal void Offer(JsonObject e){serial++;incomingImage=null;Volatile.Write(ref pending,new PendingFiles(e.S("id"),GetClipboardSequenceNumber()));}
    internal void ConfirmFile(string id)=>core.Send(new{op="confirm_file",id,stamp=GetClipboardSequenceNumber()});
    internal void Read(JsonObject e){
        bool manual=e.B("manual");
        var allowed=e.Strings("allow").ToHashSet();
        try{
            uint seq=GetClipboardSequenceNumber();
            if(!manual&&(session.Length==0||baseline==seq||last.TryGetValue(e.S("to"),out var sent)&&sent==seq||FromWeType()))return;
            var d=Clipboard.GetDataObject();
            if(d==null||Sensitive(d)||(!manual&&d.GetDataPresent(Marker,false)))return;
            object? req=null;string to=e.S("to"),epoch=e.S("epoch");
            if(d.GetDataPresent(DataFormats.FileDrop)){
                if(!allowed.Contains("files"))return;
                var paths=d.GetData(DataFormats.FileDrop) as string[]??Array.Empty<string>();
                if(paths.Length>0)req=new{op="share",type="files",to,paths,manual,epoch,stamp=seq};
            }else if(d.GetDataPresent(DataFormats.Bitmap)||d.GetDataPresent("PNG")){
                if(!allowed.Contains("image"))return;
                var tmp=Path.Combine(Engine.Folder,"staging");Directory.CreateDirectory(tmp);
                var path=Path.Combine(tmp,Guid.NewGuid().ToString("N")+".png");
                if(d.GetData("PNG",false)is MemoryStream ms&&ms.Length<=32*1024*1024){File.WriteAllBytes(path,ms.ToArray());}
                else if(Clipboard.GetImage() is BitmapSource bmp&&bmp.PixelWidth*(long)bmp.PixelHeight<64000000){
                    var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bmp));
                    using var f=File.Create(path);enc.Save(f);
                }else return;
                req=new{op="share",type="image",to,paths=new[]{path},manual,epoch};
                _=System.Threading.Tasks.Task.Run(async()=>{await System.Threading.Tasks.Task.Delay(TimeSpan.FromMinutes(11));try{File.Delete(path);}catch{}});
            }else if(allowed.Contains("text")&&d.GetDataPresent(DataFormats.UnicodeText)){
                var text=d.GetData(DataFormats.UnicodeText) as string;
                if(!string.IsNullOrEmpty(text))req=new{op="share",type="text",to,text,manual,epoch};
            }
            if(req==null){if(manual)Notify?.Invoke("没有双方均允许的剪贴板内容");return;}
            if(GetClipboardSequenceNumber()!=seq)return;
            var r=core.Send(req);
            if(r.S("error").Length>0){if(manual)Notify?.Invoke(r.S("error"));}else last[to]=seq;
        }catch(Exception){if(manual)Notify?.Invoke("剪贴板正忙，请稍后重试");}
    }
    // Only paths produced by the core's private image spool reach this queue.
    internal static void DiscardImage(JsonObject e){
        if(e.S("kind")=="clip_image"&&e.S("path") is {Length:>0} path){
            try{File.Delete(path);}catch{}
        }
    }
    internal async void Receive(JsonObject e){
        uint seq=GetClipboardSequenceNumber();
        string? path=e.S("kind")=="clip_image"?e.S("path"):null;
        try{
            if(path!=null){
                if(incomingImage is not { } start || start.id!=e.S("id") || start.peer!=e.S("from") || start.epoch!=e.S("epoch"))return;
                seq=start.sequence;
            }
            incomingImage=null;Volatile.Write(ref pending,null);
            int order=++serial;
            await System.Threading.Tasks.Task.Delay(120);
            if(order!=serial)return;
            var v=core.Send(new{op="state"});var prefs=v.O("prefs");
            if(!v.B("active")||v.O("layout").S("epoch")!=e.S("epoch")||!prefs.B("clipboard"))return;
            if(!v.A("devices").Any(d=>d.S("id")==e.S("from")&&d.B("ready")))return;
            if(seq!=GetClipboardSequenceNumber()){Notify?.Invoke("已保留刚复制的本机内容");return;}
            var existing=Clipboard.GetDataObject();
            if(existing!=null&&Sensitive(existing)){Notify?.Invoke("已保留本机的受保护内容");return;}
            var d=new DataObject();
            if(path!=null){
                if(!prefs.B("image"))return;
                var bytes=File.ReadAllBytes(path);
                using var f=new MemoryStream(bytes);
                var decoder=new PngBitmapDecoder(f,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
                var img=decoder.Frames[0];if(img.PixelWidth*(long)img.PixelHeight>64000000)return;
                img.Freeze();d.SetImage(img);d.SetData("PNG",new MemoryStream(bytes));
            }else{
                var text=e.S("text");
                if(!prefs.B("text")||text.Length==0||(!e.B("manual")&&prefs.B("manual_text")))return;
                if(Clipboard.ContainsText()&&Clipboard.GetText()==text)return;
                d.SetText(text,TextDataFormat.UnicodeText);
            }
            if(order!=serial||seq!=GetClipboardSequenceNumber())return;
            d.SetData(Marker,new MemoryStream(new byte[]{1}));
            d.SetData("CanUploadToCloudClipboard",new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(d,true);baseline=GetClipboardSequenceNumber();Volatile.Write(ref pending,null);
        }catch(Exception){Notify?.Invoke("未能更新剪贴板，本机内容已保留");}
        finally{DiscardImage(e);}
    }
    internal bool PasteInExplorer(){
        var f=Volatile.Read(ref pending);
        if(f==null)return false;
        if(f.sequence!=GetClipboardSequenceNumber()){
            if(ReferenceEquals(Interlocked.CompareExchange(ref pending,null,f),f))ui.BeginInvoke(()=>core.Send(new{op="cancel",id=f.id}));
            return false;
        }
        var window=GetForegroundWindow();var name=new StringBuilder(128);
        GetClassName(window,name,name.Capacity);var cls=name.ToString();
        if(cls!="CabinetWClass"&&cls!="ExploreWClass"&&cls!="Progman"&&cls!="WorkerW")return false;
        if(!ReferenceEquals(Interlocked.CompareExchange(ref pending,null,f),f))return false;
        ui.BeginInvoke(()=>{
            string? folder=null;
            if(cls is "Progman" or "WorkerW")folder=Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            else try{
                var t=Type.GetTypeFromProgID("Shell.Application");
                if(t!=null){
                    dynamic shell=Activator.CreateInstance(t)!;
                    foreach(dynamic w in shell.Windows()){
                        if((long)w.HWND==window.ToInt64()){
                            string path=w.Document.Folder.Self.Path;
                            if(Directory.Exists(path))folder=path;break;
                        }
                    }
                }
            }catch{}
            if(string.IsNullOrEmpty(folder)){Choose(f.id);return;}
            var r=core.Send(new{op="paste",id=f.id,folder});if(r.S("error").Length>0)Notify?.Invoke(r.S("error"));
        });
        return true;
    }
    internal void Choose(string id){
        var dialog=new OpenFolderDialog{Title="选择文件要保存到的文件夹",Multiselect=false};
        if(dialog.ShowDialog()!=true)return;
        var r=core.Send(new{op="paste",id,folder=dialog.FolderName});
        if(r.S("error").Length>0)Notify?.Invoke(r.S("error"));
    }
}
