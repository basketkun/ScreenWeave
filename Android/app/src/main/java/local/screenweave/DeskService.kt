package local.screenweave

import android.app.*
import android.content.*
import android.content.pm.ServiceInfo
import android.hardware.display.DisplayManager
import android.hardware.input.InputManager
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.*
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.core.app.NotificationCompat
import java.io.File
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

internal object Hub {
    var state by mutableStateOf(J())
    val progress = androidx.compose.runtime.mutableStateMapOf<String,Long>()
    var message by mutableStateOf("")
    var access by mutableStateOf(false)
    var running by mutableStateOf(false)
    var active:DeskService?=null
    var activity:MainActivity?=null
    var focused=false
    var inApp=false
    var trackedMouse=-1
    val trackedKeyboards=mutableSetOf<Int>()
    fun clearTracked(){trackedMouse=-1;trackedKeyboards.clear()}
    var pick:List<Uri> by mutableStateOf(emptyList())
    var pendingShare:Triple<Long,String,Pair<String,String>>?=null
    var error by mutableStateOf("")
    @Volatile var handle=0L
    val main=Handler(Looper.getMainLooper())
    private var messageNo=0
    fun note(text:String){
        main.post{
            if(text.isNotBlank()){
                message=text;val version=++messageNo
                main.postDelayed({if(messageNo==version)message=""},4600)
            }
        }
    }
    fun send(v:J):J{
        val h=handle
        if(h==0L)return obj("error" to "共享服务未运行")
        return runCatching { J(Native.call(h,v.toString())) }.getOrElse { obj("error" to "请求未完成") }
    }
    fun action(op:String,vararg args:Pair<String,Any?>){
        val result=send(obj("op" to op,*args))
        if(result.has("error"))note(result.str("error"))
        refresh()
    }
    fun pref(key:String,v:Boolean)=action("prefs","values" to obj(key to v))
    fun group(key:String,v:Any)=action("layout",key to v)
    fun toggle(){
        if(!state.bool("is_leader") && state.map().bool("paused") && !state.bool("halted")){note("请在主设备上恢复全局共享");return}
        action("pause","paused" to state.bool("active"))
    }
    fun refresh(){
        if(handle==0L)return
        val next=send(obj("op" to "state"))
        if(!next.has("id"))return
        if(next.str("message")!=state.str("message"))note(next.str("message"))
        if(next.bool("halted")!=state.bool("halted") || next.map().bool("paused")!=state.map().bool("paused")){
            active?.getSharedPreferences("continuity",Context.MODE_PRIVATE)?.edit()
                ?.putBoolean("pausedByUser",next.bool("halted")||next.map().bool("paused"))?.apply()
        }
        val live=next.rows("transfers").filter{it.bool("started")}
        progress.keys.retainAll(live.map{it.str("id")}.toSet())
        live.forEach{progress[it.str("id")]=it.optLong("bytes")}
        state=next
        active?.clipboard?.updateSession(next)
        active?.clipboard?.prune(next)
        active?.updateNotification()
        InputService.instance?.update(next)
    }
    fun mouse(kind:Int,x:Double=0.0,y:Double=0.0,dx:Double=0.0,dy:Double=0.0,code:Int=0,down:Boolean=false):Boolean {
        return handle!=0L && Native.input(handle,kind,x,y,dx,dy,code,if(down)1 else 0)!=0
    }
    fun sendPicked(to:String,uris:List<Uri>,type:String,epoch:String=state.map().str("epoch"),tree:Boolean=false){
        active?.clipboard?.stage(to,uris,type,epoch,true,tree=tree)
    }
}

/** Resume a previously running service after an in-place package replacement.
 * Never launch an activity, start at boot, infer consent from old pairings,
 * or change the desk's pause, pairing, wake or system permission settings. */
class DeskUpdate:BroadcastReceiver(){
    override fun onReceive(c:Context,i:Intent){
        if(i.action!=Intent.ACTION_MY_PACKAGE_REPLACED || Hub.running ||
            !c.getSystemService(UserManager::class.java).isUserUnlocked ||
            !DeskService.resumeAfterUpdate(c))return
        runCatching{androidx.core.content.ContextCompat.startForegroundService(c,Intent(c,DeskService::class.java))}
    }
}

