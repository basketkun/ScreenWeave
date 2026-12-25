package local.screenweave

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.*
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.*
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.window.Dialog

internal val Blue=Color(0xff0676ed)
internal val Mint=Color(0xff19ae76)
private val light=lightColorScheme(primary=Blue,background=Color(0xfff4f5f8),surface=Color.White,
    onSurface=Color(0xff13171e),onSurfaceVariant=Color(0xff646d7b),outlineVariant=Color(0xffe4e6ec),
    secondaryContainer=Color(0xffe4efff),onSecondaryContainer=Color(0xff075bba),primaryContainer=Color(0xffe4efff),onPrimaryContainer=Color(0xff075bba))
private val dark=darkColorScheme(primary=Color(0xff6bb0ff),background=Color(0xff111215),surface=Color(0xff202126),
    onSurface=Color(0xfff5f5f8),onSurfaceVariant=Color(0xffaaafb9),outlineVariant=Color(0xff393d45),
    secondaryContainer=Color(0xff19395b),onSecondaryContainer=Color(0xffa9d6ff),primaryContainer=Color(0xff19395b),onPrimaryContainer=Color(0xffa9d6ff))
internal val colors:ColorScheme @Composable get()=MaterialTheme.colorScheme
private val labels=listOf("屏幕排列","键盘与鼠标","剪贴板","文件传输","Agent","设备与权限")

