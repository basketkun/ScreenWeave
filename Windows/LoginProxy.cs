using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

// Desktop side of the elevated login-input helper. One UTF-8 JSON request per
// line, one {"ok":bool} reply per line, strictly one request at a time. Every
// pipe operation is bounded: a missing, hung or crashed helper only marks the
// proxy disconnected and never throws into the input dispatcher. Dropping the
// connection forgets all locally tracked held state, so a fresh helper never
// inherits keys or buttons from the previous one.
sealed class LoginProxy {
    internal const string Prefix="ScreenWeave.LoginInput.v1.";
    internal const int ConnectTimeoutMs=150;
    internal const int ResponseTimeoutMs=300;
    const int MaxResponse=4096;
    readonly string pipeName;
    readonly object gate=new();
    readonly SharedKeyboard keyboard=new();
    readonly HashSet<int> buttons=new();
    NamedPipeClientStream? pipe;
    volatile bool connected;
    double wheelX,wheelY;

    internal LoginProxy(string pipeName){this.pipeName=pipeName;}

    internal string PipeName=>pipeName;
    internal bool Connected{
        get{
            if(!connected)return false;
            var p=pipe;
            try{return p!=null&&p.IsConnected;}catch(Exception){return false;}
        }
    }
    // True while this proxy believes the helper still holds a key or button.
    internal bool Held=>keyboard.Busy||buttons.Count!=0;

    // Short connect attempt. A missing helper fails immediately; a busy pipe
    // waits at most ConnectTimeoutMs. Never throws, never retries here.
    internal bool EnsureConnected(){
        lock(gate){
            if(Connected)return true;
            return ConnectLocked();
        }
    }
    internal bool Connect()=>EnsureConnected();

    // Close the pipe and forget held state. The proxy stays reusable: a later
    // EnsureConnected starts a fresh connection.
    internal void Close(){
        lock(gate){Drop();}
    }
    public void Dispose()=>Close();

    bool ConnectLocked(){
        Drop();
        NamedPipeClientStream? candidate=null;
        try{
            candidate=new NamedPipeClientStream(".",pipeName,PipeDirection.InOut,
                PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
            candidate.Connect(ConnectTimeoutMs);
            if(!candidate.IsConnected){candidate.Dispose();return false;}
            pipe=candidate;connected=true;
            return true;
        }catch(Exception){
            try{candidate?.Dispose();}catch(Exception){}
            connected=false;
            return false;
        }
    }
    void Drop(){
        connected=false;
        var old=pipe;pipe=null;
        if(old!=null)try{old.Dispose();}catch(Exception){}
        keyboard.Forget();
        buttons.Clear();
        wheelX=wheelY=0;
    }

    static void Quiet(Task task){
        if(task.IsCompleted)return;
        _=task.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }
    static bool Wait(Task task,int milliseconds){
        try{
            if(task.Wait(milliseconds))return true;
        }catch(Exception){return false;}
        Quiet(task);
        return false;
    }
    // One request, one response line. Returns false only for a transport or
    // protocol failure, in which case the connection is dropped. A well-formed
    // {"ok":false} reply keeps the pipe and is reported through `ok`.
    bool Exchange(string request,out bool ok){
        ok=false;
        lock(gate){
            if(!Connected&&!ConnectLocked())return false;
            var p=pipe;
            if(p==null){Drop();return false;}
            try{
                byte[] data=Encoding.UTF8.GetBytes(request+"\n");
                if(!Wait(p.WriteAsync(data,0,data.Length),ResponseTimeoutMs)){Drop();return false;}
            }catch(Exception){Drop();return false;}
            string? line=ReadLine(p);
            if(line==null){Drop();return false;}
            try{
                using var doc=JsonDocument.Parse(line);
                if(doc.RootElement.ValueKind!=JsonValueKind.Object
                   ||!doc.RootElement.TryGetProperty("ok",out var value)
                   ||value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)){Drop();return false;}
                ok=value.GetBoolean();
                return true;
            }catch(Exception){Drop();return false;}
        }
    }
    string? ReadLine(NamedPipeClientStream p){
        byte[] buffer=new byte[MaxResponse];
        int used=0;
        while(true){
            int n;
            try{
                var read=p.ReadAsync(buffer,used,buffer.Length-used);
                if(!Wait(read,ResponseTimeoutMs))return null;
                n=read.Result;
            }catch(Exception){return null;}
            if(n<=0)return null;
            used+=n;
            int end=Array.IndexOf(buffer,(byte)'\n',0,used);
            if(end>=0){
                // Exactly one reply per request. Extra bytes would make the next
                // reply belong to an older command, so treat them as a desync.
                if(end!=used-1)return null;
                return Encoding.UTF8.GetString(buffer,0,end).TrimEnd('\r');
            }
            if(used>=buffer.Length)return null;
        }
    }

    // ---- Protocol commands -------------------------------------------------