class DeskService:Service(),DisplayManager.DisplayListener {
    companion object {
        const val STOP="local.screenweave.STOP"
        const val BUBBLE="local.screenweave.BUBBLE"
        const val TOGGLE="local.screenweave.TOGGLE"
        private const val ID=4853
        private const val CHANNEL="local.screenweave.sharing"
        private const val RESUME="resumeOnOpen"
        fun rememberRunning(c:Context, running:Boolean) {
            c.getSharedPreferences("continuity",Context.MODE_PRIVATE).edit()
                .putBoolean(RESUME,running).apply()
        }
        fun resumeAfterUpdate(c:Context):Boolean {
            val settings=c.getSharedPreferences("continuity",Context.MODE_PRIVATE)
            return settings.getBoolean(RESUME,false) && !settings.getBoolean("pausedByUser",false)
        }
        fun resumeOnOpen(c:Context):Boolean {
            val settings=c.getSharedPreferences("continuity",Context.MODE_PRIVATE)
            if(settings.contains(RESUME))return settings.getBoolean(RESUME,false)
            // Pre-migration profiles have no launch preference. Only an
            // established, unpaused desk qualifies on a normal launcher open.
            return runCatching{
                val file=File(c.filesDir,"desk/desk-v1.json")
                if(!file.isFile||file.length() !in 1L..2_000_000L)return@runCatching false
                val saved=J(file.readText())
                saved.child("trusted").length()>0 && !saved.map().optBoolean("paused",true)
            }.getOrDefault(false)
        }
    }
    private var lastNotification=""
    private var recentDisplay=0L
    private val alive=AtomicBoolean(true)
    internal lateinit var clipboard:Board
    internal val files=Executors.newSingleThreadExecutor()
    private val displays by lazy{getSystemService(DisplayManager::class.java)}
    private var multicast:WifiManager.MulticastLock?=null
    private val continuity by lazy{Continuity(this)}
    internal fun updateContinuity(){continuity.settingsChanged()}
    internal fun reconcileScreen(){continuity.scheduleCheck()}
    internal fun impulse(){continuity.interaction()}
    private var registered=false
    private val inputs by lazy{getSystemService(InputManager::class.java)}
    private var watchDevices=false
    private val removals=object:InputManager.InputDeviceListener{
        override fun onInputDeviceAdded(id:Int){}
        override fun onInputDeviceChanged(id:Int){}
        override fun onInputDeviceRemoved(id:Int){
            if(Hub.trackedMouse==id||id in Hub.trackedKeyboards){
                Hub.action("release")
                Hub.note("键鼠已断开，控制已回到本机")
            }
        }
    }
    private fun watchInput(enabled:Boolean){
        if(enabled==watchDevices)return
        if(enabled)inputs.registerInputDeviceListener(removals,Hub.main)
        else{inputs.unregisterInputDeviceListener(removals);Hub.clearTracked()}
        watchDevices=enabled
    }
    private var unlisten:()->Unit={}
    private val screen=object:BroadcastReceiver(){
        override fun onReceive(c:Context,i:Intent){
            when(i.action){
                Intent.ACTION_SCREEN_OFF->continuity.sleep()
                Intent.ACTION_USER_PRESENT,Intent.ACTION_SCREEN_ON->{
                    if(i.action==Intent.ACTION_SCREEN_ON)continuity.screenOn() else continuity.scheduleCheck()
                    InputService.instance?.bubbleChanged()
                }
                Intent.ACTION_SHUTDOWN->Hub.action("suspend","enabled" to true)
            }
        }
    }
    override fun onBind(intent:Intent?)=null
    private fun notification():Notification {
        val v=Hub.state
        val pi=PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        val requests=v.waitingFiles()
        val open=PendingIntent.getActivity(this,0,Intent(this,MainActivity::class.java)
            .putExtra("openTransfers",requests>0),pi)
        fun service(action:String,n:Int)=PendingIntent.getService(this,n,Intent(this,DeskService::class.java).setAction(action),pi)
        val m=if(v.bool("active"))"暂停共享" else "恢复共享"
        return NotificationCompat.Builder(this,CHANNEL).setSmallIcon(R.drawable.ic_status)
            .setContentTitle("屏间 · "+v.str("status").ifBlank{"正在连接"})
            .setContentText(if(requests>0)"有 $requests 个文件请求待确认" else if(v.rows("pending").isNotEmpty())"有待确认的配对请求" else "已连接 "+v.rows("devices").count{it.bool("online")}+" 台其他设备")
            .setContentIntent(open).setOnlyAlertOnce(true).setSilent(true).setOngoing(true)
            .addAction(0,m,service(TOGGLE,1))
            .apply{if(Hub.access && !BuildConfig.TELEVISION)addAction(0,if(DeskBubble.enabled(this@DeskService))"隐藏悬浮球" else "显示悬浮球",service(BUBBLE,3))}
            .addAction(0,"退出",service(STOP,2)).build()
    }
    internal fun updateNotification(){
        val s=Hub.state
        continuity.changed(s)
        watchInput(s.bool("can_capture"))
        val tag=s.str("status")+s.rows("devices").count{it.bool("online")}+"/"+s.rows("pending").size+s.bool("active")+Hub.access+DeskBubble.enabled(this)+"/"+s.waitingFiles()
        if(lastNotification!=tag){lastNotification=tag;runCatching{getSystemService(NotificationManager::class.java).notify(ID,notification())}}
        if(s.bool("pairing")){
            if(multicast==null)runCatching{
                multicast=applicationContext.getSystemService(WifiManager::class.java).createMulticastLock("ScreenWeave-Discovery").apply{setReferenceCounted(false);acquire()}
            }
        }else releaseMulticast()
    }
    private fun releaseMulticast(){runCatching{multicast?.takeIf{it.isHeld}?.release()};multicast=null}
    override fun onCreate(){
        super.onCreate()
        try{
            val nm=getSystemService(NotificationManager::class.java)
            if(Build.VERSION.SDK_INT>=26)nm.createNotificationChannel(NotificationChannel(CHANNEL,"键鼠共享",NotificationManager.IMPORTANCE_LOW))
            if(Build.VERSION.SDK_INT>=29)startForeground(ID,notification(),ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
            else startForeground(ID,notification())
            val dir=File(filesDir,"desk");val inbox=File(filesDir,"received")
            val key=Credentials.load(this)
            val cfg=obj("op" to "open","dir" to dir.absolutePath,"inbox" to inbox.absolutePath,
                "identity" to key,"television" to BuildConfig.TELEVISION,"file_inbox" to true,"receiver_ready" to false,"os" to "Android","name" to Build.MODEL,"displays" to Displays.read(this))
            val r=J(Native.call(0,cfg.toString()))
            require(r.optLong("handle")!=0L){r.str("error")}
            Hub.handle=r.getLong("handle");Hub.active=this;Hub.running=true;Hub.error=""
            clipboard=Board(this)
            displays.registerDisplayListener(this,Hub.main)
            unlisten=Topology.listen(this,displays,::report)
            val filter=IntentFilter().apply{addAction(Intent.ACTION_SCREEN_OFF);addAction(Intent.ACTION_SCREEN_ON);addAction(Intent.ACTION_USER_PRESENT);addAction(Intent.ACTION_SHUTDOWN)}
            if(Build.VERSION.SDK_INT>=33)registerReceiver(screen,filter,RECEIVER_NOT_EXPORTED)else registerReceiver(screen,filter)
            registered=true
            continuity.start()
            Hub.send(obj("op" to "receiver_ready","enabled" to Hub.access,"native_ack" to true))
            Hub.refresh()
            val h=Hub.handle
            Thread({
                while(alive.get() && h==Hub.handle){
                    val s=Native.waitEvent(h,10000)?:continue
                    val event=runCatching{J(s)}.getOrNull()?:continue
                    if(!alive.get())break
                    // Leave coalescing in the bounded core queue while Compose is busy.
                    val done=java.util.concurrent.CountDownLatch(1)
                    val queued=android.os.SystemClock.uptimeMillis()
                    if(!Hub.main.post{try{
                        if(alive.get()&&h==Hub.handle)process(event,android.os.SystemClock.uptimeMillis()-queued)
                    }finally{done.countDown()}})break
                    done.await()
                }
            },"screenweave-events").apply{isDaemon=true;start()}
        }catch(t:Throwable){
            Hub.error=t.localizedMessage?:"无法启动局域网服务";stopSelf()
        }
    }
    override fun onStartCommand(i:Intent?,flags:Int,startId:Int):Int{
        when(i?.action){
            STOP->{rememberRunning(this,false);stopSelf()}
            TOGGLE->Hub.toggle()
            BUBBLE->DeskBubble.set(this,!DeskBubble.enabled(this))
            else->if(Hub.running)rememberRunning(this,true)
        }
        return if(i?.action==STOP) START_NOT_STICKY else START_STICKY
    }
    private var nativeAccepted=false
    private fun process(e:J,age:Long){
        val kind=e.str("kind")
        if(kind=="input" || kind=="motion"&&!e.bool("warp")){
            if(!nativeAccepted)return
            if(age>450){
                nativeAccepted=false
                InputService.instance?.release()
                Hub.send(obj("op" to "receiver_ready","enabled" to false))
                Hub.send(obj("op" to "receiver_ready","enabled" to Hub.access))
                return
            }
        }
        when(kind){
            "native_enter"->{
                nativeAccepted=InputService.instance?.readyForInput(e)==true&&
                    Hub.send(obj("op" to "native_confirm","token" to e.optLong("token"))).bool("ok")
                if(nativeAccepted&&!e.bool("login"))InputService.instance?.resumeNative(foreground=false)
            }
            "native_poll"->if(nativeAccepted&&Hub.access&&age<800)
                Hub.send(obj("op" to "native_alive","token" to e.optLong("token")))
            "progress"->{
                val id=e.str("id")
                if(Hub.progress.containsKey(id))Hub.progress[id]=e.optLong("bytes")
            }
            "changed"->Hub.refresh()
            "wake_display"->continuity.requestLight(e)
            "agent_scan"->AgentAccess.scan(e)
            "identify"->Hub.activity?.identify()?:InputService.instance?.identify()
            "release"->{nativeAccepted=false;Hub.clearTracked();Hub.activity?.releasePointer();InputService.instance?.release()}
            "capture"->{if(!e.bool("enabled"))Hub.activity?.releasePointer();InputService.instance?.capture(e.bool("enabled"))}
            "focus"->{Hub.state.put("focus",e.str("to"));Hub.state.put("remote",e.bool("remote"))}
            "motion"->{if(!e.bool("warp"))continuity.interaction();InputService.instance?.move(e)}
            "input"->InputService.instance?.applyInput(e)
            "invalidate"->clipboard.invalidate()
            "read_clipboard"->clipboard.read(e)
            "confirm_file"->clipboard.confirmFile(e)
            "clip_begin"->clipboard.beginImage(e)
            "clip_text","clip_image"->clipboard.receive(e)
            "clip_files"->{clipboard.offerFiles();Hub.note("对方已复制文件，点击「文件传输」选择接收位置");Hub.refresh()}
            "file_request"->Hub.refresh()
            "auto_file"->clipboard.accept(e.str("id"),"inbox",e.str("ticket"))
            "direct_file"->clipboard.accept(e.str("id"),"drop")
            "received"->{
                Hub.activity?.let{it.inboxVersion++}
                Hub.note(if(e.bool("external"))"已保存到接收文件夹" else "已保存到应用接收区")
            }
            "overrun"->Hub.action("pause","paused" to true)
        }
    }
    override fun onDisplayAdded(id:Int)=report()
    override fun onDisplayRemoved(id:Int)=report()
    override fun onDisplayChanged(id:Int){if(id==android.view.Display.DEFAULT_DISPLAY)continuity.reconcile(true);report()}
    internal fun report(){
        val serial=++recentDisplay
        Hub.main.postDelayed({if(serial==recentDisplay&&alive.get()){
            continuity.reconcile()
            if(Hub.state.bool("screen_off"))return@postDelayed
            val d=Displays.read(this)
            if(d.toString()!=Hub.state.optJSONArray("displays")?.toString())Hub.action("displays","displays" to d)
            else InputService.instance?.update(Hub.state)
        }},400)
    }
    override fun onDestroy(){
        NearbyLinks.shutdown()
        alive.set(false);Hub.running=false;watchInput(false);continuity.stop()
        InputService.instance?.bubbleChanged();InputService.instance?.deskStopped()
        runCatching{unlisten()}
        if(registered){runCatching{unregisterReceiver(screen)};displays.unregisterDisplayListener(this)}
        releaseMulticast()
        val h=Hub.handle;Hub.handle=0;Hub.active=null
        if(h!=0L)Native.call(h,obj("op" to "close").toString())
        files.shutdownNow();Hub.progress.clear();Hub.state=J()
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }
}
