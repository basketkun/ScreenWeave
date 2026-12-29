package local.screenweave

import android.content.Context
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp

@Composable internal fun MouseControls(a:MainActivity){
    val prefs=remember{a.getSharedPreferences("mouse",Context.MODE_PRIVATE)}
    var detail by remember{mutableStateOf(false)}
    var ask by remember{mutableStateOf(false)}
    var test by remember{mutableStateOf(false)}
    if(test)MouseTest{test=false}
    Heading("平板上的鼠标")
    Panel{
        Line("原生鼠标",if(Hub.access)MouseBridge.status else "请先在设备与权限中开启屏间无障碍服务"){
            if(Hub.access&&MouseBridge.enabled&&!MouseBridge.connected){
                if(MouseBridge.needsManager){
                    TextButton(onClick={
                        val intent=a.packageManager.getLaunchIntentForPackage("moe.shizuku.privileged.api")
                        if(intent==null||runCatching{a.startActivity(intent)}.isFailure)
                            Hub.note("未能打开 Shizuku，仍可用触控模式")
                    }){Text("打开 Shizuku")}
                }else TextButton(onClick={InputService.instance?.reconnectNative()}){Text("重连")}
            }
            Switch(MouseBridge.enabled,{if(it)ask=true else InputService.instance?.nativeMode(false)},enabled=Hub.access)
        }
        Rule()
        Line("双滚轮","支持精细滚动、无极滚轮和水平拇指轮"){
            TextButton(onClick={test=true}){Text("测试鼠标")}
            TextButton(onClick={detail=!detail}){Text(if(detail)"收起" else "调整")}
        }
        if(detail){
            for((axis,title) in listOf("dy" to "垂直滚轮","dx" to "水平滚轮")){
                var scale by remember(axis){mutableIntStateOf(prefs.getInt(axis,100))}
                var reverse by remember(axis){mutableStateOf(prefs.getBoolean(axis+"_reverse",false))}
                Rule()
                Line(title){
                    Choose(scale.toString()+"%",listOf(25,50,75,100,125,150,200,250).map{it.toString()+"%" to it.toString()}){
                        scale=it.toInt();prefs.edit().putInt(axis,scale).apply()
                    }
                    Spacer(Modifier.width(8.dp))
                    Text("反向");Switch(reverse,{reverse=it;prefs.edit().putBoolean(axis+"_reverse",it).apply()})
                }
            }
            var mode by remember(MouseBridge.connected){mutableStateOf(prefs.getString("horizontalMode",null)?:if(MouseBridge.connected)"native" else "swipe")}
            val modes=listOf("横向滑动" to "swipe","原生横轴" to "native","改为上下滚动" to "vertical")
            Rule()
            Line("拇指轮动作","横向滑动适用于相册、表格等支持左右滑动的页面。"){
                Choose(modes.firstOrNull{it.second==mode}?.first?:"横向滑动",modes){
                    mode=it;prefs.edit().putString("horizontalMode",mode).apply()
                }
            }
            Hint("原生横轴需要开启原生鼠标，部分应用会忽略它。触控模式下，滚轮会用双指滑动模拟，不会拖选文字。")
            val actions=listOf("原始侧键","复制","粘贴","撤销","重做","剪切","全选","禁用").mapIndexed{i,t->t to i.toString()}
            for((id,name) in listOf(5 to "前侧键",4 to "后侧键")){
                val key="outSide$id"
                var selected by remember(id){mutableIntStateOf(prefs.getInt(key,0).coerceIn(0,7))}
                Rule()
                Line(name,"平板连接鼠标并控制其他设备时生效"){
                    Choose(actions[selected].first,actions){selected=it.toInt();prefs.edit().putInt(key,selected).apply()}
                }
            }
            Spacer(Modifier.height(10.dp))
        }
    }
    if(ask)AlertDialog(onDismissRequest={ask=false},title={Text("使用原生鼠标？")},
        text={Text("此功能需要你在 Shizuku 中授权。授权范围较广，屏间只用它发送已配对设备的鼠标事件。锁屏或暂停共享时停止输入。可在这里关闭，并在 Shizuku 中撤销授权。")},
        confirmButton={TextButton(onClick={ask=false;InputService.instance?.nativeMode(true)}){Text("继续授权")}},
        dismissButton={TextButton(onClick={ask=false}){Text("取消")}})
}