    internal bool Enter(ulong token,double x,double y){
        if(!double.IsFinite(x)||!double.IsFinite(y))return false;
        lock(gate){
            if(!Connected&&!ConnectLocked())return false;
            // A new lifecycle starts with a clean partial-detent accumulator.
            wheelX=wheelY=0;
            return Exchange(JsonSerializer.Serialize(new{op="enter",token,x,y}),out bool ok)&&ok;
        }
    }
    internal bool Move(double x,double y){
        if(!double.IsFinite(x)||!double.IsFinite(y))return false;
        lock(gate){
            if(!Connected){Drop();return false;}
            // A refused move leaves no held state behind: the helper stays
            // connected and the caller withdraws the login route itself.
            return Exchange(JsonSerializer.Serialize(new{op="move",x,y}),out bool ok)&&ok;
        }
    }
    internal bool Alive(){
        lock(gate){
            if(!Connected){Drop();return false;}
            if(!Exchange("{\"op\":\"alive\"}",out bool ok)||!ok){Drop();return false;}
            return true;
        }
    }
    // Resolve a pending left-Command tap before a click or wheel, exactly like
    // the ordinary route. In login mode the core sends adapt=false, so this is
    // normally a no-op.
    internal bool PointerChord(){
        lock(gate){
            if(!Connected){Drop();return false;}
            bool ok=SendChord();
            return ok&&Connected;
        }
    }
    bool SendChord(){
        bool ok=true;
        keyboard.PointerChord((vk,down)=>{
            if(!ok)return;
            if(!SendKey(vk,down))ok=false;
        });
        return ok;
    }
    bool SendKey(int vk,bool down){
        bool ok=true;
        // One send is either the whole chord resolution or the key itself.
        if(!Exchange(JsonSerializer.Serialize(new{op="key",vk,down}),out bool accepted)||!accepted){
            ok=false;
            // The helper's held set is now unknown (or gone). Drop so both sides
            // restart from a clean slate on the next connection.
            Drop();
        }
        return ok;
    }
    internal bool Key(int hidCode,bool down,bool adapt,string os){
        lock(gate){
            if(!Connected){Drop();return false;}
            bool ok=true;
            keyboard.Key(hidCode,down,adapt&&os=="macOS",(vk,pressed)=>{
                if(!ok)return;
                if(!SendKey(vk,pressed))ok=false;
            });
            return ok&&Connected;
        }
    }
    internal bool Button(int code,bool down){
        lock(gate){
            if(!Connected){Drop();return false;}
            if(!Exchange(JsonSerializer.Serialize(new{op="button",code,down}),out bool ok)||!ok){Drop();return false;}
            if(down)buttons.Add(code);else buttons.Remove(code);
            return true;
        }
    }
    // Fractional scroll is accumulated per axis in wheel units and emitted only
    // in whole 120-unit detents, mirroring Input.RemoteScroll without a target
    // window to inspect on the secure desktop.
    static int TakeWheel(ref double remainder,double delta){
        if(!double.IsFinite(delta)||delta==0)return 0;
        remainder+=Math.Clamp(delta,-100,100)*120;
        int n=(int)Math.Truncate((remainder+Math.CopySign(1e-8,remainder))/120)*120;
        remainder-=n;
        if(Math.Abs(remainder)<1e-8)remainder=0;
        return n;
    }
    bool Wheel(int n,bool horizontal){
        if(!Exchange(JsonSerializer.Serialize(new{op="wheel",n,horizontal}),out bool ok)||!ok){Drop();return false;}
        return true;
    }
    internal bool Scroll(double dx,double dy){
        lock(gate){
            if(!Connected){Drop();return false;}
            int x=TakeWheel(ref wheelX,dx),y=TakeWheel(ref wheelY,dy);
            if(x!=0&&!Wheel(x,true))return false;
            if(y!=0&&!Wheel(y,false))return false;
            return true;
        }
    }
    // Never reconnects just to release. Every locally held key or button is
    // forgotten even when the helper is already gone.
    internal bool Release(){
        lock(gate){
            if(!Connected){Drop();return false;}
            bool ok=Exchange("{\"op\":\"release\"}",out bool accepted)&&accepted;
            keyboard.Forget();buttons.Clear();wheelX=wheelY=0;
            if(!ok){Drop();return false;}
            return true;
        }
    }

    // Pure protocol and accumulation checks. No pipe, helper or OS input.
    internal static bool SelfTest(){
        double r=0;
        for(int i=0;i<11;i++)if(TakeWheel(ref r,1.0/12)!=0)return false;
        if(TakeWheel(ref r,1.0/12)!=120||Math.Abs(r)>1e-6)return false;
        r=0;
        if(TakeWheel(ref r,0.5)!=0||Math.Abs(r-60)>1e-6)return false;
        if(TakeWheel(ref r,-0.25)!=0||Math.Abs(r-30)>1e-6)return false;
        if(TakeWheel(ref r,0.25)!=0||Math.Abs(r-60)>1e-6)return false;
        if(TakeWheel(ref r,0.5)!=120||Math.Abs(r)>1e-6)return false;
        r=0;
        for(int i=0;i<3;i++)if(TakeWheel(ref r,-0.25)!=0)return false;
        if(TakeWheel(ref r,-0.25)!=-120||Math.Abs(r)>1e-6)return false;
        if(TakeWheel(ref r,double.NaN)!=0||TakeWheel(ref r,double.PositiveInfinity)!=0)return false;
        if(TakeWheel(ref r,500)!=12000||Math.Abs(r)>1e-6)return false;
        if(TakeWheel(ref r,-3)!=-360||Math.Abs(r)>1e-6)return false;
        return true;
    }
}
