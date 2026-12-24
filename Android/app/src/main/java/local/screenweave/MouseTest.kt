package local.screenweave

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.os.SystemClock
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.*
import androidx.compose.ui.unit.dp
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import kotlin.math.abs
import kotlin.math.roundToInt

/** Only active while the local test dialog is on screen. */
internal object WheelProbe{
    var report:((Int,Int)->Unit)?=null
    private var h=0;private var v=0
    var button:((String)->Unit)?=null
    fun side(code:Int){button?.invoke(when(code){1->"复制";2->"粘贴";5->"剪切";6->"全选";8,13->"最近使用";10,14->"主页";11->"返回";12->"前进";else->"侧键"})}
    fun clear(){report=null;button=null;h=0;v=0}
    fun record(dx:Float,dy:Float){
        val update=report?:return
        if(dx!=0f)h++
        if(dy!=0f)v++
        update(h,v)
    }
}

/** A local target for checking how Android actually delivers the gesture.
 * Only events inside this View are counted. Nothing is stored on disk. */
private class MouseTestView(c:Context,private val report:(String)->Unit):View(c){
    private var taps=0;private var holds=0;private var drags=0;private var cancelled=0
    private var vertical=0f;private var horizontal=0f
    private var source="等待输入";private var action="在这里单击或按住鼠标"
    private var x0=0f;private var y0=0f;private var x=-1f;private var y=-1f
    private var heading=""; private var counts="";private var delta=""
    private var pressedAt=0L;private var dragging=false
    private val d=resources.displayMetrics.density
    private val slop=ViewConfiguration.get(c).scaledTouchSlop
    private val ink=Paint(Paint.ANTI_ALIAS_FLAG).apply{textAlign=Paint.Align.CENTER}
    private fun update(){
        heading=source+" · "+action
        counts="单击 $taps    长按 $holds    拖动 $drags    取消 $cancelled"
        delta="垂直 "+(vertical*100).roundToInt()/100f+"    水平 "+(horizontal*100).roundToInt()/100f
        report("$heading，$counts，$delta");invalidate()
    }
    init{
        setOnClickListener{taps++;action="单击";update()}
        setOnLongClickListener{
            holds++;action="长按已识别 "+(SystemClock.uptimeMillis()-pressedAt)+" ms";update();true
        }
        setOnContextClickListener{action="右键";update();true}
        update()
    }
    override fun onTouchEvent(e:MotionEvent):Boolean{
        x=e.x;y=e.y
        source=if(e.getToolType(0)==MotionEvent.TOOL_TYPE_MOUSE)"鼠标" else "触控"
        when(e.actionMasked){
            MotionEvent.ACTION_DOWN->{x0=x;y0=y;pressedAt=SystemClock.uptimeMillis();dragging=false;action="已按下";update()}
            MotionEvent.ACTION_MOVE->{
                if(!dragging&&maxOf(abs(x-x0),abs(y-y0))>slop){
                    dragging=true;drags++;cancelLongPress();action="正在拖动";update()
                }
                invalidate()
            }
            MotionEvent.ACTION_CANCEL->{cancelled++;action="手势已取消";update()}
            MotionEvent.ACTION_UP->{
                if(dragging){
                    action="拖动已结束";isPressed=false;update()
                    return true
                }
                if(action=="已按下"){action="已松开";update()}
            }
        }
        return super.onTouchEvent(e)
    }
    override fun onGenericMotionEvent(e:MotionEvent):Boolean{
        if(e.actionMasked==MotionEvent.ACTION_SCROLL){
            source="鼠标";action="滚动"
            horizontal+=e.getAxisValue(MotionEvent.AXIS_HSCROLL);vertical+=e.getAxisValue(MotionEvent.AXIS_VSCROLL)
            update();return true
        }
        return super.onGenericMotionEvent(e)
    }
    override fun onDraw(canvas:Canvas){
        ink.color=0xffecf4ff.toInt()
        canvas.drawRoundRect(0f,0f,width.toFloat(),height.toFloat(),18*d,18*d,ink)
        if(x>=0){ink.color=0x990067e0.toInt();canvas.drawCircle(x,y,9*d,ink)}
    }
}
@Composable internal fun MouseTest(close:()->Unit){
    var result by remember{mutableStateOf("")}
    var lastButton by remember{mutableStateOf("等待侧键")}
    var received by remember{mutableStateOf("接收信号    水平 0    垂直 0")}
    DisposableEffect(Unit){
        WheelProbe.clear()
        WheelProbe.report={h,v->received="接收信号    水平 $h    垂直 $v"}
        WheelProbe.button={lastButton=it}
        onDispose{WheelProbe.clear()}
    }
    Dialog(onDismissRequest=close,properties=DialogProperties(usePlatformDefaultWidth=false)){
        Surface(Modifier.fillMaxWidth(.87f).widthIn(max=780.dp).fillMaxHeight(.8f),shape=RoundedCornerShape(24.dp)){
            Column(Modifier.padding(22.dp)){
                Row(verticalAlignment=Alignment.CenterVertically){
                    Text("测试鼠标",Modifier.weight(1f),fontSize=21.sp)
                    TextButton(onClick=close){Text("完成")}
                }
                Text("$received    ·    $lastButton",fontSize=15.sp)
                Hint("下方显示应用收到的动作。横向滑动和触控模式的滚轮显示为拖动。")
                Spacer(Modifier.height(16.dp))
                Box(Modifier.fillMaxWidth().weight(1f),contentAlignment=Alignment.Center){
                    AndroidView(factory={MouseTestView(it){s->result=s}},modifier=Modifier.fillMaxSize())
                    Text(result.replace("，","\n"),color=Color(0xff174782),fontSize=16.sp,lineHeight=30.sp,
                        modifier=Modifier.padding(18.dp),textAlign=TextAlign.Center)
                }
            }
        }
    }
}