@Composable internal fun ScreenWeaveApp(a:MainActivity){
    MaterialTheme(colorScheme=if(BuildConfig.TELEVISION||isSystemInDarkTheme())dark else light){
        if(a.askAccess){AccessWelcome(a);return@MaterialTheme}
        LaunchedEffect(a.foreground){
            if(a.foreground){kotlinx.coroutines.delay(8000);Updates.onOpen(a)}
        }
        Updates.Panel(a)
        if(BuildConfig.TELEVISION&&!a.tvDetails&&!a.chooseSend){
            TelevisionHome(a)
            return@MaterialTheme
        }
        if(BuildConfig.TELEVISION&&!a.pair&&!a.chooseSend&&!a.focusPad)BackHandler{a.tvDetails=false}
        Surface(Modifier.fillMaxSize(),color=colors.background){
            BoxWithConstraints(Modifier.fillMaxSize().safeDrawingPadding()){
                val wide=maxWidth>=780.dp
                val v=Hub.state
                if(!Hub.running){
                    Column(Modifier.fillMaxSize().padding(horizontal=25.dp).verticalScroll(rememberScrollState()),
                        horizontalAlignment=Alignment.CenterHorizontally,verticalArrangement=Arrangement.Center){
                        Image(painterResource(R.drawable.ic_launcher),null,Modifier.size(95.dp))
                        Spacer(Modifier.height(18.dp))
                        Text("屏间",fontWeight=FontWeight.Bold,fontSize=31.sp)
                        Spacer(Modifier.height(8.dp))
                        Hint("在同一局域网里，用一套键鼠切换多台设备。")
                        Spacer(Modifier.height(28.dp))
                        Button(onClick=a::start,modifier=Modifier.width(215.dp).height(48.dp)){Text("开始连接",fontSize=16.sp)}
                        Spacer(Modifier.height(15.dp))
                        Hint("配对后，移动鼠标即可跨屏。")
                        TextButton(onClick={Updates.show(a)}){Text(if(Updates.prompt)"有新版本" else "软件更新")}
                        if(Hub.error.isNotBlank())Text(Hub.error,color=colors.error,modifier=Modifier.padding(14.dp))
                    }
                }else if(a.focusPad){
                    BackHandler{a.releasePointer();Hub.action("release");a.focusPad=false}
                    Column(Modifier.align(Alignment.Center).padding(28.dp),horizontalAlignment=Alignment.CenterHorizontally){
                        Text("前台控制区",fontSize=26.sp,fontWeight=FontWeight.Bold)
                        Spacer(Modifier.height(12.dp))
                        Hint("保持此窗口在前台，将实体鼠标移到相接的屏幕边缘。")
                        Hint("按 Ctrl + Alt + Esc 可暂停共享。")
                        Spacer(Modifier.height(20.dp))
                        Button(onClick={a.releasePointer();Hub.action("release");a.focusPad=false}){Text("退出控制区")}
                    }
                }else{
                    Row(Modifier.fillMaxSize()){
                        if(wide)Column(Modifier.width(196.dp).fillMaxHeight().background(colors.surface).padding(horizontal=12.dp,vertical=18.dp).verticalScroll(rememberScrollState())){
                            Row(Modifier.padding(start=10.dp,bottom=26.dp),verticalAlignment=Alignment.CenterVertically){
                                Image(painterResource(R.drawable.ic_launcher),null,Modifier.size(38.dp))
                                Spacer(Modifier.width(9.dp));Text("屏间",fontSize=22.sp,fontWeight=FontWeight.Bold)
                            }
                            if(BuildConfig.TELEVISION)TextButton(onClick={a.tvDetails=false}){Text("返回电视首页")}
                            labels.forEachIndexed{i,label->Nav(a,label,i,Modifier.fillMaxWidth(),false)}
                            Spacer(Modifier.height(26.dp));Heading("我的设备")
                            v.devices().forEach{d->
                                Row(Modifier.padding(horizontal=10.dp,vertical=8.dp),verticalAlignment=Alignment.CenterVertically){
                                    Dot(d.bool("online"));Spacer(Modifier.width(9.dp))
                                    Column(Modifier.weight(1f)){
                                        Text(d.str("name"),fontSize=13.sp,maxLines=1,overflow=TextOverflow.Ellipsis,fontWeight=FontWeight.Medium)
                                        Hint(d.str("os")+if(d.str("id")==v.str("id"))" · 本机" else "")
                                    }
                                }
                            }
                            TextButton(onClick={a.pairing(true)}){Text("＋  添加设备")}
                        }
                        Column(Modifier.weight(1f).fillMaxHeight()){
                            if(!wide)Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(horizontal=7.dp,vertical=5.dp)){
                                labels.forEachIndexed{i,label->Nav(a,label,i,Modifier.padding(horizontal=10.dp),true)}
                            }
                            key(a.page){
                                Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(horizontal=if(wide)32.dp else 16.dp).padding(top=if(wide)25.dp else 10.dp,bottom=65.dp)){
                                    Row(verticalAlignment=Alignment.CenterVertically){
                                        Column(Modifier.weight(1f)){
                                            Text(labels[a.page],fontSize=if(wide)27.sp else 24.sp,fontWeight=FontWeight.Bold)
                                            Row(Modifier.padding(top=3.dp),verticalAlignment=Alignment.CenterVertically){
                                                Dot(v.bool("active")&&v.rows("devices").any{it.bool("ready")})
                                                Spacer(Modifier.width(6.dp));Hint(v.str("status"))
                                            }
                                        }
                                        if(!wide)TextButton(onClick={a.pairing(true)}){Text("添加设备")}
                                        FilledTonalButton(onClick={Hub.toggle()}){Text(if(v.bool("active"))"暂停共享" else "开启共享")}
                                    }
                                    if(Updates.prompt && a.page!=5)TextButton(onClick={Updates.show(a)}){Text("有新版本 · 查看更新")}
                                    val req=v.str("request")
                                    if(req.isNotBlank()&&v.bool("is_leader"))Panel{
                                        Line(v.nameOf(req)+" 请求接任主设备","交接后由它管理全局布局"){
                                            TextButton(onClick={Hub.action("dismiss_request")}){Text("拒绝")}
                                            TextButton(onClick={Hub.action("lead","id" to req)}){Text("同意")}
                                        }
                                    }
                                    when(a.page){
                                        0->LayoutPage(a,v)
                                        1->SharingPage(a,v)
                                        2->ClipboardPage(v)
                                        3->FilesPage(a,v)
                                        4->AgentPage(a,v)
                                        else->PermissionsPage(a,v)
                                    }
                                }
                            }
                        }
                    }
                    if(a.pair)PairSheet(a,v)
                    if(a.chooseSend&&Hub.pick.isNotEmpty())SendSheet(a,v)
                }
                if(a.showNumber.isNotEmpty())Surface(Modifier.align(Alignment.Center),shape=RoundedCornerShape(26.dp),color=Color(0xde101828)){
                    Text(a.showNumber,Modifier.padding(48.dp),fontSize=90.sp,fontWeight=FontWeight.Bold,color=Color.White)
                }
                if(Hub.message.isNotBlank()&&!a.pair&&!(a.page==3&&Hub.message.startsWith("有文件待接收")))Surface(Modifier.align(Alignment.BottomCenter).padding(12.dp),shape=RoundedCornerShape(18.dp),color=Color(0xef20242b)){
                    Text(Hub.message,Modifier.padding(horizontal=20.dp,vertical=12.dp),fontSize=14.sp,color=Color.White)
                }
            }
        }
    }
}

