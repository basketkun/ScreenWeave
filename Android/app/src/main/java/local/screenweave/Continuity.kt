package local.screenweave

import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.os.PowerManager
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

/** Retain the approved control channel while the panel sleeps. A separate,
 * explicit edge request can light the panel, never dismiss the keyguard. */
internal class Continuity(private val service:DeskService){
    private val settings=service.getSharedPreferences("continuity",Context.MODE_PRIVATE)
    private val pm=service.getSystemService(PowerManager::class.java)
    private val cm=service.getSystemService(ConnectivityManager::class.java)
    private val kg=service.getSystemService(KeyguardManager::class.java)
    private val wifi=service.applicationContext.getSystemService(WifiManager::class.java)
    private var running=false
    private var dark=false
    private var verifyStep=0
    private val verifyUnlock=Runnable{reconcile(true)}
    private var disconnected=false
    private var power:PowerManager.WakeLock?=null
    private var fast:WifiManager.WifiLock?=null
    private var lastInput=0L
    private var previous=""
    private var lowLatency=true
    private var keep=true
    private var edgeWake=true
    private var advertisedWake=false
    private var advertisedLock=false
    private var advertisedHint=""
    private val discovery=WakeDiscovery(service,
        changed={if(running&&dark)advertise()},
        reconnect={if(running&&dark&&keep&&edgeWake&&!pm.isInteractive)refreshLink()})
    private var compatible=false
    private fun needPower()=if(dark)keep else compatible
    private val network=object:ConnectivityManager.NetworkCallback(){
        override fun onAvailable(n:Network)=refreshLink()
        override fun onBlockedStatusChanged(n:Network,blocked:Boolean){if(!blocked)refreshLink()}
    }
    private fun refreshLink(){
        Hub.main.post{if(running&&service===Hub.active)Hub.send(obj("op" to "network_changed"))}
    }
    fun start(){
        if(running)return
        running=true
        settingsChanged()
        runCatching{cm.registerDefaultNetworkCallback(network)}
        reconcile(true)
    }
    fun settingsChanged(){
        keep=settings.getBoolean("keep",true)
        edgeWake=settings.getBoolean("wake",true)
        compatible=settings.getBoolean("background",false)
        lowLatency=settings.getBoolean("fast",true)
        if(!lowLatency)releaseFast()
        if(dark)sleep() else changed(Hub.state)
    }
    /** Broadcasts can arrive while Samsung has frozen our process, or
     * before KeyguardManager reflects the unlock. UI/display callbacks are
     * independent ways to resync. Nothing polls while the display is off. */
    fun reconcile(retry:Boolean=false){
        if(!running)return
        if(!pm.isInteractive){if(!dark)sleep() else advertise();return}
        if(kg.isKeyguardLocked||kg.isDeviceLocked){
            if(!dark)sleep() else advertise()
            if(retry&&verifyStep<6){
                Hub.main.removeCallbacks(verifyUnlock)
                Hub.main.postDelayed(verifyUnlock,longArrayOf(140,300,650,1250,2000,3000)[verifyStep++])
            }
            return
        }
        verifyStep=0;Hub.main.removeCallbacks(verifyUnlock)
        if(dark||disconnected||Hub.state.bool("screen_off"))wake()
    }
    fun screenOn(){
        scheduleCheck()
        // A frozen process can miss network callbacks. Recheck the link while
        // the keyguard is still visible, without changing the lock policy.
        if(running&&dark&&keep&&pm.isInteractive)refreshLink()
    }
    fun scheduleCheck(){
        verifyStep=0;reconcile(true)
    }
    fun sleep(){
        if(!running)return
        Hub.main.removeCallbacks(verifyUnlock)
        verifyStep=0
        dark=true
        Hub.focused=false
        InputService.instance?.release()
        releaseFast()
        advertise(true)
        if(disconnected==keep){
            disconnected=!keep
            Hub.action("suspend","enabled" to disconnected)
        }
        changed(Hub.state)
    }
    private fun advertise(force:Boolean=false){
        val allowed=keep&&edgeWake&&!pm.isInteractive
        val locked=keep&&pm.isInteractive&&(kg.isKeyguardLocked||kg.isDeviceLocked)
        val v=Hub.state
        val layout=v.map()
        val source=layout.str("source").ifEmpty{layout.str("lead")}
        val pc=if(allowed&&Hub.access&&v.prefs().bool("control")&&layout.bool("mouse")
            &&!layout.bool("paused")&&!v.bool("halted"))v.rows("devices").firstOrNull{
                it.str("id")==source&&it.str("os")=="Windows"&&!it.bool("temporary")&&!it.bool("bluetooth")
            }else null
        discovery.update(pc?.str("id").orEmpty(),pc?.bool("ready")==true)
        val hint=discovery.marker
        if(force||allowed!=advertisedWake||locked!=advertisedLock||hint!=advertisedHint){
            advertisedLock=locked
            advertisedWake=allowed
            advertisedHint=hint
            Hub.action("screen_off","enabled" to true,"wake" to allowed,"locked" to locked,"wake_hint" to hint)
        }
    }
    fun requestLight(event:J){
        if(!running||!dark||!keep||!edgeWake||pm.isInteractive)return
        val receiver=InputService.instance?:return
        if(!WakePanel.allowed(event.str("epoch"),event.str("from")))return
        runCatching{
            receiver.startActivity(Intent(receiver,WakePanel::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_EXCLUDE_FROM_RECENTS or Intent.FLAG_ACTIVITY_NO_ANIMATION)
                .putExtra("epoch",event.str("epoch")).putExtra("from",event.str("from")))
        }.onFailure{Hub.note("系统未允许点亮屏幕，请手动亮屏")}
        Hub.main.postDelayed({if(running)reconcile(true)},1000)
    }
    private fun wake(){
        if(!running||!pm.isInteractive||kg.isKeyguardLocked||kg.isDeviceLocked)return
        dark=false
        discovery.stop()
        advertisedHint=""
        advertisedLock=false
        advertisedWake=false
        releasePower()
        if(disconnected){disconnected=false;Hub.action("suspend","enabled" to false)}
        Hub.action("screen_off","enabled" to false)
        refreshLink()
        service.report()
    }
    fun changed(v:J){
        if(!running)return
        if(dark)advertise()
        val linked=v.rows("devices").count{it.bool("online")}
        val stats=v.child("connection_stats")
        val status="online="+linked+" active="+v.bool("active")+" dark="+dark+" timeouts="+stats.num("timeouts")+" closed="+stats.num("closed")+" resumed="+stats.num("resumes")+" reason="+stats.str("last")
        if(previous!=status){Log.i("ScreenWeaveLink",status);previous=status}
        val engaged=linked>0&&v.bool("active")
        if(!engaged)releaseFast()
        if(needPower()&&engaged){
            if(power?.isHeld!=true)renew.run()
        }else releasePower()
    }
    // Restricted to an active session. Samsung can freeze a foreground
    // connected-device service even with battery optimization disabled.
    // Automatic timeout also covers an unresponsive service.
    private val renew=object:Runnable{
        override fun run(){
            Hub.main.removeCallbacks(this)
            if(!running||!needPower()||!Hub.state.bool("active")||Hub.state.rows("devices").none{it.bool("online")})return
            runCatching{
                val w=power?:pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,"ScreenWeave:ConnectedDesk").apply{setReferenceCounted(false)}.also{power=it}
                w.acquire(10*60_000L)
                Hub.main.postDelayed(this,9*60_000L)
            }
        }
    }
    private fun releasePower(){
        Hub.main.removeCallbacks(renew)
        power?.let{if(it.isHeld)runCatching{it.release()}}
        power=null
    }
    private val idle=object:Runnable{
        override fun run(){
            val left=4500L-(SystemClock.uptimeMillis()-lastInput)
            if(left>0&&running)Hub.main.postDelayed(this,left) else releaseFast()
        }
    }
    fun interaction(){
        if(!running||dark||!lowLatency||Build.VERSION.SDK_INT<29)return
        lastInput=SystemClock.uptimeMillis()
        if(fast!=null)return
        runCatching{
            fast=wifi.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY,"ScreenWeave:Pointer").apply{setReferenceCounted(false);acquire()}
            Hub.main.postDelayed(idle,4500L)
        }
    }
    private fun releaseFast(){
        Hub.main.removeCallbacks(idle)
        fast?.let{if(it.isHeld)runCatching{it.release()}}
        fast=null
    }
    fun stop(){running=false;discovery.stop();Hub.main.removeCallbacks(verifyUnlock);releaseFast();releasePower();runCatching{cm.unregisterNetworkCallback(network)}}
}

