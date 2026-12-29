package local.screenweave

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.graphics.Path
import android.os.Build
import android.os.Handler
import android.os.SystemClock
import android.view.Display
import android.view.ViewConfiguration
import java.util.ArrayDeque
import kotlin.math.*

internal object WheelGeometry {
    /** Two parallel fingers keep this spacing for the whole scroll burst. */
    fun gap(density:Float,height:Float)=min(96f*density,height*.15f).coerceAtLeast(1f)
    /** The first finger travels inside a reduced height so the second finger
     * never gets clamped against the bottom edge and changes the spacing. */
    fun anchor(y:Float,height:Float,gap:Float)=y.coerceIn(1f,max(1f,height-gap))
}

/**
 * One real, continuing contact per button press. The first stroke goes out on
 * DOWN. A stationary finger needs no timer, MOVE only updates the next endpoint.
 * UP is serialized behind the in-flight segment, including during a double tap.
 */
internal class TouchStream(
    private val service:AccessibilityService, private val handler:Handler,
    private val warning:(String)->Unit, private val allowed:()->Boolean = {true}
){
    private class Contact(val display:Int, val x:Float, val y:Float, val wheel:Boolean=false, val x2:Float=x, val y2:Float=y, val gap:Float=0f){
        var targetX=x; var targetY=y
        var endX=x; var endY=y
        var end2X=x2; var end2Y=y2
        var stroke:GestureDescription.StrokeDescription?=null
        var stroke2:GestureDescription.StrokeDescription?=null
        val started=SystemClock.uptimeMillis()
        var up=false
        var finish=false
        var longPress=false
    }
    private val queued=ArrayDeque<Contact>()
    private var current:Contact?=null
    private var finger:Contact?=null
    private var busy=false
    internal val inProgress get()=busy||finger!=null||current!=null||wheel!=null||queued.isNotEmpty()
    private var wheel:Contact?=null
    private var scrollX=0f;private var scrollY=0f
    private var width=0f;private var height=0f
    private var lastScroll=0L
    private val density=service.resources.displayMetrics.density
    private val slop=ViewConfiguration.get(service).scaledTouchSlop.toFloat()
    private val closeWheel=Runnable{wheel?.up=true;pump()}
    private fun clearWheel(){
        handler.removeCallbacks(closeWheel)
        scrollX=0f;scrollY=0f
        wheel?.let{it.up=true}
        wheel=null
    }
    fun down(display:Int,x:Float,y:Float,secondary:Boolean=false){
        if(finger!=null||queued.size>=8)return
        clearWheel()
        val c=Contact(display,x,y)
        finger=c;queued.addLast(c)
        pump()
        if(secondary) {
            // The accessibility fallback represents a right click by a long press.
            if(Build.VERSION.SDK_INT<26){
                c.longPress=true
                up(x,y)
            }else handler.postDelayed({
                if(finger===c)up(x,y)
            },ViewConfiguration.getLongPressTimeout()+85L)
        }
    }
    fun move(x:Float,y:Float){
        val c=finger?:return
        c.targetX=x;c.targetY=y
        pump()
    }
    fun up(x:Float,y:Float){
        val c=finger?:return
        finger=null
        c.targetX=x;c.targetY=y;c.up=true
        pump()
    }
    fun scroll(display:Int,x:Float,y:Float,w:Int,h:Int,horizontal:Float,vertical:Float){
        if(finger!=null||w<8||h<8||!horizontal.isFinite()||!vertical.isFinite())return
        val now=SystemClock.uptimeMillis()
        if(now-lastScroll>120 || wheel?.display?.let{it!=display}==true)clearWheel()
        lastScroll=now
        width=w-1f;height=h-1f
        // Positive horizontal wheel = reveal the content to the right.
        fun add(old:Float,d:Float,limit:Float):Float{
            val next=if(old*d<0f)d else old+d
            return next.coerceIn(-limit,limit)
        }
        scrollX=add(scrollX,-horizontal*58f*density,min(width*.65f,440*density))
        scrollY=add(scrollY,vertical*66f*density,min(height*.65f,480*density))
        if(wheel==null || wheel?.up==true){
            // Tiny fractions from a free-spinning wheel must never turn into taps.
            if(max(abs(scrollX),abs(scrollY))<slop+2f)return
            if(queued.size>=8)return
            val cx=x.coerceIn(1f,width);val cy=y.coerceIn(1f,height)
            // Two parallel fingers scroll like a trackpad. A single dragged
            // finger is treated as text selection over selectable content.
            val gap=WheelGeometry.gap(density,height)
            val anchorY=WheelGeometry.anchor(y,height,gap)
            val c=Contact(display,cx,anchorY,true,cx,anchorY+gap,gap)
            wheel=c;queued.addLast(c)
        }
        handler.removeCallbacks(closeWheel)
        handler.postDelayed(closeWheel,56)
        pump()
    }
    fun discard(){
        clearWheel()
        finger=null;queued.clear();current=null;busy=false
    }
    fun reset(){
        if(Build.VERSION.SDK_INT<26){discard();return}
        clearWheel()
        finger=null;queued.clear()
        current?.let{it.targetX=it.endX;it.targetY=it.endY;it.up=true}
        pump()
    }
    private fun finish(c:Contact){
        if(c!==current)return
        if(c===finger)finger=null
        if(c===wheel)clearWheel()
        current=null;busy=false
    }
    private fun pump(){
        if(busy)return
        val c=current?:queued.pollFirst()?.also{current=it}?:return
        if(!allowed()){discard();return}
        val previous=c.stroke
        var x=c.targetX;var y=c.targetY
        var end=c.up
        if(c.wheel){
            val limit=height-c.gap
            x=c.endX;y=c.endY
            if(c===wheel){
                val dist=max(abs(scrollX),abs(scrollY))
                if(dist>=0.5f){
                    val length=if(Build.VERSION.SDK_INT<26)dist else min(dist,max(30f*density,min(110f*density,dist*.62f)))
                    val scale=length/dist
                    x=(x+scrollX*scale).coerceIn(1f,width)
                    y=WheelGeometry.anchor(y+scrollY*scale,height,c.gap)
                    scrollX*=1f-scale;scrollY*=1f-scale
                    if(x==1f || x==width)scrollX=0f
                    if(y==1f || y==limit)scrollY=0f
                    end=false
                }
            }
            // Start a wheel gesture only if it has sufficient travel to scroll.
            if(previous==null && max(abs(x-c.x),abs(y-c.y))<=slop){
                finish(c);pump();return
            }
        } else if(Build.VERSION.SDK_INT<26){
            // Android 7 has no continuing strokes. A completed button gesture
            // is sent once on release. Losing the session discards it instead.
            if(!c.up)return
        } else if(previous==null){
            // Even a rapid queued down/up must land at the original down point.
            x=c.x;y=c.y;end=false
        }
        val moving=abs(x-c.endX)>=.5f||abs(y-c.endY)>=.5f
        if(!moving&&previous!=null&&!end)return
        if(!moving){x=c.endX;y=c.endY}
        if(c.display!=Display.DEFAULT_DISPLAY&&Build.VERSION.SDK_INT<30){
            warning("当前系统无法在外接屏上操作");finish(c);pump();return
        }
        val path=Path().apply{moveTo(c.endX,c.endY);if(moving)lineTo(x,y)}
        val two=c.wheel&&Build.VERSION.SDK_INT>=26
        // Both fingers share the same X and stay a fixed vertical distance
        // apart so apps never extrapolate a pinch from the scroll gesture.
        val x2=x
        val y2=if(two)WheelGeometry.anchor(y,height,c.gap)+c.gap else c.end2Y
        val path2=if(two)Path().apply{moveTo(c.end2X,c.end2Y);if(moving)lineTo(x2,y2)}else null
        val ms=when{c.wheel&&moving->23L;c.wheel->12L;moving->8L;else->1L}
        val ok=runCatching{
            val stroke=if(Build.VERSION.SDK_INT>=26){
                previous?.continueStroke(path,0,ms,!end)
                    ?:GestureDescription.StrokeDescription(path,0,ms,!end)
            }else{
                end=true
                val duration=when{
                    c.wheel->85L
                    c.longPress->ViewConfiguration.getLongPressTimeout()+85L
                    else->(SystemClock.uptimeMillis()-c.started).coerceIn(40,900)
                }
                GestureDescription.StrokeDescription(path,0,duration)
            }
            val stroke2=if(two&&path2!=null){
                c.stroke2?.continueStroke(path2,0,ms,!end)
                    ?:GestureDescription.StrokeDescription(path2,0,ms,!end)
            }else null
            val builder=GestureDescription.Builder().addStroke(stroke)
            if(stroke2!=null)builder.addStroke(stroke2)
            if(Build.VERSION.SDK_INT>=30)builder.setDisplayId(c.display)
            c.stroke=stroke;c.stroke2=stroke2;c.endX=x;c.endY=y;c.end2X=x2;c.end2Y=y2;c.finish=end
            busy=true
            service.dispatchGesture(builder.build(),object:AccessibilityService.GestureResultCallback(){
                override fun onCompleted(g:GestureDescription){
                    if(c!==current || c.stroke!==stroke)return
                    busy=false
                    if(c.finish)finish(c)
                    pump()
                }
                override fun onCancelled(g:GestureDescription){
                    if(c!==current || c.stroke!==stroke)return
                    finish(c);pump()
                }
            },handler)
        }.getOrDefault(false)
        if(!ok){finish(c);warning("系统未接受本次触控，请检查无障碍服务");pump()}
    }
}
