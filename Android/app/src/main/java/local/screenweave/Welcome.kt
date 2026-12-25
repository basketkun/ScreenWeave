package local.screenweave

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.*
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp

@Composable private fun RemoteButton(text:String, primary:Boolean=false, action:()->Unit){
    val input=androidx.compose.ui.platform.LocalInputModeManager.current
    val request=remember{FocusRequester()}
    var focused by remember{mutableStateOf(false)}
    val shape=RoundedCornerShape(13.dp)
    Button(onClick=action,shape=shape,modifier=Modifier.fillMaxWidth().heightIn(min=49.dp)
        .focusRequester(request).onFocusChanged{focused=it.isFocused}
        .then(if(focused)Modifier.border(3.dp,Color.White,shape)else Modifier),
        colors=ButtonDefaults.buttonColors(
            containerColor=when{focused->Color(0xff2674ec);primary->Color(0xff1753ae);else->Color(0xff233653)},
            contentColor=Color.White)){
        Text(text,fontSize=17.sp,fontWeight=FontWeight.Medium,maxLines=2,overflow=TextOverflow.Ellipsis)
    }
    if(primary)LaunchedEffect(request){
        input.requestInputMode(androidx.compose.ui.input.InputMode.Keyboard)
        request.requestFocus()
    }
}

@Composable private fun Brand(){
    Row(verticalAlignment=Alignment.CenterVertically){
        Image(painterResource(R.drawable.ic_launcher),null,Modifier.size(51.dp))
        Spacer(Modifier.width(10.dp))
        Text("屏间",fontWeight=FontWeight.Bold,fontSize=24.sp)
        Spacer(Modifier.width(9.dp))
        Text(if(BuildConfig.TELEVISION)"TV" else "ScreenWeave",fontSize=15.sp,color=colors.onSurfaceVariant)
    }
}

@Composable internal fun AccessWelcome(a:MainActivity){
    val tv=BuildConfig.TELEVISION
    Surface(Modifier.fillMaxSize(),color=if(tv)Color(0xff101c30) else colors.background,contentColor=colors.onSurface){
        BoxWithConstraints(Modifier.fillMaxSize().safeDrawingPadding(),contentAlignment=Alignment.Center){
            val wide=maxWidth>=700.dp && maxHeight>=345.dp
            val words:@Composable ()->Unit={
                Brand()
                Spacer(Modifier.height(19.dp))
                Text("让电脑键鼠控制"+if(tv)"电视" else "这台设备",fontSize=if(wide)28.sp else 24.sp,
                    lineHeight=36.sp,fontWeight=FontWeight.Bold)
                Spacer(Modifier.height(12.dp))
                Text("请在系统「无障碍」中开启「屏间 · 共享键鼠」，再返回屏间。",fontSize=17.sp,lineHeight=26.sp)
                Spacer(Modifier.height(10.dp))
                Text("用于接收已配对设备的点击、滚动和键盘输入。兼容输入会读取当前普通文本框。允许 Agent 后，它还可按请求查找并点击前台控件。可随时在系统设置中关闭。",color=colors.onSurfaceVariant,fontSize=14.sp,lineHeight=22.sp)
            }
            val actions:@Composable ()->Unit={
                if(a.returnedWithoutAccess)Text("尚未开启。可在「已安装的服务」或「下载的应用」中找到屏间。",fontSize=15.sp,lineHeight=22.sp,color=colors.primary)
                if(tv){
                    RemoteButton("去开启无障碍",true,a::accessibility)
                    RemoteButton("暂时只传文件"){a.finishAccess(true)}
                }else{
                    Button(onClick=a::accessibility,modifier=Modifier.fillMaxWidth().height(52.dp)){Text("去开启无障碍",fontSize=17.sp)}
                    TextButton(onClick={a.finishAccess(true)},modifier=Modifier.fillMaxWidth()){Text("暂时只传文件")}
                }
            }
            if(wide)Row(Modifier.widthIn(max=1080.dp).fillMaxWidth().padding(horizontal=52.dp,vertical=25.dp),
                verticalAlignment=Alignment.CenterVertically,horizontalArrangement=Arrangement.spacedBy(48.dp)){
                Column(Modifier.weight(1.26f).verticalScroll(rememberScrollState())){words()}
                Column(Modifier.weight(1f).verticalScroll(rememberScrollState()),verticalArrangement=Arrangement.spacedBy(13.dp)){actions()}
            }else Column(Modifier.widthIn(max=480.dp).verticalScroll(rememberScrollState()).padding(25.dp)){
                words();Spacer(Modifier.height(30.dp));actions()
            }
        }
    }
}

