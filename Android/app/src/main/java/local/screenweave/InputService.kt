package local.screenweave

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.AccessibilityServiceInfo
import android.content.Context
import android.graphics.*
import android.graphics.drawable.GradientDrawable
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.*
import android.view.accessibility.AccessibilityEvent
import android.widget.TextView
import kotlin.math.*
import java.util.concurrent.atomic.AtomicLong

/** Opt-in, scoped to the current trusted session. Never subscribes to global
 * motion-event sources: that would consume local touchscreen/stylus input. */
class InputService:AccessibilityService(){
    companion object { internal var instance:InputService?=null }
    private val main=Handler(Looper.getMainLooper())
    private val wm by lazy { getSystemService(WindowManager::class.java) }
    private val strips=ArrayList<Edge>()
    private var layoutToken=""
    private var captured:Edge?=null
    private var active=false
    private var canReceive=false
    private var cursor:Pointer?=null
    private var cursorWM:WindowManager?=null
    private var screen="builtin"
    private var rx=0f;private var ry=0f
    private lateinit var touch:TouchStream
    private lateinit var lockTouch:TouchStream
    private var lockGeneration:Int?=null
    private var lockEpoch=""
    private val power by lazy { getSystemService(android.os.PowerManager::class.java) }
    private val keyguard by lazy { getSystemService(android.app.KeyguardManager::class.java) }
    private fun lockedNow()=keyguard.isKeyguardLocked||keyguard.isDeviceLocked
    private fun allowLock(generation:Int?,epoch:String):Boolean{
        val v=Hub.state
        return generation!=null&&generation==v.num("login_generation")&&epoch.isNotEmpty()&&
            epoch==v.map().str("epoch")&&v.bool("login_input")&&v.bool("screen_off")&&
            power.isInteractive&&lockedNow()
    }
    internal fun readyForInput(e:J):Boolean{
        if(!Hub.access||Hub.state.map().str("epoch")!=e.str("epoch"))return false
        return if(e.bool("login"))::lockTouch.isInitialized&&allowLock(e.num("login_generation"),e.str("epoch"))
            else canReceive&&Hub.state.bool("active")&&::touch.isInitialized&&power.isInteractive&&!lockedNow()
    }
    private var native:MouseBridge?=null
    private var bubble:DeskBubble?=null
    internal fun bubbleChanged(){bubble?.update(Hub.state)}
    internal fun nativeMode(value:Boolean){native?.setEnabled(value)}
    internal fun reconnectNative(){native?.reconnect()}
    internal fun resumeNative(foreground:Boolean){native?.resume(foreground)}
    internal fun nativeDisconnected(){pointerRoute.lostNative()}
    internal fun nativeReady(){
        if(!canReceive||lockGeneration!=null||!power.isInteractive||lockedNow()||!Hub.state.bool("active"))return
        if(panel==null||(layer==null&&cursor==null)||pointerRoute.buttons!=0||touch.inProgress)return
        val display=Displays.idOf(screen)?:return
        native?.submit(0,display,rx,ry)
    }
    private val pressed=mutableMapOf<Int,Long>()
    private var meta=0
    private var lastWarning=0L
    private var armAt=0L
    private var nextDraw=false
    private val sentKeys=mutableSetOf<Int>()
    override fun onServiceConnected(){
        super.onServiceConnected()
        touch=TouchStream(this,main,::warn){canReceive&&power.isInteractive&&!lockedNow()}
        lockTouch=TouchStream(this,main,::warn){allowLock(lockGeneration,lockEpoch)}
        if(!BuildConfig.TELEVISION){
            native=MouseBridge(this)
            bubble=DeskBubble(this)
        }
        instance=this;Hub.access=true
        if(Build.VERSION.SDK_INT>=33){
            serviceInfo=serviceInfo.apply{flags=flags or AccessibilityServiceInfo.FLAG_INPUT_METHOD_EDITOR}
        }
        if(Hub.handle!=0L)Hub.action("receiver_ready","enabled" to true) else update(Hub.state)
    }
    override fun onInterrupt(){release()}
    override fun onDestroy(){
        bubble?.remove();bubble=null;stopSharing();native?.close();native=null;instance=null;Hub.access=false
        if(Hub.handle!=0L){
            Hub.action("receiver_ready","enabled" to false)
            if(Hub.state.bool("active") && Hub.state.bool("source"))Hub.action("pause","paused" to true)
        }
        super.onDestroy()
    }
    override fun onAccessibilityEvent(event:AccessibilityEvent?){
        if(event?.eventType==AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED){
            if(Hub.state.bool("screen_off"))Hub.active?.reconcileScreen()
            if(event.isPassword)release()
        }
    }
    private fun warn(s:String){
        if(SystemClock.elapsedRealtime()-lastWarning>3000){lastWarning=SystemClock.elapsedRealtime();Hub.note(s)}
    }
    private fun winParams(w:Int,h:Int,flags:Int)=WindowManager.LayoutParams(
        w,h,WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
        WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN or flags,PixelFormat.TRANSLUCENT
    ).apply{
        gravity=Gravity.TOP or Gravity.LEFT
        if(Build.VERSION.SDK_INT>=30){
            layoutInDisplayCutoutMode=WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_ALWAYS
            setFitInsetsTypes(0)
        }
        title="屏间 · 屏幕交界"
    }
    private fun overlayManager(d:Display):WindowManager {
        val context=createDisplayContext(d)
        return if(Build.VERSION.SDK_INT>=30&&d.displayId!=Display.DEFAULT_DISPLAY)
            context.createWindowContext(WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,null).getSystemService(WindowManager::class.java)
        else if(d.displayId==Display.DEFAULT_DISPLAY)wm else context.getSystemService(WindowManager::class.java)
    }
    private fun screenFor(tag:String):Display?{
        val id=Displays.idOf(tag)?:return null
        return getSystemService(DisplayManager::class.java).getDisplay(id)
    }
    internal fun update(v:J){
        bubble?.update(v)
        val l=v.map()
        active=!BuildConfig.TELEVISION&&Build.VERSION.SDK_INT>=26&&v.bool("can_capture")&&l.bool("mouse")
        canReceive=v.bool("can_receive")
        val origin=l.str("source").ifEmpty{l.str("lead")}
        val provider=v.rows("devices").firstOrNull{it.str("id")==origin}
        val hold=provider!=null&&!provider.bool("temporary")&&!provider.child("info").bool("halted")&&
            !v.bool("halted")&&!v.bool("suspended")&&!l.bool("paused")&&l.bool("mouse")&&v.prefs().bool("control")
        native?.update(canReceive&&l.bool("mouse")&&provider?.bool("ready")==true,
            origin.takeIf{hold},v.bool("screen_off"))
        val token=l.str("epoch")+Displays.generation+active+canReceive+v.bool("login_input")+v.num("login_generation")+v.rows("devices").map{it.str("id")+it.bool("ready")+it.child("info").bool("control")}.toString()
        if(token==layoutToken)return
        stopSharing();layoutToken=token
        if(!active||Build.VERSION.SDK_INT<26)return
        val map=l.rows("screens");val me=v.str("id")
        for(s in map.filter{it.str("node")==me}){
            val native=v.rows("displays").firstOrNull{it.str("id")==s.str("id")}?:continue
            val d=screenFor(s.str("id"))?:continue
            val manager=overlayManager(d)
            val x=s.num("x");val y=s.num("y");val w=s.num("w");val h=s.num("h")
            val thick=max(2,round(resources.displayMetrics.density*2).toInt())
            for(t in map.filter{it.str("node")!=me}){
                val peer=v.rows("devices").firstOrNull{it.str("id")==t.str("node")}?:continue
                if(!peer.bool("ready")||!peer.child("info").bool("control"))continue
                val a=t.num("x");val b=t.num("y");val c=t.num("w");val f=t.num("h")
                val top=max(b,y);val bottom=min(b+f,y+h);val left=max(a,x);val right=min(a+c,x+w)
                fun edge(px:Int,py:Int,ew:Int,eh:Int,dx:Int,dy:Int){
                    val p=winParams(ew,eh,WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE).apply{this.x=px;this.y=py}
                    val view=Edge(manager,p,native,dx,dy)
                    runCatching{manager.addView(view,p);strips.add(view)}.onFailure{warn("系统未允许边缘感应，请使用前台控制区")}
                }
                if(bottom>top&&(a+c==x||x+w==a))edge(if(a+c==x)0 else w-thick,top-y,thick,bottom-top,if(a+c==x)-1 else 1,0)
                if(right>left&&(b+f==y||y+h==b))edge(left-x,if(b+f==y)0 else h-thick,right-left,thick,0,if(b+f==y)-1 else 1)
            }
        }
    }
    @android.annotation.TargetApi(26)
    private inner class Edge(val manager:WindowManager,val p:WindowManager.LayoutParams,val native:J,val dx:Int,val dy:Int):View(this@InputService){
        init{
            isFocusable=true;isFocusableInTouchMode=true
            setBackgroundColor(Color.TRANSPARENT)
            importantForAccessibility=IMPORTANT_FOR_ACCESSIBILITY_NO
            setOnCapturedPointerListener{_,e->handleRelative(e)}
        }
        override fun onHoverEvent(e:MotionEvent):Boolean{
            if(e.buttonState==0&&(e.actionMasked==MotionEvent.ACTION_HOVER_ENTER||e.actionMasked==MotionEvent.ACTION_HOVER_MOVE)&&e.isFromSource(InputDevice.SOURCE_MOUSE)&&e.getToolType(0)==MotionEvent.TOOL_TYPE_MOUSE)
                return enter(e.rawX.toDouble(),e.rawY.toDouble(),e.deviceId)
            return false
        }
        fun enter(px:Double,py:Double,deviceId:Int = -1):Boolean{
            if(!active||captured!=null||SystemClock.uptimeMillis()<armAt)return false
            val x=native.num("x")+px.coerceIn(0.0,native.num("w")-1.0)
            val y=native.num("y")+py.coerceIn(0.0,native.num("h")-1.0)
            if(!Hub.mouse(0,x,y,dx*12.0,dy*12.0))return false
            captured=this;Hub.trackedMouse=deviceId
            p.flags=p.flags and WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE.inv()
            runCatching{manager.updateViewLayout(this,p);requestFocus();post{if(hasWindowFocus()&&captured===this)requestPointerCapture()}}
            main.postDelayed({
                if(captured===this&&!hasPointerCapture()){
                    Hub.action("release");releaseCapture()
                    warn("当前窗口不允许捕获鼠标。已回到平板，可使用应用内控制区。")
                }
            },650)
            return true
        }
        override fun onWindowFocusChanged(focus:Boolean){
            super.onWindowFocusChanged(focus)
            if(focus&&captured===this)runCatching{requestPointerCapture()}
        }
        override fun onPointerCaptureChange(hasCapture:Boolean){
            super.onPointerCaptureChange(hasCapture)
            if(!hasCapture&&captured===this){releaseCapture();Hub.action("release")}
        }
        fun standDown(){
            if(hasPointerCapture())releasePointerCapture()
            clearFocus();p.flags=p.flags or WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE
            runCatching{manager.updateViewLayout(this,p)}
        }
        override fun onTouchEvent(e:MotionEvent):Boolean{
            if(e.getToolType(0)!=MotionEvent.TOOL_TYPE_MOUSE)return false
            if(hasPointerCapture())return handleRelative(e)
            if(e.actionMasked==MotionEvent.ACTION_DOWN)return enter(e.rawX.toDouble(),e.rawY.toDouble(),e.deviceId)
            return false
        }
    }
    private var lastButtons=0
    internal fun handleRelative(e:MotionEvent):Boolean{
        if(!active)return false
        if(e.actionMasked==MotionEvent.ACTION_SCROLL){
            return Hub.mouse(2,dx=e.getAxisValue(MotionEvent.AXIS_HSCROLL).toDouble(),dy=e.getAxisValue(MotionEvent.AXIS_VSCROLL).toDouble())
        }
        var result=false
        val buttons=intArrayOf(MotionEvent.BUTTON_PRIMARY,MotionEvent.BUTTON_SECONDARY,MotionEvent.BUTTON_TERTIARY,MotionEvent.BUTTON_BACK,MotionEvent.BUTTON_FORWARD)
        for((i,mask)in buttons.withIndex()){
            if(((lastButtons xor e.buttonState) and mask)!=0){
                val down=e.buttonState and mask!=0
                val action=if(i>=3)mousePrefs.getInt("outSide${i+1}",0)else 0
                result=when{
                    action in 1..7->Hub.mouse(6,code=action,down=down)
                    else->Hub.mouse(1,code=i+1,down=down)
                }||result
            }
        }
        lastButtons=e.buttonState
        if(e.actionMasked==MotionEvent.ACTION_MOVE||e.actionMasked==MotionEvent.ACTION_HOVER_MOVE){
            Hub.trackedMouse=e.deviceId
            // Captured events contain deltas, so include historical samples
            // delivered together in the same Android frame.
            var dx=0.0;var dy=0.0
            for(i in 0 until e.historySize){
                dx+=(e.getHistoricalAxisValue(MotionEvent.AXIS_RELATIVE_X,i).takeIf{it!=0f}?:e.getHistoricalX(i)).toDouble()
                dy+=(e.getHistoricalAxisValue(MotionEvent.AXIS_RELATIVE_Y,i).takeIf{it!=0f}?:e.getHistoricalY(i)).toDouble()
            }
            dx+=(e.getAxisValue(MotionEvent.AXIS_RELATIVE_X).takeIf{it!=0f}?:e.x).toDouble()
            dy+=(e.getAxisValue(MotionEvent.AXIS_RELATIVE_Y).takeIf{it!=0f}?:e.y).toDouble()
            result=Hub.mouse(5,0.0,0.0,dx,dy)||result
        }
        return result||captured!=null
    }
    private fun releaseCapture(){
        val edge=captured;captured=null;Hub.trackedMouse=-1;edge?.standDown();armAt=SystemClock.uptimeMillis()+550;lastButtons=0
        Hub.activity?.releasePointer()
    }
    internal fun capture(enabled:Boolean){
        if(!enabled)releaseCapture()else if(captured==null)Hub.activity?.requestPointer()
    }
    override fun onKeyEvent(event:KeyEvent):Boolean {
        if(BuildConfig.TELEVISION||Hub.handle==0L||event.deviceId<0||event.device?.isVirtual!=false)return false
        if(event.keyCode==KeyEvent.KEYCODE_ESCAPE&&event.isCtrlPressed&&event.isAltPressed&&event.action==KeyEvent.ACTION_DOWN){
            Hub.action("pause","paused" to true);release();return true
        }
        if(!Hub.state.bool("can_capture")||!Hub.state.map().bool("keys"))return false
        if(event.action!=KeyEvent.ACTION_DOWN&&event.action!=KeyEvent.ACTION_UP)return false
        val hid=androidToHid[event.keyCode]?:return false
        val accepted=Hub.mouse(3,code=hid,down=event.action==KeyEvent.ACTION_DOWN)
        if(accepted)Hub.trackedKeyboards+=event.deviceId
        return accepted
    }
    private inner class Pointer:View(this@InputService){
        override fun onDraw(canvas:Canvas){PointerShape.draw(canvas)}
    }
    private var layer:CursorLayer?=null
    private var useLegacy=false
    private var legacyParams:WindowManager.LayoutParams?=null
    private val frame=Choreographer.FrameCallback{
        if(nextDraw){
            nextDraw=false
            val displayId=Displays.idOf(screen)
            if(displayId!=null){
                if(lockGeneration!=null){
                    if(!allowLock(lockGeneration,lockEpoch)){release();return@FrameCallback}
                }else if(pointerRoute.path(MouseBridge.connected,touch.inProgress)==PointerRoute.Path.NATIVE)
                    native?.submit(0,displayId,rx,ry)
                drawPointer(displayId)
            }
        }
    }
    private fun removeCursor(){
        if(nextDraw)Choreographer.getInstance().removeFrameCallback(frame)
        nextDraw=false
        if(Build.VERSION.SDK_INT>=34){layer?.close();layer=null}
        cursor?.let{p->runCatching{cursorWM?.removeViewImmediate(p)}}
        cursor=null;cursorWM=null;legacyParams=null
    }
    private val pointerRoute=PointerRoute()
    private fun resetPointer(){
        pointerRoute.reset()
        lockGeneration=null;lockEpoch=""
        if(::lockTouch.isInitialized)lockTouch.discard()
        if(::touch.isInitialized)touch.reset()
        native?.release()
    }
    private fun drawPointer(displayId:Int){
        if(Build.VERSION.SDK_INT>=34&&!useLegacy){
            try{
                val current=layer
                if(current==null){
                    val next=CursorLayer(this,displayId)
                    layer=next;next.show(rx,ry)
                }else current.move(rx,ry)
                return
            }catch(_:Exception){layer?.close();layer=null;useLegacy=true}
        }
        val manager=cursorWM?:screenFor(screen)?.let(::overlayManager)?:return
        val p=legacyParams?:winParams(42,46,WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE).also{legacyParams=it}
        p.x=rx.toInt()-2;p.y=ry.toInt()-2
        runCatching{
            val view=cursor
            if(view==null){val pointer=Pointer();manager.addView(pointer,p);cursor=pointer;cursorWM=manager}
            else manager.updateViewLayout(view,p)
        }
    }
    private var panel:J?=null
    internal fun move(e:J){
        val target=e.str("screen")
        val login=e.bool("login")
        if(login){
            if(!::lockTouch.isInitialized||Displays.idOf(target)!=Display.DEFAULT_DISPLAY||
                !allowLock(e.num("login_generation"),e.str("epoch"))){release();return}
        }else if(lockGeneration!=null||(!canReceive&&!e.bool("warp"))||Hub.state.bool("screen_off"))return
        if(target!=screen){resetPointer();removeCursor();screen=target;panel=null}
        if(login){lockGeneration=e.num("login_generation");lockEpoch=e.str("epoch")}
        val d=panel?:Hub.state.rows("displays").firstOrNull{it.str("id")==target}?.also{panel=it}?:return
        val x=(e.optDouble("x")-d.num("x")).toFloat().coerceIn(0f,(d.num("w")-1).toFloat())
        val y=(e.optDouble("y")-d.num("y")).toFloat().coerceIn(0f,(d.num("h")-1).toFloat())
        if(e.bool("warp")){resetPointer();releaseCapture();removeCursor();return}
        if(x==rx&&y==ry&&(nextDraw||layer!=null||cursor!=null))return
        rx=x;ry=y
        if(login)lockTouch.move(rx,ry) else if(::touch.isInitialized)touch.move(rx,ry)
        if(nextDraw)return
        nextDraw=true
        Choreographer.getInstance().postFrameCallback(frame)
    }
    private val mousePrefs by lazy {getSharedPreferences("mouse",Context.MODE_PRIVATE)}
    private fun wheelDelta(e:J,axis:String):Float{
        val v=e.optDouble(axis,0.0).toFloat()
        if(!v.isFinite()||v==0f)return 0f
        val factor=mousePrefs.getInt(axis,100).coerceIn(25,250)/100f
        val direction=if(mousePrefs.getBoolean(axis+"_reverse",false))-1 else 1
        return (v*factor*direction).coerceIn(-32f,32f)
    }
    internal fun applyInput(e:J){
        if(e.bool("login")){
            if(e.str("action")!="button"||e.num("code")!=1||panel==null||
                Displays.idOf(screen)!=Display.DEFAULT_DISPLAY||lockGeneration!=e.num("login_generation")||
                lockEpoch!=e.str("epoch")||!allowLock(lockGeneration,lockEpoch))return
            if(e.bool("down"))lockTouch.down(Display.DEFAULT_DISPLAY,rx,ry) else lockTouch.up(rx,ry)
            return
        }
        if(lockGeneration!=null||!canReceive||!Hub.state.bool("active")||!::touch.isInitialized||
            !power.isInteractive||lockedNow())return
        val code=e.num("code");val down=e.bool("down")
        val action=e.str("action")
        if(action=="mouse_action"){if(down)mouseAction(code);return}
        if(action=="key"){injectKey(code,down,e.bool("adapt")&&e.str("os")=="macOS");return}
        val display=Displays.idOf(screen)?:return
        when(action){
            "button"->{
                if(code !in 1..5)return
                when(pointerRoute.button(code,down,MouseBridge.connected,touch.inProgress)){
                    PointerRoute.Path.DISCARD->return
                    PointerRoute.Path.NATIVE->{
                        if(native?.submit(1,display,rx,ry,code,down)!=true)pointerRoute.lostNative()
                        return
                    }
                    PointerRoute.Path.TOUCH->Unit
                }
                when(code){
                    1->if(down)touch.down(display,rx,ry)else touch.up(rx,ry)
                    2->if(down)touch.down(display,rx,ry,true)
                    3->if(!down)performGlobalAction(GLOBAL_ACTION_HOME)
                    4->if(!down)performGlobalAction(GLOBAL_ACTION_BACK)
                    5->if(!down)performGlobalAction(GLOBAL_ACTION_RECENTS)
                }
            }
            "scroll"->{
                val s=panel?:return
                val dx=wheelDelta(e,"dx");val dy=wheelDelta(e,"dy")
                if(dx==0f&&dy==0f)return
                WheelProbe.record(dx,dy)
                // When a native mouse is connected, an unset default follows it:
                // a thumb wheel or tilt wheel then scrolls instead of being turned
                // into a simulated drag. An explicit user choice is kept as-is.
                val savedMode=mousePrefs.getString("horizontalMode",null)
                val mode=when{
                    dx==0f->"native"
                    savedMode!=null->savedMode
                    MouseBridge.connected->"native"
                    else->"swipe"
                }
                if(mode=="swipe"&&pointerRoute.buttons==0){
                    touch.scroll(display,rx,ry,s.num("w"),s.num("h"),dx,dy)
                    return
                }
                val h=if(mode=="vertical")0f else dx
                val v=if(mode=="vertical")(dy-dx).coerceIn(-32f,32f) else dy
                when(pointerRoute.path(MouseBridge.connected,touch.inProgress)){
                    PointerRoute.Path.DISCARD->return
                    PointerRoute.Path.NATIVE->{native?.submit(2,display,rx,ry,dx=h,dy=v);return}
                    PointerRoute.Path.TOUCH->Unit
                }
                touch.scroll(display,rx,ry,s.num("w"),s.num("h"),h,v)
            }
        }
    }
    private fun mouseAction(action:Int){
        WheelProbe.side(action)
        when(action){
            8,13->{performGlobalAction(GLOBAL_ACTION_RECENTS);return}
            10,14->{performGlobalAction(GLOBAL_ACTION_HOME);return}
            11->{performGlobalAction(GLOBAL_ACTION_BACK);return}
            12->{injectKey(226,true,false);injectKey(79,true,false);injectKey(79,false,false);injectKey(226,false,false);return}
        }
        val target=when(action){
            1->android.R.id.copy
            2->android.R.id.paste
            5->android.R.id.cut
            6->android.R.id.selectAll
            else->return
        }
        if(Build.VERSION.SDK_INT<33){warn("编辑快捷键需要 Android 13 或以上版本");return}
        val editor=inputMethod?.currentInputConnection
        if(editor==null){warn("请先点选可编辑文本框");return}
        // Ask the focused editor to perform the action. The app never reads
        // the selection or clipboard as part of a mouse shortcut.
        editor.performContextMenuAction(target)
    }
    private fun injectKey(hid:Int,down:Boolean,adapt:Boolean){
        val code=if(adapt&&(hid==227||hid==231))KeyEvent.KEYCODE_CTRL_LEFT else hidToAndroid[hid]?:return
        if(code==KeyEvent.KEYCODE_ESCAPE){if(down)performGlobalAction(GLOBAL_ACTION_BACK);return}
        val now=SystemClock.uptimeMillis()
        val start=if(down)pressed.getOrPut(code){now}else pressed.remove(code)?:return
        meta=pressed.keys.fold(0){m,k->m or when(k){
            KeyEvent.KEYCODE_SHIFT_LEFT,KeyEvent.KEYCODE_SHIFT_RIGHT->KeyEvent.META_SHIFT_ON
            KeyEvent.KEYCODE_CTRL_LEFT,KeyEvent.KEYCODE_CTRL_RIGHT->KeyEvent.META_CTRL_ON
            KeyEvent.KEYCODE_ALT_LEFT,KeyEvent.KEYCODE_ALT_RIGHT->KeyEvent.META_ALT_ON
            KeyEvent.KEYCODE_META_LEFT,KeyEvent.KEYCODE_META_RIGHT->KeyEvent.META_META_ON
            else->0}}
        val event=KeyEvent(start,now,if(down)KeyEvent.ACTION_DOWN else KeyEvent.ACTION_UP,code,if(down&&start!=now)1 else 0,meta,
            KeyCharacterMap.VIRTUAL_KEYBOARD,0,KeyEvent.FLAG_SOFT_KEYBOARD,InputDevice.SOURCE_KEYBOARD)
        if(!down && !sentKeys.remove(code))return
        val plain=down && !event.isCtrlPressed && !event.isAltPressed && !event.isMetaPressed
        val text=if(plain)KeyboardText.printable(event) else null
        val forward=code==KeyEvent.KEYCODE_FORWARD_DEL
        val editing=plain && (text!=null || forward || code==KeyEvent.KEYCODE_DEL)
        try{
            if(Build.VERSION.SDK_INT>=33){
                val ime=inputMethod
                val connection=ime?.currentInputConnection
                val info=ime?.currentInputEditorInfo
                if(connection!=null && info!=null){
                    if(editing && info.inputType!=android.text.InputType.TYPE_NULL &&
                        !KeyboardText.secret(info.inputType) && KeyboardText.commit(connection,text,forward))return
                    if(down)sentKeys.add(code)
                    connection.sendKeyEvent(event)
                    return
                }
            }
            if(editing && KeyboardText.editFocused(this,Displays.idOf(screen)?:return,text,forward))return
            if(down && !KeyEvent.isModifierKey(code))warn("请点选支持键盘输入的文本框")
        }catch(_:RuntimeException){
            if(down)warn("输入框已切换，请重新点选")
        }
    }
    internal fun release(){
        resetPointer();releaseCapture();removeCursor();panel=null
        if(Build.VERSION.SDK_INT>=33){
            val now=SystemClock.uptimeMillis()
            for((code,start)in pressed.toMap())if(code in sentKeys)runCatching{inputMethod?.currentInputConnection?.sendKeyEvent(KeyEvent(start,now,KeyEvent.ACTION_UP,code,0))}
        }
        pressed.clear();sentKeys.clear();meta=0
    }
    // The accessibility service can outlive an explicit exit from sharing.
    internal fun deskStopped(){
        active=false;canReceive=false
        native?.update(false,null,false)
        stopSharing()
    }
    private fun stopSharing(){
        release()
        for(view in strips)runCatching{view.manager.removeViewImmediate(view)}
        strips.clear();layoutToken=""
    }
    internal fun identify(){
        val v=Hub.state
        for((index,d)in v.map().rows("screens").withIndex()){
            if(d.str("node")!=v.str("id"))continue
            val display=screenFor(d.str("id"))?:continue;val manager=overlayManager(display)
            val t=TextView(this).apply{text=(index+1).toString();textSize=52f;setTextColor(Color.WHITE);setPadding(64,22,64,22);gravity=Gravity.CENTER
                background=GradientDrawable().apply{setColor(Color.argb(215,19,24,30));cornerRadius=30f}}
            val p=winParams(-2,-2,WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCHABLE).apply{gravity=Gravity.CENTER}
            runCatching{manager.addView(t,p);main.postDelayed({runCatching{manager.removeViewImmediate(t)}},2400)}
        }
    }
}
