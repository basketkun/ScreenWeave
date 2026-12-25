using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using static ScreenWeave.UI;

namespace ScreenWeave;

// The updater is not part of the input loop. Only a visible window schedules
// checks. Installer and portable builds stay on their own distribution track.
sealed partial class DeskWindow {
    static readonly HttpClient Client=new(new HttpClientHandler{UseCookies=false}){
        Timeout=Timeout.InfiniteTimeSpan,DefaultRequestHeaders={{"User-Agent","ScreenWeave-Updater"}}};
    static readonly string UpdateSettings=Path.Combine(Engine.Folder,"software-updates.json");
    static readonly bool Portable=!string.Equals(Environment.ProcessPath,Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","ScreenWeave","app","ScreenWeave.Desktop.exe"),StringComparison.OrdinalIgnoreCase);
    static readonly int Revision=FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).FilePrivatePart;
    readonly CancellationTokenSource updateLife=new();
    bool autoUpdate=true,accelerated,checking,updateOptions;
    string updateText="",later="",downloaded="";
    JsonObject? release;
    long lastCheck;
    bool Available=>release.B("available");
    bool UpdateHint=>Available&&release.S("tag")!=later;
    static long Seconds=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    void SetUpdatePrefs(){
        try{
            var temp=UpdateSettings+"."+Guid.NewGuid().ToString("N");
            File.WriteAllText(temp,new JsonObject{{"auto",autoUpdate},{"fast",accelerated},{"last",lastCheck},{"later",later}}.ToJsonString());
            File.Move(temp,UpdateSettings,true);
        }catch{Status("更新偏好未能保存");}
    }
    async void StartUpdates(){
        if(Array.Exists(Environment.GetCommandLineArgs(),s=>s=="--preview"||s=="--self-test"))return;
        try{
            if(File.Exists(UpdateSettings)){
                var p=JsonNode.Parse(File.ReadAllText(UpdateSettings))!.AsObject();
                autoUpdate=p["auto"]?.GetValue<bool>()??true;
                accelerated=p.B("fast");later=p.S("later");lastCheck=p["last"]?.GetValue<long>()??0;
            }
        }catch{autoUpdate=false;}
        try{
            await Task.Delay(8000,updateLife.Token);
            if(IsVisible&&WindowState!=WindowState.Minimized&&autoUpdate&&(Seconds-lastCheck is <0 or >=86400))await CheckSoftware(false);
        }catch(OperationCanceledException){}
    }
    static async Task<long> Fetch(string url,Stream output,long limit,CancellationToken life,bool package=false){
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(life);
        timer.CancelAfter(TimeSpan.FromSeconds(package?240:9));
        var token=timer.Token;
        using var response=await Client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        if(response.StatusCode!=System.Net.HttpStatusCode.OK||response.RequestMessage?.RequestUri?.Scheme!="https"||
            response.Content.Headers.ContentLength is long n&&(n>limit||package&&n!=limit))throw new InvalidDataException();
        using var input=await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        long total=0;var buffer=new byte[package?65536:16384];
        while(true){
            int read=await input.ReadAsync(buffer,token).ConfigureAwait(false);
            if(read==0)break;
            total+=read;if(total>limit)throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0,read),token).ConfigureAwait(false);
        }
        return total;
    }
    static bool Verified(Stream stream,JsonObject asset){
        if(stream.Length!=asset.I("size"))return false;
        stream.Position=0;
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(asset.S("sha256"),StringComparison.OrdinalIgnoreCase);
    }
    internal static bool UpdateSelfTest(){
        var direct=Engine.Call(0,new{op="update_feed"}).Strings("urls");
        var fast=Engine.Call(0,new{op="update_feed",accelerated=true}).Strings("urls");
        var data=Encoding.UTF8.GetBytes("ScreenWeave QA");
        var file=new JsonObject{{"size",data.Length},{"sha256",Convert.ToHexString(SHA256.HashData(data))}};
        using var sample=new MemoryStream(data);
        bool good=Verified(sample,file);
        data[0]^=1;
        return System.Linq.Enumerable.Count(direct)==1&&System.Linq.Enumerable.Count(fast)==2&&good&&!Verified(sample,file)
            &&Engine.Call(0,new{op="update_feed",platform="setup",current=0,feed="{}"}).S("error")!="";
    }
    async Task CheckSoftware(bool manual){
        if(checking)return;
        var token=updateLife.Token;
        checking=true;lastCheck=Seconds;SetUpdatePrefs();
        if(manual){updateText="正在检查…";RefreshState();}
        try{
            foreach(var uri in Engine.Call(0,new{op="update_feed",accelerated}).Strings("urls")){
                try{
                    using var data=new MemoryStream();
                    await Fetch(uri,data,16384,token);
                    var found=Engine.Call(0,new{op="update_feed",platform=Portable?"portable":"setup",
                        current=Revision,accelerated,feed=Encoding.UTF8.GetString(data.ToArray())});
                    if(found.S("error")!=""||found.S("tag")=="")continue;
                    if(found.O("file").S("sha256")!=release.O("file").S("sha256"))downloaded="";
                    release=found;
                    updateText=Available?found.S("notes"):"已是最新版本";
                    return;
                }catch(Exception)when(!token.IsCancellationRequested){}
            }
            if(manual)updateText=accelerated?"两条加速线路均未取得有效更新，请稍后再试":"暂时无法检查，可切换到国内加速";
        }catch(OperationCanceledException){}
        catch{if(manual)updateText="检查未完成，请稍后再试";}
        finally{checking=false;if(!token.IsCancellationRequested&&(manual||UpdateHint||page==3))RefreshState();}
    }
    async Task DownloadSoftware(){
        if(checking||release==null||!Available)return;
        var asset=release.O("file");
        var picker=new SaveFileDialog{FileName=asset.S("name"),Filter=Portable?"便携压缩包|*.zip":"屏间安装包|*.exe",
            AddExtension=true,OverwritePrompt=true,Title="保存屏间更新"};
        if(picker.ShowDialog(this)!=true)return;
        var dest=picker.FileName;
        var temp=dest+"."+Guid.NewGuid().ToString("N")+".part";
        var token=updateLife.Token;
        checking=true;updateText="正在下载并校验…";RefreshState();
        try{
            foreach(var url in release.Strings("urls")){
                try{
                    using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,true)){
                        await Fetch(url,stream,asset.I("size"),token,true);
                        if(!await Task.Run(()=>Verified(stream,asset),token))continue;
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(temp,dest,true);downloaded=dest;
                    updateText=Portable?"已校验。完整解压到新目录后运行。":"已校验。退出当前屏间后运行安装包，原有设置保留。";
                    return;
                }catch(Exception)when(!token.IsCancellationRequested){}
                finally{try{File.Delete(temp);}catch{}}
            }
            updateText="下载或校验未通过，请重试或切换线路";
        }catch(OperationCanceledException){}
        finally{checking=false;if(!token.IsCancellationRequested)RefreshState();}
    }
    void ShowSoftware(StackPanel stack){
        string version="屏间 0.3.5."+Revision+(Portable?" · 便携版":" · 安装版");
        string title=Available?"发现新版 "+release.S("tag"):"软件更新";
        var controls=Stack();
        var buttons=Stack(true);
        var go=UI.Button(checking?"请稍候":downloaded!=""?"查看文件":Available?"下载更新":"检查更新",async ()=>{
            if(downloaded!=""){
                try{Process.Start(new ProcessStartInfo("explorer.exe","/select,\""+downloaded+"\""){UseShellExecute=true});}
                catch{Status("请打开保存位置查看文件");}return;
            }
            if(Available)await DownloadSoftware();else await CheckSoftware(true);
        },Available);
        go.IsEnabled=!checking;buttons.Children.Add(go);
        buttons.Children.Add(UI.Button(updateOptions?"收起":"更新设置",()=>{updateOptions=!updateOptions;RefreshState();},false,true));
        controls.Children.Add(Row(title,updateText!=""?updateText:version,buttons,"\uE895"));
        if(updateOptions){
            controls.Children.Add(Row("国内加速","使用 gh-proxy.com 和 ghproxy.net，校验发布签名与文件。",Toggle("国内加速",accelerated,async value=>{
                if(checking)return;accelerated=value;release=null;downloaded="";SetUpdatePrefs();await CheckSoftware(true);
            },!checking)));
            controls.Children.Add(Row("自动检查更新","打开窗口时每天最多一次。仅提示，点击后才下载。",Toggle("自动检查更新",autoUpdate,v=>{autoUpdate=v;SetUpdatePrefs();})));
        }
        stack.Children.Add(Card(controls));
    }
    void UpdateBanner(StackPanel stack){
        if(!UpdateHint||page==3)return;
        var actions=Stack(true);
        actions.Children.Add(UI.Button("稍后",()=>{later=release.S("tag");SetUpdatePrefs();RefreshState();},false,true));
        actions.Children.Add(UI.Button("查看更新",()=>Navigate(3),false,true));
        stack.Children.Add(Card(Row("发现新版 "+release.S("tag"),"",actions,"\uE895")));
    }
}
