using System;

namespace ScreenWeave;

sealed partial class Input {
    enum InputResult { Applied,TargetChanged,Delayed,Refused,Disconnected }
    // Admission is strict. Once Windows has the pointer, a foreground change,
    // a late receipt or a delayed GetCursorPos is not evidence of a disconnection.
    // Count independent motion samples only. A click never renews a rejection.
    struct MotionCheck {
        long first,last;
        int failures;
        internal bool Pending=>failures!=0;
        internal bool Due(long now,long verified)=>Pending?now-last>=40:now-verified>=120;
        internal bool Miss(long now){
            // Avoid counting a burst in one dispatch batch or adding up
            // unrelated misses separated by idle time.
            if(failures==0||now<last||now-last>300){
                first=last=now;failures=1;
            }else if(now-last>=40){
                last=now;failures++;
            }
            return failures>=3&&now-first>=180;
        }
        internal bool Confirm(){
            bool recovered=Pending;
            this=default;
            return recovered;
        }
    }
    MotionCheck motionCheck;
    Point? attemptedPoint;
    int actionGeneration;
    static string Failure(InputResult result)=>result switch {
        InputResult.TargetChanged=>"target_changed",
        InputResult.Delayed=>"input_delayed",
        InputResult.Refused=>"input_refused",
        InputResult.Disconnected=>"writer_lost",
        _=>"position_mismatch"
    };
    static bool Lost(InputResult result)=>result==InputResult.Disconnected;
    void MissedMotion(InputResult result,long now){
        if(!accepted||!CheckDesktop())return;
        if(!motionCheck.Pending||Lost(result))Report(Failure(result));
        if(Lost(result)||motionCheck.Miss(now))
            RejectPointer(routeToken,IntPtr.Zero,false,default,now);
    }
    bool PositionSafe(){
        if(!motionCheck.Pending)return true;
        if(attemptedPoint is not {} wanted||!GetCursorPos(out var cursor)||!At(cursor,wanted.X,wanted.Y))return false;
        requestedPoint=wanted;
        motionCheck.Confirm();
        lastVerified=Environment.TickCount64;
        Report("position_restored");
        return true;
    }
    void DropAction(InputResult result){
        if(!accepted||!CheckDesktop())return;
        Report(Failure(result));
        if(Lost(result)){
            RejectPointer(routeToken,IntPtr.Zero,false,default,Environment.TickCount64);
            return;
        }
        // Reset is an ordered release of held input, never a replay. It can
        // run even with a pending receipt or no foreground window. Forget the
        // paired local bookkeeping without injecting another set of key-ups.
        ++actionGeneration;
        pointerWriter?.Write(default);
        keyboard.Forget();
        buttons.Clear();
        remoteWheel=default;
        if(result==InputResult.Refused&&Environment.TickCount64-lastInputNotice>8000){
            lastInputNotice=Environment.TickCount64;
            Notice("Windows 未接收刚才的操作，已松开按键。请确认当前窗口可操作");
        }
    }
    internal static bool ContinuitySelfTest(){
        foreach(var outcome in new[]{InputResult.TargetChanged,InputResult.Delayed,InputResult.Refused,InputResult.Applied}){
            var monitor=new MotionCheck();
            if(Lost(outcome)||monitor.Miss(10)||!monitor.Pending||monitor.Due(20,0))return false;
            for(int i=0;i<500;i++)if(monitor.Miss(35))return false;
            if(!monitor.Due(50,0)||!monitor.Confirm()||monitor.Pending||monitor.Confirm())return false;
            if(monitor.Miss(100)||monitor.Miss(200)||monitor.Miss(550))return false;
            if(monitor.Miss(630)||!monitor.Miss(730)||!monitor.Confirm())return false;
        }
        return Lost(InputResult.Disconnected);
    }
}