@Composable private fun Nav(a:MainActivity,label:String,i:Int,m:Modifier,compact:Boolean){
    val selected=a.page==i
    Box(m.padding(vertical=2.dp).clip(RoundedCornerShape(12.dp)).background(if(selected)colors.primaryContainer else Color.Transparent)
        .clickable{a.page=i}.padding(vertical=13.dp,horizontal=if(compact)0.dp else 16.dp),contentAlignment=if(compact)Alignment.Center else Alignment.CenterStart){
        val waiting=if(i==3)Hub.state.waitingFiles() else 0
        Text(if(waiting>0)"$label  $waiting" else label,color=if(selected)colors.onPrimaryContainer else colors.onSurfaceVariant,fontSize=if(compact)13.sp else 15.sp,
            fontWeight=if(selected)FontWeight.SemiBold else FontWeight.Normal,maxLines=1)
    }
}

@Composable internal fun Dot(active:Boolean){
    Box(Modifier.size(8.dp).background(if(active)Mint else Color(0xffa6aebc),RoundedCornerShape(8.dp)))
}
@Composable internal fun Hint(text:String){Text(text,color=colors.onSurfaceVariant,fontSize=12.sp,lineHeight=18.sp)}
@Composable internal fun Heading(text:String){Text(text,modifier=Modifier.padding(start=4.dp,top=17.dp,bottom=8.dp),fontWeight=FontWeight.SemiBold,fontSize=15.sp)}
@Composable internal fun Panel(content:@Composable ColumnScope.()->Unit){
    Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(18.dp)).background(colors.surface).padding(horizontal=16.dp,vertical=3.dp),content=content)
}
@Composable internal fun Line(title:String,hint:String="",end:@Composable RowScope.()->Unit={}){
    Row(Modifier.fillMaxWidth().padding(vertical=11.dp),verticalAlignment=Alignment.CenterVertically){
        Column(Modifier.weight(1f).padding(end=8.dp)){
            Text(title,fontSize=15.sp,lineHeight=21.sp,fontWeight=FontWeight.Medium)
            if(hint.isNotEmpty()){Spacer(Modifier.height(2.dp));Hint(hint)}
        }
        end()
    }
}
@Composable internal fun Rule(){HorizontalDivider(thickness=0.6.dp,color=colors.outlineVariant)}
@Composable internal fun Choose(title:String,items:List<Pair<String,String>>,enabled:Boolean=true,action:(String)->Unit){
    var visible by remember{mutableStateOf(false)}
    Box(Modifier.widthIn(max=185.dp)){
        TextButton(enabled=enabled,onClick={visible=true}){
            Text(title+"  ⌄",maxLines=1,overflow=TextOverflow.Ellipsis)
        }
        DropdownMenu(expanded=visible,onDismissRequest={visible=false}){
            if(items.isEmpty())DropdownMenuItem(text={Text("暂无可用的设备")},enabled=false,onClick={})
            items.forEach{(label,id)->DropdownMenuItem(text={Text(label)},onClick={visible=false;action(id)})}
        }
    }
}