@Composable internal fun ContinuityControls(a:MainActivity){
    val prefs=remember{a.getSharedPreferences("continuity",Context.MODE_PRIVATE)}
    var keep by remember{mutableStateOf(prefs.getBoolean("keep",true))}
    var wake by remember{mutableStateOf(prefs.getBoolean("wake",true))}
    Panel{
        Line("屏幕熄灭后","移入时点亮，解锁由本人完成。"){
            var expanded by remember{mutableStateOf(false)}
            val modes=listOf("自动唤醒","仅保持连接","断开连接")
            Box{
                TextButton(onClick={expanded=true}){Text(modes[if(!keep)2 else if(wake)0 else 1])}
                DropdownMenu(expanded=expanded,onDismissRequest={expanded=false}){
                    modes.forEachIndexed{i,name->
                        DropdownMenuItem(text={Text(name)},onClick={
                            expanded=false;keep=i!=2;wake=i==0
                            prefs.edit().putBoolean("keep",keep).putBoolean("wake",wake).apply()
                            Hub.active?.updateContinuity()
                        })
                    }
                }
            }
        }
    }
}

@Composable internal fun BackgroundControls(a:MainActivity,v:J){
    val prefs=remember{a.getSharedPreferences("continuity",Context.MODE_PRIVATE)}
    var compatible by remember{mutableStateOf(prefs.getBoolean("background",false))}
    var fast by remember{mutableStateOf(prefs.getBoolean("fast",true))}
    fun set(k:String,value:Boolean){prefs.edit().putBoolean(k,value).apply();Hub.active?.updateContinuity()}
    val battery=a.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(a.packageName)
    val stats=v.child("connection_stats")
    fun open(i:Intent){runCatching{a.startActivity(i)}.onFailure{Hub.note("请打开系统设置中的应用信息 → 屏间 → 电池")}}
    Heading("连接与电池")
    Panel{
        BubbleOption(a)
        Rule()
        Line("后台连接兼容","有设备共享时请求保持处理器运行，避免亮屏切后台后断开。暂停或断开后释放。可能增加耗电。"){
            Switch(compatible,{compatible=it;set("background",it)})
        }
        if(Build.VERSION.SDK_INT>=29){
            Rule()
            Line("移动时降低延迟","仅在鼠标活动期间请求低延迟 Wi-Fi，闲置后自动释放。实际效果由系统决定。"){
                Switch(fast,{fast=it;set("fast",it)})
            }
        }
        if(!battery || stats.num("timeouts")>0){
            Rule()
            val samsung=Build.MANUFACTURER.equals("samsung",ignoreCase=true)
            val tip=when{
                !battery->"息屏后经常断开时，可将屏间的电池用量设为不受限制。"
                samsung&&prefs.getBoolean("keep",true)&&prefs.getBoolean("wake",true)->"已允许后台运行。息屏断线时，从 Windows 碰边可尝试重连。几秒后仍未亮屏，按一次平板电源键即可重试。"
                samsung->"已允许后台运行。手动点亮平板后，屏间会尝试重连。"
                else->"已免电池优化。若息屏时断开，点亮后会自动重连。"
            }
            Line("后台连接",tip){
                if(!battery)TextButton(onClick={open(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS,Uri.parse("package:"+a.packageName)))}){Text("应用设置")}
            }
        }
    }
    Spacer(Modifier.height(8.dp))
    Hint("本次连接中断 "+stats.num("closed")+" 次，恢复 "+stats.num("resumes")+" 次。"+stats.str("last").let{if(it.isEmpty())"" else "最近一次原因为"+it+"。"})
}
