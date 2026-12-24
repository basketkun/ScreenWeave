package local.screenweave

import android.content.Context
import android.os.Binder
import android.os.SystemClock
import android.view.Display
import android.view.InputDevice
import android.view.InputEvent
import android.view.MotionEvent
import kotlin.system.exitProcess

/**
 * Optional Shizuku UserService. The manager starts this non-daemon service
 * only after an explicit user grant. It accepts typed mouse events from our
 * own uid only, and does not expose a service to third party applications.
 */
class PointerService(context:Context):IMouseChannel.Stub() {
    private val owner=context.applicationInfo.uid
    private val manager=runCatching {
        val cls=runCatching{Class.forName("android.hardware.input.InputManagerGlobal")}
            .getOrElse{Class.forName("android.hardware.input.InputManager")}
        cls.getMethod("getInstance").invoke(null)
    }.getOrNull()
    private val send=runCatching{manager!!.javaClass.getMethod("injectInputEvent",InputEvent::class.java,Integer.TYPE)}.getOrNull()
    private val setDisplay=runCatching{InputEvent::class.java.getMethod("setDisplayId",Integer.TYPE)}.getOrNull()
    private val setButton=runCatching{MotionEvent::class.java.getMethod("setActionButton",Integer.TYPE)}.getOrNull()
    private val properties=arrayOf(MotionEvent.PointerProperties().apply{id=0;toolType=MotionEvent.TOOL_TYPE_MOUSE})
    private val coords=arrayOf(MotionEvent.PointerCoords())
    private var buttons=0
    private var displayId=Display.DEFAULT_DISPLAY
    private var x=0f;private var y=0f
    private var start=0L
    private var present=false
    private fun allowed()=owner>=10000&&Binder.getCallingUid()==owner
    override fun ready()=allowed()&&manager!=null&&send!=null&&setButton!=null
    private fun emit(action:Int,button:Int=0,h:Float=0f,v:Float=0f):Boolean {
        val now=SystemClock.uptimeMillis()
        coords[0].apply {
            clear();x=this@PointerService.x;y=this@PointerService.y
            pressure=if(buttons==0)0f else 1f
            if(action==MotionEvent.ACTION_SCROLL){
                setAxisValue(MotionEvent.AXIS_HSCROLL,h)
                setAxisValue(MotionEvent.AXIS_VSCROLL,v)
            }
        }
        val e=MotionEvent.obtain(if(start==0L)now else start,now,action,1,properties,coords,0,
            buttons,1f,1f,0,0,InputDevice.SOURCE_MOUSE,0)
        return try{
            if(displayId!=Display.DEFAULT_DISPLAY&&setDisplay==null)return false
            setDisplay?.invoke(e,displayId)
            if(button!=0)setButton!!.invoke(e,button)
            send?.invoke(manager,e,0)==true
        }finally{e.recycle()}
    }
    private fun end(){
        if(buttons!=0){
            buttons=0
            runCatching{emit(MotionEvent.ACTION_CANCEL)}
        }else if(present)runCatching{emit(MotionEvent.ACTION_HOVER_EXIT)}
        present=false;start=0L
    }
    @Synchronized override fun pointer(kind:Int,display:Int,x:Float,y:Float,button:Int,pressed:Boolean,horizontal:Float,vertical:Float):Boolean{
        if(!allowed()||kind !in 0..2||display<0||x !in 0f..65535f||y !in 0f..65535f||
            horizontal !in -64f..64f||vertical !in -64f..64f||kind==1&&button !in 1..5)return false
        val token=Binder.clearCallingIdentity()
        try{
            if(displayId!=display){end();displayId=display}
            this.x=x;this.y=y
            val ok=runCatching{
                when(kind){
                    0->{
                        present=true
                        emit(if(buttons==0)MotionEvent.ACTION_HOVER_MOVE else MotionEvent.ACTION_MOVE)
                    }
                    1->{
                        val mask=1 shl (button-1)
                        if((buttons and mask!=0)==pressed)return@runCatching true
                        if(pressed){
                            val first=buttons==0
                            buttons=buttons or mask
                            if(first)start=SystemClock.uptimeMillis()
                            (!first||emit(MotionEvent.ACTION_DOWN))&&emit(MotionEvent.ACTION_BUTTON_PRESS,mask)
                        }else{
                            buttons=buttons and mask.inv()
                            val released=emit(MotionEvent.ACTION_BUTTON_RELEASE,mask)
                            if(buttons==0){
                                val up=emit(MotionEvent.ACTION_UP)
                                start=0L
                                up&&released
                            }else released
                        }
                    }
                    else->emit(MotionEvent.ACTION_SCROLL,h=horizontal,v=vertical)
                }
            }.getOrDefault(false)
            if(!ok)end()
            return ok
        }finally{Binder.restoreCallingIdentity(token)}
    }
    @Synchronized override fun releaseMouse(){
        if(!allowed())return
        val token=Binder.clearCallingIdentity()
        try{end()}finally{Binder.restoreCallingIdentity(token)}
    }
    @Synchronized override fun destroy(){
        val caller=Binder.getCallingUid()
        if(caller!=owner&&caller!=2000&&caller!=0)return
        val token=Binder.clearCallingIdentity()
        try{end()}finally{Binder.restoreCallingIdentity(token)}
        exitProcess(0)
    }
}
