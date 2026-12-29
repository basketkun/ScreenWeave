package local.screenweave

import android.content.ComponentName
import android.content.Context
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.SystemClock
import androidx.compose.runtime.*
import local.screenweave.PointerSession.Mode
import rikka.shizuku.Shizuku
import java.util.ArrayDeque

/** Optional receiver. There is no service or dispatch thread when disabled. */
internal class MouseBridge(private val app:InputService) {
    companion object {
        private const val REQUEST=1937
        var enabled by mutableStateOf(false)
            private set
        var connected by mutableStateOf(false)
            private set
        var needsManager by mutableStateOf(false)
            private set
        var status by mutableStateOf("使用系统无障碍触控，支持实时长按和拖动")
            private set
    }
    private val pref=app.getSharedPreferences("mouse",Context.MODE_PRIVATE)
    private val args=Shizuku.UserServiceArgs(ComponentName(app,PointerService::class.java))
        .daemon(false).processNameSuffix("mouse").version(2).tag("screenweave.pointer")
    private var open=true
    private var connection:Attempt?=null
    private val retry=PointerRetry()
    private val tryAgain=Runnable{bind()}
    private val stable=Runnable{if(connected)retry.stable()}
    private var want=false
    private var waiting=false
    private val session=PointerSession()
    private val receiving get()=session.mode==Mode.RECEIVING
    private val rejoinTimeout=Runnable{if(session.mode==Mode.REJOINING)unbind()}
    private var thread:HandlerThread?=null
    private var worker:Handler?=null
    @Volatile private var pipe:IMouseChannel?=null
    private data class Sample(val kind:Int,val display:Int=0,val x:Float=0f,val y:Float=0f,
        val code:Int=0,val down:Boolean=false,var dx:Float=0f,var dy:Float=0f)
    private val queue=ArrayDeque<Sample>()
    private var scheduled=false
    // A late Binder callback can belong to the session before a screen lock.
    // Check the exact attempt, including callbacks posted from Binder threads.
    private inner class Attempt:ServiceConnection,IBinder.DeathRecipient {
        var remote:IBinder?=null
        val timeout=Runnable{
            if(connection===this&&pipe==null)fail("已切到触控。若需要原生鼠标，请打开 Shizuku 后返回屏间",true)
        }
        override fun onServiceConnected(name:ComponentName,binder:IBinder){
            Hub.main.post{
                if(connection!==this||!open||!want||!receiving||pipe!=null)return@post
                Hub.main.removeCallbacks(timeout)
                val channel=IMouseChannel.Stub.asInterface(binder)
                if(!runCatching{binder.linkToDeath(this,0);remote=binder;channel.ready()}.getOrDefault(false)){
                    fail("原生鼠标暂不可用，已回到触控模式",!binder.isBinderAlive);return@post
                }
                // Do not clear a fallback touch that is still held. InputService
                // keeps the path of each press until its last button is up.
                thread=HandlerThread("screenweave-mouse",android.os.Process.THREAD_PRIORITY_DISPLAY).apply{start()}
                worker=Handler(thread!!.looper)
                pipe=channel
                ready()
            }
        }
        override fun onServiceDisconnected(name:ComponentName)=lost()
        override fun binderDied()=lost()
        private fun lost(){
            Hub.main.post{if(connection===this)fail("原生服务已断开，已回到触控模式",true)}
        }
    }
    private val grant=Shizuku.OnRequestPermissionResultListener{code,result->
        if(code==REQUEST&&open&&waiting){
            waiting=false
            if(result==PackageManager.PERMISSION_GRANTED)enable() else{
                setEnabled(false);status="未授权，继续使用触控模式"
            }
        }
    }
    private val available=Shizuku.OnBinderReceivedListener{if(open&&want&&connection==null)reconnect()}
    private val died=Shizuku.OnBinderDeadListener{
        if(open&&want)fail("Shizuku 已停止，当前使用触控模式")
    }
    init{
        want=pref.getBoolean("native",false);enabled=want;connected=false;needsManager=false
        status=if(want)"等待 Shizuku 与共享连接" else "使用系统无障碍触控，支持实时长按和拖动"
        Shizuku.addRequestPermissionResultListener(grant,Hub.main)
        Shizuku.addBinderDeadListener(died,Hub.main)
        Shizuku.addBinderReceivedListenerSticky(available,Hub.main)
    }
    private fun ready(){
        connected=true;needsManager=false
        Hub.main.removeCallbacks(stable)
        Hub.main.postDelayed(stable,30_000)
        status="原生鼠标已就绪 · 支持悬停、拖动与水平滚轮"
        // Let a stationary remote cursor appear as hover in the app under it
        // without waiting for the next physical mouse movement.
        app.nativeReady()
    }
    private fun granted()=runCatching{
        Shizuku.pingBinder()&&Shizuku.checkSelfPermission()==PackageManager.PERMISSION_GRANTED
    }.getOrDefault(false)
    fun update(canReceive:Boolean,trustedSource:String?,dark:Boolean){
        if(!session.update(canReceive,trustedSource,dark,pipe!=null))return
        Hub.main.removeCallbacks(rejoinTimeout)
        if(!open||!want)return
        when(session.mode){
            Mode.RECEIVING->{
                // Never re-launch the manager for a live binding. The app,
                // paired source and display must all be ready again first.
                if(pipe?.asBinder()?.isBinderAlive==true&&granted())ready()
                else {unbind();reconnect()}
            }
            Mode.ASLEEP,Mode.REJOINING->{
                connected=false;needsManager=false
                Hub.main.removeCallbacks(tryAgain);Hub.main.removeCallbacks(stable)
                release()
                status="已停止输入，等待解锁并恢复连接"
                if(session.mode==Mode.REJOINING)Hub.main.postDelayed(rejoinTimeout,20_000)
            }
            Mode.OFF->{unbind();status="等待允许控制且已连接的设备"}
        }
    }
    fun setEnabled(value:Boolean){
        if(!value){
            waiting=false;enabled=false;want=false;needsManager=false
            pref.edit().putBoolean("native",false).apply()
            unbind()
            status="使用系统无障碍触控，支持实时长按和拖动"
            return
        }
        if(!runCatching{Shizuku.pingBinder()&&Shizuku.getVersion()>=13}.getOrDefault(false)){
            status="请先打开并启动 Shizuku 13 或更高版本，再开启本选项";Hub.note(status);return
        }
        runCatching{
            if(Shizuku.checkSelfPermission()==PackageManager.PERMISSION_GRANTED)enable()
            else{
                waiting=true;status="请在 Shizuku 弹窗确认授权"
                Shizuku.requestPermission(REQUEST)
            }
        }.onFailure{waiting=false;status="无法申请授权，请检查 Shizuku 的应用管理"}
    }
    private fun enable(){
        enabled=true;want=true
        pref.edit().putBoolean("native",true).apply()
        reconnect()
    }
    fun reconnect(){
        if(!open||!want||connection!=null)return
        Hub.main.removeCallbacks(tryAgain)
        retry.restart()
        bind()
    }
    fun resume(foreground:Boolean){
        if(open&&want&&receiving&&!waiting&&connection==null&&
            retry.resume(SystemClock.elapsedRealtime(),foreground))reconnect()
    }
    private fun bind(){
        if(connection!=null||!open||!want)return
        if(!receiving){status="等待允许控制且已连接的设备";return}
        if(!granted()){
            retry.failure(SystemClock.elapsedRealtime(),false)
            needsManager=true
            status="请启动 Shizuku 并检查授权，当前使用触控模式";return
        }
        val attempt=Attempt()
        connection=attempt
        needsManager=false;status="正在连接原生鼠标"
        Hub.main.postDelayed(attempt.timeout,4500)
        runCatching{Shizuku.bindUserService(args,attempt)}.onFailure{
            if(connection===attempt)fail("无法连接原生鼠标，当前使用触控模式",true)
        }
    }
    private fun unbind(){
        Hub.main.removeCallbacks(rejoinTimeout)
        needsManager=false
        Hub.main.removeCallbacks(tryAgain)
        Hub.main.removeCallbacks(stable)
        val bound=connection;connection=null
        if(bound!=null){
            Hub.main.removeCallbacks(bound.timeout)
            runCatching{bound.remote?.unlinkToDeath(bound,0)}
        }
        val old=pipe;pipe=null;connected=false
        synchronized(queue){queue.clear();scheduled=false}
        if(old!=null){
            app.nativeDisconnected()
            runCatching{old.releaseMouse()}
        }
        thread?.quitSafely();thread=null;worker=null
        if(bound!=null){
            // Shizuku-API 13.1.5 distinguishes removing the local callback
            // from stopping the remote service. Failed starts have no death
            // callback, so explicitly detach before the next attempt.
            runCatching{Shizuku.unbindUserService(args,bound,false)}
            runCatching{Shizuku.unbindUserService(args,bound,true)}
        }
    }
    private fun fail(reason:String,retry:Boolean=false){
        unbind();if(!open)return
        if(!want||!receiving)return
        val now=SystemClock.elapsedRealtime()
        val delay=this.retry.failure(now,retry)
        if(delay!=null){
            status="触控模式 · 正在恢复原生鼠标"
            Hub.main.postDelayed(tryAgain,delay)
        }else{
            needsManager=true;status=reason
            if(this.retry.notifyOnce(now))Hub.note(reason)
        }
    }
    fun submit(kind:Int,display:Int,x:Float,y:Float,code:Int=0,down:Boolean=false,dx:Float=0f,dy:Float=0f):Boolean{
        val channel=pipe?:return false
        if(!receiving||!want)return false
        val sample=Sample(kind,display,x,y,code,down,dx,dy)
        synchronized(queue){
            val last=queue.peekLast()
            if(last!=null&&last.display==display&&kind==last.kind){
                if(kind==0)queue.removeLast()
                if(kind==2&&last.dx*dx>=0&&last.dy*dy>=0){
                    sample.dx=(last.dx+dx).coerceIn(-32f,32f)
                    sample.dy=(last.dy+dy).coerceIn(-32f,32f)
                    queue.removeLast()
                }
            }
            if(queue.size>=64){
                queue.clear();queue.addLast(Sample(-1))
                Hub.main.post{if(pipe===channel)fail("输入积压，已回到触控模式")}
                return true
            }
            queue.addLast(sample)
            if(!scheduled){scheduled=true;worker?.post{drain(channel)}}
        }
        return true
    }
    private fun drain(channel:IMouseChannel){
        while(true){
            val item=synchronized(queue){
                if(pipe!==channel)return
                queue.pollFirst()?:run{scheduled=false;return}
            }
            if(item.kind!=-1&&!receiving)continue
            val ok=runCatching{
                if(item.kind==-1){channel.releaseMouse();true}
                else channel.pointer(item.kind,item.display,item.x,item.y,item.code,item.down,item.dx,item.dy)
            }.getOrDefault(false)
            if(!ok){
                Hub.main.post{if(pipe===channel)fail("原生输入不可用，已恢复触控模式",true)}
                return
            }
        }
    }
    fun release(){
        val channel=pipe?:return
        synchronized(queue){
            queue.clear();queue.addLast(Sample(-1))
            if(!scheduled){scheduled=true;worker?.post{drain(channel)}}
        }
    }
    fun close(){
        open=false;waiting=false
        Shizuku.removeRequestPermissionResultListener(grant)
        Shizuku.removeBinderReceivedListener(available)
        Shizuku.removeBinderDeadListener(died)
        unbind()
    }
}
