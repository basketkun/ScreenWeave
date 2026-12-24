package local.screenweave

import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.graphics.*
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.PowerManager
import android.view.*
import android.widget.LinearLayout
import android.widget.TextView
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.Alignment
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color as Tint
import androidx.compose.ui.semantics.*
import androidx.compose.ui.unit.sp
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import kotlin.math.*

/** A real local session control. No invisible overlay, timer, display wake
 * or touch interception when hidden. Kept separate from the remote cursor. */
internal class DeskBubble(private val service:InputService){
    companion object{
        var visible by mutableStateOf(false)
            private set
        fun enabled(c:Context)=c.getSharedPreferences("continuity",Context.MODE_PRIVATE)
            .getBoolean("bubble",Build.MANUFACTURER.equals("samsung",true))
        fun set(c:Context,value:Boolean){
            c.getSharedPreferences("continuity",Context.MODE_PRIVATE).edit().putBoolean("bubble",value).apply()
            visible=value
            InputService.instance?.bubbleChanged()
            Hub.active?.updateNotification()
        }
    }
    private val prefs=service.getSharedPreferences("continuity",Context.MODE_PRIVATE)
    private val wm=service.getSystemService(WindowManager::class.java)
    private val power=service.getSystemService(PowerManager::class.java)
    private val keyguard=service.getSystemService(KeyguardManager::class.java)
    private val scale=service.resources.displayMetrics.density
    private fun dp(n:Int)=max(1,(scale*n).roundToInt())
    private var atRight=prefs.getBoolean("bubbleRight",true)
    private var fraction=prefs.getFloat("bubbleY",.68f).coerceIn(.05f,.95f)
    private var width=0;private var height=0
    private var small=true
    private var attached=false
    private var color=0
    private var label=""
    private var menu:LinearLayout?=null
    private val fold=Runnable{if(attached&&menu==null)resize(true)}
    private fun params(w:Int,h:Int)=WindowManager.LayoutParams(w,h,
        WindowManager.LayoutParams.TYPE_ACCESSIBILITY_OVERLAY,
        WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE or WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL or
            WindowManager.LayoutParams.FLAG_LAYOUT_IN_SCREEN,PixelFormat.TRANSLUCENT).apply{
        gravity=Gravity.LEFT or Gravity.TOP
        if(Build.VERSION.SDK_INT>=30)setFitInsetsTypes(0)
        title="屏间 · 连接控制"
    }
    private val spot=params(dp(9),dp(36))
    private val button=object:View(service){
        val ink=Paint(Paint.ANTI_ALIAS_FLAG)
        val outline=Paint(Paint.ANTI_ALIAS_FLAG).apply{color=Color.WHITE;style=Paint.Style.STROKE;strokeWidth=scale*1.4f;strokeJoin=Paint.Join.ROUND}
        var anchorX=0f;var anchorY=0f;var originX=0;var originY=0;var dragged=false
        val slop=ViewConfiguration.get(context).scaledTouchSlop
        init{isClickable=true;importantForAccessibility=IMPORTANT_FOR_ACCESSIBILITY_YES}
        override fun onDraw(c:Canvas){
            val w=width.toFloat();val h=height.toFloat()
            ink.color=this@DeskBubble.color
            val bg=ink.color
            outline.color=if(lightFill(bg))Color.BLACK else Color.WHITE
            outline.alpha=Color.alpha(bg)
            if(small){
                val gap=scale*2
                c.drawRoundRect(if(atRight)gap else 0f,0f,if(atRight)w else w-gap,h,4*scale,4*scale,ink)
            }else{
                c.drawCircle(w/2,h/2,w*.47f,ink)
                c.drawRoundRect(w*.23f,h*.30f,w*.64f,h*.57f,2*scale,2*scale,outline)
                c.drawRoundRect(w*.39f,h*.45f,w*.77f,h*.71f,2*scale,2*scale,ink)
                c.drawRoundRect(w*.39f,h*.45f,w*.77f,h*.71f,2*scale,2*scale,outline)
            }
        }
        override fun performClick():Boolean{super.performClick();if(menu==null)openMenu()else hideMenu();return true}
        override fun onTouchEvent(e:MotionEvent):Boolean{
            when(e.actionMasked){
                MotionEvent.ACTION_DOWN->{
                    Hub.main.removeCallbacks(fold)
                    anchorX=e.rawX;anchorY=e.rawY;originX=spot.x;originY=spot.y;dragged=false
                }
                MotionEvent.ACTION_MOVE->{
                    val dx=e.rawX-anchorX;val dy=e.rawY-anchorY
                    if(!dragged&&abs(dx)+abs(dy)>slop){hideMenu();dragged=true;resize(false)}
                    if(dragged){
                        spot.x=(originX+dx).roundToInt().coerceIn(0,max(0,this@DeskBubble.width-spot.width))
                        spot.y=(originY+dy).roundToInt().coerceIn(dp(32),max(dp(32),this@DeskBubble.height-spot.height-dp(58)))
                        place()
                    }
                }
                MotionEvent.ACTION_UP,MotionEvent.ACTION_CANCEL->{
                    if(dragged){
                        atRight=spot.x+spot.width/2>this@DeskBubble.width/2
                        fraction=(spot.y+spot.height*.5f)/max(1,this@DeskBubble.height)
                        prefs.edit().putFloat("bubbleY",fraction).putBoolean("bubbleRight",atRight).apply()
                        resize(false);later()
                    }else if(e.actionMasked==MotionEvent.ACTION_UP)performClick()else later()
                }
            }
            return true
        }
    }
    init{visible=enabled(service)}
    private fun place(){if(attached)runCatching{wm.updateViewLayout(button,spot)}}
    private fun later(){Hub.main.removeCallbacks(fold);Hub.main.postDelayed(fold,2600)}
    private fun resize(compact:Boolean){
        small=compact
        spot.width=dp(if(compact)9 else 38);spot.height=dp(if(compact)36 else 38)
        spot.x=if(atRight)max(0,width-spot.width)else 0
        spot.y=(height*fraction-spot.height*.5f).roundToInt().coerceIn(dp(32),max(dp(32),height-spot.height-dp(62)))
        button.invalidate();place()
    }
    private fun hideMenu(){
        menu?.let{runCatching{wm.removeViewImmediate(it)}};menu=null
        if(attached)later()
    }
    private fun openMenu(){
        if(!attached||keyguard.isKeyguardLocked)return
        resize(false)
        Hub.main.removeCallbacks(fold)
        val sheet=LinearLayout(service).apply{
            orientation=LinearLayout.VERTICAL
            background=GradientDrawable().apply{setColor(Color.argb(246,36,40,49));cornerRadius=dp(16).toFloat()}
            setPadding(dp(4),dp(6),dp(4),dp(6))
        }
        fun add(label:String,action:()->Unit){
            val row=TextView(service).apply{
                text=label;textSize=14f;gravity=Gravity.CENTER;setTextColor(Color.WHITE)
                setOnClickListener{hideMenu();action()}
            }
            sheet.addView(row,LinearLayout.LayoutParams(-1,dp(42)))
        }
        add(if(Hub.state.bool("active"))"暂停共享" else "恢复共享"){Hub.toggle()}
        add("打开屏间"){runCatching{service.startActivity(Intent(service,MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))}}
        add("收起到边缘"){resize(true)}
        add("完全隐藏"){set(service,false);Hub.note("已隐藏，可在通知栏恢复")}
        val p=params(dp(147),dp(180)).apply{
            x=if(atRight)max(0,this@DeskBubble.width-dp(193))else dp(46)
            y=(spot.y-dp(70)).coerceIn(dp(28),max(dp(28),this@DeskBubble.height-height-dp(55)))
            flags=flags or WindowManager.LayoutParams.FLAG_WATCH_OUTSIDE_TOUCH
        }
        sheet.setOnTouchListener{_,e->if(e.actionMasked==MotionEvent.ACTION_OUTSIDE){hideMenu();true}else false}
        runCatching{wm.addView(sheet,p);menu=sheet}.onFailure{later()}
    }
    fun update(v:J){
        visible=enabled(service)
        val ok=visible&&Hub.running&&!Hub.inApp&&!v.bool("screen_off")&&power.isInteractive&&!keyguard.isKeyguardLocked&&v.rows("devices").isNotEmpty()
        if(!ok){remove();return}
        val full=v.rows("displays").firstOrNull{it.str("id")=="builtin"}?:return
        val w=full.num("w");val h=full.num("h");if(w<1||h<1)return
        val c=bubbleInk(prefs.getInt("bubbleTint",0),prefs.getInt("bubbleOpacity",82),v)
        if(label!=v.str("status")){
            label=v.str("status")
            button.contentDescription="屏间 · $label，点按管理共享，拖动调整位置"
        }
        if(c!=color){color=c;button.invalidate()}
        if(attached&&w==width&&h==height)return
        width=w;height=h
        hideMenu();resize(attached)
        if(!attached){
            runCatching{wm.addView(button,spot);attached=true;later()}.onFailure{Hub.note("无法显示悬浮球，可在通知中管理共享")}
        }
    }
    fun remove(){
        hideMenu();Hub.main.removeCallbacks(fold)
        if(attached)runCatching{wm.removeViewImmediate(button)}
        attached=false
    }
}

