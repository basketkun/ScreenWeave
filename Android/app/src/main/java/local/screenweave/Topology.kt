package local.screenweave

import android.content.Context
import android.graphics.Point
import android.graphics.RectF
import android.hardware.display.DisplayManager
import android.os.Build
import android.view.Display
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * The native topology uses dp and the input service uses per-display pixels.
 * Preserve the connected edge and its fractional alignment for mixed densities.
 * A saved user layout still takes precedence in the shared core.
 */
internal object Topology {
    fun supported()=Build.VERSION.SDK_INT>=36 && Build.VERSION.SDK_INT_FULL>=Build.VERSION_CODES_FULL.BAKLAVA_1
    fun bounds(manager:DisplayManager):Map<Int,RectF>{
        if(!supported())return emptyMap()
        return runCatching{Api.bounds(manager)}.getOrDefault(emptyMap())
    }
    fun listen(c:Context,manager:DisplayManager,changed:()->Unit):()->Unit{
        if(supported())runCatching{Api.listen(c,manager,changed)}.getOrNull()?.let{return it}
        return {}
    }

    private object Api {
        @android.annotation.SuppressLint("NewApi")
        fun bounds(manager:DisplayManager):Map<Int,RectF>{
            val data=manager.displayTopology?.absoluteBounds?:return emptyMap()
            return (0 until data.size()).associate{data.keyAt(it) to RectF(data.valueAt(it))}
        }
        @android.annotation.SuppressLint("NewApi")
        fun listen(c:Context,manager:DisplayManager,changed:()->Unit):()->Unit{
            val listener=java.util.function.Consumer<android.hardware.display.DisplayTopology>{changed()}
            manager.registerTopologyListener(c.mainExecutor,listener)
            return {manager.unregisterTopologyListener(listener)}
        }
    }

    fun origins(bounds:Map<Int,RectF>,pixels:Map<Int,Point>):Map<Int,Point>{
        val primary=Display.DEFAULT_DISPLAY
        if(primary !in pixels)return emptyMap()
        val placed=linkedMapOf(primary to Point(0,0))
        val queue=java.util.ArrayDeque<Int>().apply{add(primary)}
        while(queue.isNotEmpty()){
            val id=queue.removeFirst()
            val a=bounds[id]?:continue
            val pos=placed.getValue(id)
            val size=pixels.getValue(id)
            if(a.width()<=0||a.height()<=0)continue
            for((other,b)in bounds){
                if(other in placed)continue
                val native=pixels[other]?:continue
                val verticalOverlap=minOf(a.bottom,b.bottom)>maxOf(a.top,b.top)
                val horizontalOverlap=minOf(a.right,b.right)>maxOf(a.left,b.left)
                fun along(delta:Float,da:Float,db:Float,source:Int,target:Int):Int {
                    val scale=if(delta>=0)source/da else target/db
                    return (delta*scale).roundToInt().coerceIn(1-target,source-1)
                }
                if(b.width()<=0||b.height()<=0)continue
                val y=pos.y+along(b.top-a.top,a.height(),b.height(),size.y,native.y)
                val x=pos.x+along(b.left-a.left,a.width(),b.width(),size.x,native.x)
                val point=when{
                    verticalOverlap&&abs(b.left-a.right)<1.1f->Point(pos.x+size.x,y)
                    verticalOverlap&&abs(a.left-b.right)<1.1f->Point(pos.x-native.x,y)
                    horizontalOverlap&&abs(b.top-a.bottom)<1.1f->Point(x,pos.y+size.y)
                    horizontalOverlap&&abs(a.top-b.bottom)<1.1f->Point(x,pos.y-native.y)
                    else->continue
                }
                placed[other]=point;queue.add(other)
            }
        }
        for(id in pixels.keys){
            if(id in placed)continue
            val x=placed.maxOf{it.value.x+pixels.getValue(it.key).x}
            placed[id]=Point(x,0)
        }
        return placed
    }
}
