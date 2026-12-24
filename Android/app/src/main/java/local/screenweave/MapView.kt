package local.screenweave

import androidx.compose.foundation.*
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.*
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.*
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.*
import kotlin.math.*

@Composable internal fun LayoutPage(a:MainActivity,v:J){
    var reset by remember{mutableStateOf(false)}
    val group=v.map()
    val leader=v.bool("is_leader")
    val screens=group.rows("screens")
    val here=v.str("id")
    val primary=group.str("lead")
    val choices=v.devices().filter{it.bool("online")}.map{(it.str("name")+if(it.str("id")==here)" · 本机" else "") to it.str("id")}
    Row(verticalAlignment=Alignment.CenterVertically){
        Box(Modifier.weight(1f)){
            Hint(if(!leader)"由 "+v.nameOf(primary)+" 统一排列屏幕" else if(screens.size<2)"配对后，拖动每一块屏幕安排位置" else "拖动每一块屏幕，靠近边缘时自动吸附")
        }
        if(v.bool("can_undo"))TextButton(onClick={Hub.action("undo_layout")}){Text("撤销")}
        if(leader)TextButton(onClick={Hub.action("identify")}){Text("识别屏幕")}
    }
    BoxWithConstraints(Modifier.fillMaxWidth().heightIn(min=215.dp,max=305.dp).height(249.dp).clip(RoundedCornerShape(19.dp)).background(colors.surface)){
        val dot=colors.outlineVariant
        Canvas(Modifier.fillMaxSize()){
            val step=18.dp.toPx()
            var px=step/2
            while(px<size.width){
                var py=step/2
                while(py<size.height){drawCircle(dot,0.95.dp.toPx(),Offset(px,py));py+=step}
                px+=step
            }
        }
        if(screens.isNotEmpty()){
            val x0=screens.minOf{it.num("x")};val y0=screens.minOf{it.num("y")}
            val w=screens.maxOf{it.num("x")+it.num("w")}-x0
            val h=screens.maxOf{it.num("y")+it.num("h")}-y0
            val density=LocalDensity.current.density
            val zoom=min((constraints.maxWidth-40f*density)/w,(constraints.maxHeight-40f*density)/h).coerceAtLeast(0.0001f)
            val xpad=(constraints.maxWidth-zoom*w)/2
            val ypad=(constraints.maxHeight-zoom*h)/2
            screens.forEachIndexed{i,s->
                val node=s.str("node");val id=s.str("id");val tag=node+"/"+id
                key(tag,group.str("epoch")){
                    var delta by remember{mutableStateOf(Offset.Zero)}
                    var moving by remember{mutableStateOf(false)}
                    val os=v.devices().firstOrNull{it.str("id")==node}?.str("os")
                    val shades=when(os){
                        "Android"->listOf(Color(0xff3bbab5),Color(0xff0d4463))
                        "macOS"->listOf(Color(0xff53bcfa),Color(0xff1045ac))
                        else->listOf(Color(0xff758ffb),Color(0xff223483))
                    }
                    val width=(s.num("w")*zoom/density-3).coerceAtLeast(7f)
                    val height=(s.num("h")*zoom/density-3).coerceAtLeast(7f)
                    val shape=RoundedCornerShape(13.dp)
                    val drag=if(leader)Modifier.pointerInput(zoom,group.str("epoch")){
                        detectDragGestures(
                            onDragStart={a.selected=tag;moving=true},
                            onDragCancel={delta=Offset.Zero;moving=false},
                            onDragEnd={
                                val finish=delta
                                delta=Offset.Zero;moving=false
                                Hub.action("place","node" to node,"id" to id,
                                    "x" to s.num("x")+(finish.x/zoom).roundToInt(),"y" to s.num("y")+(finish.y/zoom).roundToInt(),
                                    "snap" to (16*density/zoom).roundToInt())
                            }
                        ){change,amount->change.consume();delta+=amount}
                    } else Modifier
                    Box(Modifier.offset{IntOffset((xpad+(s.num("x")-x0)*zoom+1.5f*density+delta.x).roundToInt(),(ypad+(s.num("y")-y0)*zoom+1.5f*density+delta.y).roundToInt())}
                        .size(width.dp,height.dp).zIndex(if(moving)2f else 0f).clip(shape).background(Brush.linearGradient(shades))
                        .then(if(a.selected==tag)Modifier.border(2.dp,colors.primary,shape) else Modifier).then(drag)
                        .clickable{a.selected=tag},contentAlignment=Alignment.Center){
                        if(width>29&&height>27)Text((i+1).toString(),Modifier.align(Alignment.TopStart).padding(6.dp)
                            .background(Color(0x40001934),RoundedCornerShape(15.dp)).padding(horizontal=7.dp,vertical=2.dp),
                            fontSize=11.sp,color=Color.White,fontWeight=FontWeight.SemiBold)
                        if(width>70&&height>45)Column(Modifier.padding(horizontal=7.dp),horizontalAlignment=Alignment.CenterHorizontally){
                            Text(v.nameOf(node),fontSize=if(width<130)12.sp else 15.sp,color=Color.White,maxLines=1,overflow=TextOverflow.Ellipsis,fontWeight=FontWeight.SemiBold)
                            if(width>117&&height>80)Text(s.num("w").toString()+" × "+s.num("h"),fontSize=12.sp,color=Color(0xffd5ebff))
                        }
                    }
                }
            }
        }else Box(Modifier.align(Alignment.Center)){Hint("正在等待显示器信息")}
    }
    val pick=screens.firstOrNull{it.str("node")+"/"+it.str("id")==a.selected}?:screens.firstOrNull{it.str("node")==here}?:screens.firstOrNull()
    Row(Modifier.fillMaxWidth().heightIn(min=40.dp),verticalAlignment=Alignment.CenterVertically){
        Box(Modifier.weight(1f)){
            if(pick!=null){
                val d=v.deviceInfo(pick.str("node")).rows("displays").firstOrNull{it.str("id")==pick.str("id")}
                if(d!=null)Hint(d.str("name")+" · "+d.num("pixels_w")+" × "+d.num("pixels_h")+" · "+d.num("rotation")+"°"+
                    (if(d.bool("primary"))" · 主屏" else "")+(if(d.strings("mirrors").isNotEmpty())" · 镜像" else "")+
                    (if(d.bool("ambiguous"))" · 请核对编号" else ""))
            }
        }
        if(leader&&screens.size>1)TextButton(onClick={reset=true}){Text("自动排列")}
    }
    if(reset)AlertDialog(onDismissRequest={reset=false},title={Text("重新排列屏幕？")},text={Text("将屏间恢复为各设备的系统排列，保留系统显示设置。")},
        confirmButton={TextButton(onClick={reset=false;Hub.action("reset_layout")}){Text("重新排列")}},
        dismissButton={TextButton(onClick={reset=false}){Text("取消")}})
    if(!v.bool("connected"))Text("有屏幕未相接，鼠标只能在相接的边缘穿过。",fontSize=13.sp,color=colors.error)
    if(v.rows("devices").isNotEmpty()){
        val from=group.str("source")
        val source=v.nameOf(from.ifBlank{primary})
        Details("键鼠来源 · "+source+"　屏幕方案 · "+v.child("profiles").str("name").ifBlank{"默认排列"}){
            Panel{
                Line("主设备","负责管理布局和暂停全部共享"){
                    Choose(v.nameOf(primary),choices){Hub.action("lead","id" to it)}
                }
                Rule()
                Line("键鼠来源","连接实体键盘和鼠标的设备"){
                    Choose(if(from.isEmpty())"跟随主设备" else v.nameOf(from),listOf("跟随主设备" to "")+choices,leader){Hub.group("source",it)}
                }
                Rule()
                ArrangementPicker(v)
            }
        }
    }
    if(v.rows("devices").isEmpty())TextButton(onClick={a.pairing(true)}){Text("＋  添加另一台设备")}
}