private fun lightFill(c:Int)=Color.red(c)*299+Color.green(c)*587+Color.blue(c)*114>157000
private val bubbleColors=listOf(
    "随状态" to 0,"海蓝" to 0xff007AFF.toInt(),"薄荷" to 0xff00AE90.toInt(),
    "紫藤" to 0xff8A65ED.toInt(),"珊瑚" to 0xffF85978.toInt(),"琥珀" to 0xffF89624.toInt(),
    "石墨" to 0xff343841.toInt(),"月白" to 0xffF8FAFF.toInt()
)
internal fun bubbleInk(tint:Int,opacity:Int,v:J):Int{
    val base=if(tint!=0)tint else when{
        v.bool("active")&&v.rows("devices").any{it.bool("ready")}->0x0B9377
        !v.bool("leader_alive")->0xDA820F
        else->0x555C6D
    }
    return (base and 0xFFFFFF) or (((opacity.coerceIn(15,100)*255+50)/100) shl 24)
}
@Composable internal fun BubbleOption(a:MainActivity){
    val prefs=remember{a.getSharedPreferences("continuity",Context.MODE_PRIVATE)}
    var tint by remember{mutableIntStateOf(prefs.getInt("bubbleTint",0))}
    var opacity by remember{mutableIntStateOf(prefs.getInt("bubbleOpacity",82).coerceIn(15,100))}
    var detail by remember{mutableStateOf(false)}
    var custom by remember{mutableStateOf(false)}
    var hex by remember{mutableStateOf("")}
    fun save(){
        prefs.edit().putInt("bubbleTint",tint).putInt("bubbleOpacity",opacity).apply()
        InputService.instance?.bubbleChanged()
    }
    val on=if(Hub.access)DeskBubble.visible else DeskBubble.enabled(a)
    Line("悬浮球",if(!Hub.access)"请先开启屏间无障碍服务" else "在后台显示。拖动换位置，闲置自动贴边。点开可完全隐藏，在通知中恢复。"){
        Switch(on,{DeskBubble.set(a,it)},enabled=Hub.access)
    }
    if(on){
        val fill=bubbleInk(tint,opacity,Hub.state)
        val colorName=bubbleColors.find{it.second==tint}?.first?:"#%06X".format(tint and 0xffffff)
        Rule()
        Line("悬浮球外观","$colorName · 不透明度 $opacity%"){
            Box(Modifier.size(32.dp).background(Tint(fill),CircleShape).border(1.dp,MaterialTheme.colorScheme.outlineVariant,CircleShape))
            Spacer(Modifier.width(9.dp))
            Box(Modifier.size(6.dp,30.dp).background(Tint(fill),RoundedCornerShape(4.dp)))
            TextButton(onClick={detail=!detail}){Text(if(detail)"收起" else "调色")}
        }
        if(detail){
            Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),verticalAlignment=Alignment.CenterVertically){
                bubbleColors.forEach{(name,c)->
                    Column(Modifier.width(54.dp).clip(RoundedCornerShape(10.dp))
                        .selectable(tint==c,role=Role.RadioButton){tint=c;save()}.padding(vertical=5.dp),
                        horizontalAlignment=Alignment.CenterHorizontally){
                        val frame=if(tint==c)MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.outlineVariant
                        Box(Modifier.size(36.dp).border(if(tint==c)2.dp else 1.dp,frame,CircleShape)
                            .padding(4.dp).background(Tint(bubbleInk(c,100,Hub.state)),CircleShape))
                        Text(name,fontSize=12.sp)
                    }
                }
                TextButton(onClick={hex="%06X".format(fill and 0xffffff);custom=true}){Text("自定义")}
            }
            Row(Modifier.fillMaxWidth(),verticalAlignment=Alignment.CenterVertically){
                Text("不透明度",fontSize=14.sp)
                Slider(opacity.toFloat(),{opacity=it.roundToInt()},Modifier.weight(1f).padding(horizontal=12.dp),
                    valueRange=15f..100f,onValueChangeFinished={save()})
                Text("$opacity%",fontSize=14.sp)
            }
            Row(verticalAlignment=Alignment.CenterVertically){
                Box(Modifier.weight(1f)){Hint("颜色同时应用到悬浮球和贴边条。完全隐藏后，部分系统可能暂停后台连接。")}
                TextButton(onClick={tint=0;opacity=82;save()}){Text("恢复默认")}
            }
        }
    }
    if(custom){
        val valid=hex.length==6&&hex.toIntOrNull(16)!=null
        AlertDialog(onDismissRequest={custom=false},title={Text("自定义颜色")},text={
            OutlinedTextField(value=hex,onValueChange={s->hex=s.removePrefix("#").uppercase().filter{it in "0123456789ABCDEF"}.take(6)},
                singleLine=true,label={Text("六位颜色值")},prefix={Text("#")},trailingIcon={
                    if(valid)Box(Modifier.size(26.dp).background(Tint(hex.toInt(16) or Color.BLACK),CircleShape))
                })
        },confirmButton={TextButton(enabled=valid,onClick={tint=hex.toInt(16) or Color.BLACK;save();custom=false}){Text("应用")}},
          dismissButton={TextButton(onClick={custom=false}){Text("取消")}})
    }
}
