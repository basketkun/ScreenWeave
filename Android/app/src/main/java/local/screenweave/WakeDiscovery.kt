package local.screenweave

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.SystemClock
import android.util.Log
import java.util.UUID

/** Public mDNS data can only ask us to retry our existing authenticated
 * connection. No address, device identity or action comes from the LAN. */
internal class WakeNotice(val marker:String = UUID.randomUUID().toString().replace("-","").take(16)) {
    private var next=0L
    fun accept(name:String,now:Long):Boolean {
        val prefix="sw-$marker-"
        if(now<next || name.length!=prefix.length+8 || !name.startsWith(prefix,true))return false
        if(!name.takeLast(8).all{it in "0123456789abcdefABCDEF"})return false
        next=now+3000
        return true
    }
}

/** NSD runs in Android's connectivity service. Subscribe once per screen-off
 * session and stop on wake, loss of consent, pause, or service shutdown. */
internal class WakeDiscovery(
    context:Context,private val changed:()->Unit,private val reconnect:()->Unit
){
    private val nsd=context.getSystemService(NsdManager::class.java)
    private var current:Listener?=null
    private var failed=false
    val marker:String get()=current?.takeIf{it.started}?.notice?.marker.orEmpty()
    private inner class Listener(val source:String):NsdManager.DiscoveryListener {
        val notice=WakeNotice()
        var started=false
        private fun post(f:()->Unit){Hub.main.post{if(current===this)f()}}
        override fun onDiscoveryStarted(type:String)=post{
            started=true
            Log.i("ScreenWeaveLink","sleep discovery ready")
            changed()
        }
        override fun onServiceFound(info:NsdServiceInfo)=post{
            if(started && notice.accept(info.serviceName.orEmpty(),SystemClock.elapsedRealtime())){
                Log.i("ScreenWeaveLink","sleep discovery matched")
                reconnect()
            }
        }
        override fun onServiceLost(info:NsdServiceInfo){}
        override fun onDiscoveryStopped(type:String)=post{failed=true;current=null;changed()}
        override fun onStartDiscoveryFailed(type:String,error:Int)=post{
            failed=true;current=null
            Log.w("ScreenWeaveLink","sleep discovery unavailable ($error)")
            changed()
        }
        override fun onStopDiscoveryFailed(type:String,error:Int){
            Log.w("ScreenWeaveLink","sleep discovery stop failed ($error)")
        }
    }
    fun update(source:String,ready:Boolean) {
        if(source.isEmpty()){stop();return}
        if(current?.source==source || failed)return
        stop()
        // Only an established permanent source arms discovery. Once armed it
        // must survive loss of that very connection while the tablet sleeps.
        if(!ready)return
        val listener=Listener(source)
        current=listener
        runCatching{nsd.discoverServices("_swwake._udp.",NsdManager.PROTOCOL_DNS_SD,listener)}
            .onFailure{current=null;failed=true}
    }
    fun stop(){
        failed=false
        val previous=current?:return
        current=null
        runCatching{nsd.stopServiceDiscovery(previous)}
    }
}