/** Receiving-first living room layout. Never require typing a PIN on the TV. */
@Composable internal fun TelevisionHome(a:MainActivity){
    val v=Hub.state
    val devices=v.rows("devices")
    val ready=devices.filter{it.bool("ready")}
    val pending=v.rows("pending").firstOrNull()
    val pin=v.str("pair_pin")
    var add by remember{mutableStateOf(false)}
    val pairing=Hub.running && (devices.isEmpty()||add)
    val count=devices.size
    LaunchedEffect(count){if(count>0)add=false}
    LaunchedEffect(a.foreground,pairing,Hub.running){
        if(a.foreground&&Hub.running && a.pair!=pairing)a.pairing(pairing)
    }
    if(add)BackHandler{add=false}
    fun details(page:Int){
        if(a.pair)a.pairing(false)
        a.page=page;a.tvDetails=true
    }
    Surface(color=Color(0xff101c30),contentColor=colors.onSurface,modifier=Modifier.fillMaxSize()){
        Row(Modifier.fillMaxSize().safeDrawingPadding().padding(horizontal=44.dp,vertical=24.dp),
            verticalAlignment=Alignment.CenterVertically,horizontalArrangement=Arrangement.spacedBy(44.dp)){
            Column(Modifier.weight(1.23f).verticalScroll(rememberScrollState())){
                Brand()
                Spacer(Modifier.height(18.dp))
                val title=when{
                    !Hub.running->"连接电脑"
                    pairing->"用电脑添加这台电视"
                    !v.bool("active")->"共享已暂停"
                    ready.isEmpty()->"等待电脑连接"
                    !Hub.access||!v.prefs().bool("control")->"已连接 · 可传文件"
                    else->"已连接"
                }
                Text(title,fontSize=27.sp,lineHeight=35.sp,fontWeight=FontWeight.Bold)
                Spacer(Modifier.height(11.dp))
                if(pairing){
                    Text("在电脑打开「屏间 → 添加设备」，选择 "+v.str("name")+"，输入下方配对码。",lineHeight=24.sp,fontSize=16.sp)
                    if(pending!=null && !pending.bool("quick")){
                        Text("核对两端的数字",color=colors.onSurfaceVariant)
                        Text(pending.str("code").chunked(4).joinToString(" "),fontSize=30.sp,fontWeight=FontWeight.Bold)
                    }else{
                        Text(pin.ifBlank{if(v.bool("pairing"))"请刷新配对码" else "正在准备…"},
                            color=Color(0xff91caff),fontWeight=FontWeight.Bold,
                            letterSpacing=if(pin.isEmpty())0.sp else 8.sp,fontSize=if(pin.isEmpty())22.sp else 51.sp)
                        if(pin.isNotEmpty())Text("90 秒内有效 · 请勿向他人透露",fontSize=14.sp,color=colors.onSurfaceVariant)
                    }
                    if(pending!=null)Text("连接请求 · "+pending.str("name"),maxLines=1,overflow=TextOverflow.Ellipsis)
                    val address=v.strings("addresses").firstOrNull{!it.startsWith("[")}
                    if(address!=null)Text("电脑找不到电视时，可按地址连接  "+address,fontSize=14.sp,lineHeight=21.sp,color=colors.onSurfaceVariant)
                    Text("仅与信任的电脑配对。长期配对可共享键鼠、剪贴板和 Agent 权限，可在「设备与权限」中调整。",fontSize=13.sp,lineHeight=20.sp,color=colors.onSurfaceVariant)
                }else if(!Hub.running){
                    Text(Hub.error.ifBlank{"两台设备连到同一局域网，配对后即可使用电脑键鼠。"},fontSize=17.sp,lineHeight=26.sp)
                }else{
                    Text(ready.joinToString("、"){it.str("name")}.ifBlank{"已配对 ${devices.size} 台设备。请在电脑上打开屏间。"},
                        fontSize=18.sp,lineHeight=26.sp,maxLines=2,overflow=TextOverflow.Ellipsis)
                    Spacer(Modifier.height(15.dp))
                    Text(when {
                        !Hub.access->"开启无障碍后，就能接收电脑键鼠。"
                        !v.prefs().bool("control")->"你已关闭接收键鼠，可在「设备与权限」中恢复。"
                        v.bool("can_receive")->"从电脑移入鼠标即可操作。按返回键退出此页，共享会继续运行。"
                        !v.bool("active")->"请在主设备恢复共享，或检查本机是否暂停。"
                        else->"在电脑的「屏幕排列」中确认电视的位置和键鼠来源。"
                    },fontSize=16.sp,lineHeight=25.sp,color=colors.onSurfaceVariant)
                }
                if(Hub.message.isNotBlank())Text(Hub.message,color=Color(0xffa5caff),fontSize=14.sp,lineHeight=21.sp,maxLines=2,overflow=TextOverflow.Ellipsis)
            }
            Column(Modifier.weight(1f).verticalScroll(rememberScrollState()),verticalArrangement=Arrangement.spacedBy(10.dp)){
                when{
                    !Hub.running->RemoteButton("开始连接",true,a::start)
                    pending!=null && !pending.bool("quick")->RemoteButton("数字一致，配对",true){
                        Hub.action("approve","id" to pending.str("id"),"code" to pending.str("code"))
                    }
                    !Hub.access->RemoteButton("开启无障碍",true,a::accessibility)
                    pairing->RemoteButton("刷新配对码",true){Hub.action("refresh_pin")}
                    else->RemoteButton(if(v.bool("active"))"暂停共享" else "恢复共享",true,Hub::toggle)
                }
                if(pending!=null)RemoteButton("拒绝连接"){Hub.action("reject","id" to pending.str("id"))}
                if(pairing&&!Hub.access)RemoteButton("刷新配对码"){Hub.action("refresh_pin")}
                if(Hub.running){
                    if(devices.isNotEmpty())RemoteButton(if(add)"取消添加" else "添加电脑"){add=!add}
                    RemoteButton("文件传输"+v.waitingFiles().let{if(it>0)" · $it 待接收" else ""}){details(3)}
                    RemoteButton("设备与权限"){details(5)}
                }
                RemoteButton(if(Updates.prompt)"有新版本 · 查看" else "软件更新"){Updates.show(a)}
                if(Hub.running)RemoteButton("退出共享服务"){a.stop()}
            }
        }
    }
}
