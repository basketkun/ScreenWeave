using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

// Shell COM calls may involve a redirected profile. Never do them on the input
// dispatcher. Coalesce bursts while reconnecting, keeping only the latest list.
internal sealed class DeviceShortcuts : IDisposable {
    readonly Channel<Dictionary<string,string>> pending=Channel.CreateBounded<Dictionary<string,string>>(
        new BoundedChannelOptions(1){FullMode=BoundedChannelFullMode.DropOldest,SingleReader=true});
    readonly Task worker;
    string? previous;
    DeviceShortcuts(string folder,string exe){
        worker=Task.Run(async ()=>{
            await foreach(var targets in pending.Reader.ReadAllAsync()){
                try{ShellLinks.Sync(folder,exe,targets,true);}catch(IOException){}catch(UnauthorizedAccessException){}
            }
        });
    }
    internal static DeviceShortcuts? Installed(){
        var exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs","ScreenWeave","app","ScreenWeave.Desktop.exe");
        if(!string.Equals(exe,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase)){
            if(!LocalUpdate.ManagedTrial()||Environment.ProcessPath is not string trial)return null;
            exe=trial;
        }
        var folder=ShellLinks.SendFolder();
        return string.IsNullOrEmpty(folder)?null:new DeviceShortcuts(folder,exe);
    }
    internal void Update(JsonObject state){
        string signature=state["file_targets"]?.ToJsonString()??"[]";
        if(signature==previous)return;
        previous=signature;
        var targets=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var item in state.A("file_targets"))targets[item.S("label")]=item.S("ticket");
        pending.Writer.TryWrite(targets);
    }
    internal static bool SelfTest(string root){
        var folder=Directory.CreateDirectory(Path.Combine(root,"SendTo")).FullName;
        string a=Path.Combine(folder,"屏间 · 平板.lnk"),b=Path.Combine(folder,"屏间 · Mac.lnk");
        string fallback=Path.Combine(folder,"屏间.lnk");
        var devices=new JsonArray();
        var state=new JsonObject{{"file_targets",devices}};
        devices.Add(new JsonObject{{"label","平板"},{"ticket",Guid.NewGuid().ToString("N")}});
        devices.Add(new JsonObject{{"label","Mac"},{"ticket",Guid.NewGuid().ToString("N")}});
        using(var links=new DeviceShortcuts(folder,Environment.ProcessPath!)){
            links.Update(state);
            if(!SpinWait.SpinUntil(()=>File.Exists(a)&&File.Exists(b)&&!File.Exists(fallback),5000))return false;
            devices.RemoveAt(0);
            links.Update(state);
            if(!SpinWait.SpinUntil(()=>!File.Exists(a)&&File.Exists(b),5000))return false;
        }
        return !File.Exists(a)&&!File.Exists(b)&&File.Exists(fallback);
    }
    public void Dispose(){
        pending.Writer.TryWrite(new());
        pending.Writer.TryComplete();
        try{worker.Wait(1500);}catch(AggregateException){}
    }
}