@Composable private fun PairSheet(a:MainActivity,v:J){
    var addr by remember{mutableStateOf("")}
    Dialog(onDismissRequest={a.pairing(false)}){
        Surface(shape=RoundedCornerShape(26.dp)){
            Column(Modifier.padding(22.dp).verticalScroll(rememberScrollState())){
                Row(verticalAlignment=Alignment.CenterVertically){
                    Text("添加设备",Modifier.weight(1f),fontSize=21.sp,fontWeight=FontWeight.Bold)
                    TextButton(onClick={a.pairing(false)}){Text("完成")}
                }
                val temporary=v.bool("pair_temporary")
                Line("仅本次配对","断开或满 2 小时自动解除，已有配对保持不变"){
                    Switch(checked=temporary,onCheckedChange={Hub.action("temporary","enabled" to it)})
                }
                if(!temporary&&v.str("pair_hint").isNotBlank())Hint(v.str("pair_hint"))
                if(!temporary&&v.bool("auto_login_mouse"))
                    Hint("首次长期配对的 Windows 默认可在亮屏后使用锁屏鼠标，可在设备与权限中关闭。")
                val outgoing=v.rows("pending").any{it.bool("quick")&&it.bool("outbound")}
                if(!outgoing){
                    val local=v.str("pair_pin")
                    Surface(shape=RoundedCornerShape(18.dp),color=colors.primaryContainer){
                        Column(Modifier.fillMaxWidth().padding(16.dp)){
                            Hint("本机配对码 · 90 秒内有效")
                            Row(verticalAlignment=Alignment.CenterVertically){
                                Text(local.ifBlank{"已失效"},Modifier.weight(1f),fontSize=32.sp,letterSpacing=5.sp,fontWeight=FontWeight.Bold,color=colors.onPrimaryContainer)
                                TextButton(onClick={Hub.action("refresh_pin")}){Text("刷新")}
                            }
                            Hint("在另一台设备上选择本机，输入上方四位数字。")
                        }
                    }
                }
                for(p in v.rows("pending")){
                    val id=p.str("id");val code=p.str("code")
                    Heading(p.str("name"))
                    Hint((if(p.bool("bluetooth"))"蓝牙直连" else "局域网")+" · "+(if(p.bool("temporary"))"仅本次，断开即移除" else "长期配对"))
                    var digits by remember(id,code){mutableStateOf("")}
                    var compare by remember(id,code){mutableStateOf(!p.bool("quick"))}
                    val busy=p.bool("waiting")||p.bool("checking")
                    if(!compare&&p.bool("quick")){
                        if(p.bool("outbound")){
                            OutlinedTextField(digits,{s->digits=s.filter{it in '0'..'9'}.take(4)},
                                label={Text("输入对方的四位码")},singleLine=true,enabled=!busy,
                                keyboardOptions=KeyboardOptions(keyboardType=KeyboardType.NumberPassword),
                                modifier=Modifier.fillMaxWidth(),shape=RoundedCornerShape(14.dp))
                            Button(onClick={Hub.action("verify_pin","id" to id,"pin" to digits);digits=""},
                                enabled=digits.length==4&&!busy,modifier=Modifier.padding(top=10.dp).fillMaxWidth()){
                                Text(if(busy)"正在验证…" else "配对")
                            }
                        }else Hint("等待对方输入本机配对码")
                        Row{
                            TextButton(onClick={Hub.action("reject","id" to id)}){Text("取消连接")}
                            TextButton(onClick={compare=true},enabled=!busy){Text("改用双端核对")}
                        }
                    }else{
                    Text(code.chunked(4).joinToString("  "),fontSize=29.sp,fontWeight=FontWeight.Bold,letterSpacing=2.sp)
                    Row{
                        TextButton(onClick={Hub.action("reject","id" to id)}){Text("拒绝")}
                        Button(enabled=!p.bool("waiting"),onClick={Hub.action("approve","id" to id,"code" to code)}){Text(if(p.bool("waiting"))"等待对方确认" else "数字一致，配对")}
                    }
                    }
                }
                if(Hub.message.isNotBlank())Hint(Hub.message)
                Heading("附近设备")
                if(v.rows("nearby").isEmpty())Hint("正在寻找同一局域网中的设备…")
                for(d in v.rows("nearby"))Line(d.str("name"),d.str("os")){
                    TextButton(onClick={Hub.action("connect","id" to d.str("id"),"addr" to d.str("addr"))}){Text("连接")}
                }
                Spacer(Modifier.height(16.dp))
                OutlinedTextField(value=addr,onValueChange={addr=it},modifier=Modifier.fillMaxWidth(),singleLine=true,label={Text("输入对方的 IP 地址")},shape=RoundedCornerShape(13.dp))
                TextButton(enabled=addr.isNotBlank(),onClick={Hub.action("connect","addr" to addr.trim())}){Text("按地址连接")}
                v.strings("addresses").forEach{Hint("本机地址  $it")}
                NearbyOptions(a,v)
            }
        }
    }
}
