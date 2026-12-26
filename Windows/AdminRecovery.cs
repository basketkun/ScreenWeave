using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenWeave;

// Only an existing grant can enter this loop. There is intentionally no
// installation or UAC callback in the reconnection contract.
static class AdminRecovery {
    internal static bool CanRestore(bool enabled,bool registered,bool stale,bool busy,bool closing,bool desktop)=>
        enabled&&registered&&!stale&&!busy&&!closing&&desktop;

    internal static async Task Run(Func<CancellationToken,Task> session,CancellationToken stop,
        Func<int,CancellationToken,Task>? pause=null){
        int[] delays={300,1200,4000};
        pause??=Task.Delay;
        for(int failures=0;;){
            stop.ThrowIfCancellationRequested();
            long start=Environment.TickCount64;
            try{await session(stop);}
            catch(UnauthorizedAccessException){throw;}
            catch(Exception)when(!stop.IsCancellationRequested&&failures<delays.Length){}
            stop.ThrowIfCancellationRequested();
            if(Environment.TickCount64-start>30000)failures=0;
            if(failures>=delays.Length)throw new IOException();
            await pause(delays[failures++],stop);
        }
    }

    internal static async Task<bool> SelfTest(){
        // A new controller after a simulated app restart gets the same
        // decision from stored state. A missing grant never self-installs.
        for(int mask=0;mask<64;mask++){
            bool Flag(int bit)=>(mask&(1<<bit))!=0;
            if(CanRestore(Flag(0),Flag(1),Flag(2),Flag(3),Flag(4),Flag(5))!=(mask==35))return false;
        }
        Task NoDelay(int _,CancellationToken token)=>Task.Delay(0,token);
        int opened=0;
        for(int boot=0;boot<2;boot++){
            using var stop=new CancellationTokenSource();
            int count=0;
            try{
                await Run(token=>{
                    count++;
                    if(count==1)throw new IOException();
                    opened++;
                    if(count==3)stop.Cancel();
                    return Task.CompletedTask;
                },stop.Token,NoDelay);
                return false;
            }catch(OperationCanceledException)when(stop.IsCancellationRequested){}
            if(count!=3)return false;
        }
        int denied=0,unavailable=0;
        try{await Run(_=>{denied++;throw new UnauthorizedAccessException();},default,NoDelay);return false;}
        catch(UnauthorizedAccessException){}
        try{await Run(_=>{unavailable++;throw new IOException();},default,NoDelay);return false;}
        catch(IOException){}
        using var disable=new CancellationTokenSource();
        int attempts=0;
        try{
            await Run(_=>{attempts++;return Task.CompletedTask;},disable.Token,(_,_)=>{
                disable.Cancel();return Task.CompletedTask;
            });
            return false;
        }catch(OperationCanceledException)when(disable.IsCancellationRequested){}
        return opened==4&&denied==1&&unavailable==4&&attempts==1;
    }
}
