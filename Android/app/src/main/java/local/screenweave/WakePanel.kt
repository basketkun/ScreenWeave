package local.screenweave
import android.os.Build

import android.app.Activity
import android.content.Context
import android.graphics.Color
import android.os.Bundle
import android.os.PowerManager
import android.view.Gravity
import android.view.WindowManager
import android.widget.TextView

/** Opaque, private and short lived. No unlock flags or keyguard dismissal.
 * The previous task is restored as soon as the display turns on. */
class WakePanel:Activity(){
    companion object {
        internal fun allowed(epoch:String,source:String):Boolean {
            val svc=Hub.active?:return false
            val prefs=svc.getSharedPreferences("continuity",Context.MODE_PRIVATE)
            if(!prefs.getBoolean("wake",true)||!prefs.getBoolean("keep",true)||!Hub.access)return false
            val v=Hub.send(obj("op" to "state"))
            val layout=v.map()
            return v.bool("active") && v.bool("screen_off") && v.prefs().bool("control") && layout.bool("mouse") &&
                epoch.isNotEmpty() && epoch==layout.str("epoch") && source.isNotEmpty() &&
                source==layout.str("source").ifEmpty{layout.str("lead")} &&
                v.rows("devices").any{it.str("id")==source && it.bool("ready") && !it.bool("temporary")}
        }
    }
    private val end=Runnable{if(!isFinishing && !isDestroyed)finishAndRemoveTask()}
    override fun onCreate(state:Bundle?){
        super.onCreate(state)
        if(state!=null||!allowed(intent.getStringExtra("epoch").orEmpty(),intent.getStringExtra("from").orEmpty())||
            getSystemService(PowerManager::class.java).isInteractive){finishAndRemoveTask();return}
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE)
        if(Build.VERSION.SDK_INT>=27){
            setShowWhenLocked(true)
            setTurnScreenOn(true)
        }else{
            @Suppress("DEPRECATION")
            window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON)
        }
        setContentView(TextView(this).apply{
            text="屏间 · 碰边唤醒";gravity=Gravity.CENTER;setTextColor(Color.LTGRAY);setBackgroundColor(Color.BLACK)
        })
        window.decorView.postDelayed(end,1600)
    }
    override fun onWindowFocusChanged(focused:Boolean){
        super.onWindowFocusChanged(focused)
        if(focused)window.decorView.postDelayed(end,300)
    }
    override fun onDestroy(){
        window.decorView.removeCallbacks(end)
        super.onDestroy()
        Hub.active?.reconcileScreen()
    }
}
