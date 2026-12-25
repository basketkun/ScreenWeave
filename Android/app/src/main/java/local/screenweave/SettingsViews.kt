package local.screenweave

import android.net.Uri
import android.text.format.Formatter
import androidx.compose.foundation.*
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.*
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.*
import androidx.compose.ui.window.Dialog

private fun targets(v:J,kind:String)=v.rows("devices").filter{it.bool("ready")&&it.child("info").bool(kind)}.map{it.str("name") to it.str("id")}
@Composable private fun Option(v:J,k:String,t:String,h:String="",enabled:Boolean=true){
    Line(t,h){Switch(checked=v.prefs().bool(k),onCheckedChange={Hub.pref(k,it)},enabled=enabled)}
}
@Composable private fun EdgeChoice(v:J,title:String,hint:String,key:String,off:String,unit:String,a:Int,b:Int){
    fun label(n:Int)=if(n==0)off else "$n $unit"
    Line(title,hint){
        Choose(label(v.prefs().num(key)),listOf(0,a,b).map{label(it) to it.toString()}){
            Hub.action("prefs","values" to obj(key to it.toInt()))
        }
    }
}
@Composable internal fun SharingPage(a:MainActivity,v:J){
    val l=v.map();val lead=v.bool("is_leader")
    if(!lead)Hint("键鼠共享由 "+v.nameOf(l.str("lead"))+" 管理。")
    Panel{
        Line("共享鼠标","沿相接的屏幕边缘移动"){Switch(l.bool("mouse"),{Hub.group("mouse",it)},enabled=lead)}
        Rule()
        Line("共享键盘",if(l.bool("mouse"))"跟随鼠标所在的设备" else "可以单独指定接收设备"){Switch(l.bool("keys"),{Hub.group("keys",it)},enabled=lead)}
        if(!l.bool("mouse")&&l.bool("keys")){
            val source=l.str("source").ifBlank{l.str("lead")}
            val items=v.devices().filter{it.bool("online")&&it.str("id")!=source}.map{it.str("name") to it.str("id")}
            Rule()
            Line("键盘接收设备"){
                Choose(if(l.str("target").isBlank())"未指定" else v.nameOf(l.str("target")),listOf("未指定" to "")+items,lead){Hub.group("target",it)}
            }
        }
        if(v.bool("source")){
            Rule()
            Line("前台控制区","系统限制后台穿屏时，可在这里移动实体鼠标"){
                TextButton(enabled=v.bool("can_capture"),onClick={a.focusPad=true}){Text("进入")}
            }
        }
    }
    Details("更多设置 · 侧键与切屏"){
        Heading("本机提供键鼠时")
        Panel{
            EdgeChoice(v,"切屏延迟","在相邻边缘停留，移开即取消","edge_delay_ms","立即","毫秒",160,320)
            Rule()
            EdgeChoice(v,"边角防误触","保留屏幕四角，方便操作窗口","corner_size","关闭","像素",16,32)
            Rule()
            Line("锁定在当前设备","暂停跨设备移动，紧急暂停时自动解除"){
                Switch(v.bool("cursor_locked"),{Hub.action("cursor_lock","enabled" to it)},enabled=v.bool("source")&&l.bool("mouse"))
            }
            Rule()
            Option(v,"scroll_lock","Scroll Lock 快捷键","外接键盘按一次锁定光标，再按一次解除")
        }
        MouseControls(a)
        if(Displays.external.isNotEmpty()){
            Heading("本机外接屏幕")
            val modes=listOf("自动识别" to "auto","独立扩展" to "extend","镜像内置屏" to "mirror")
            Panel{
                Displays.external.forEachIndexed{i,display->
                    if(i>0)Rule()
                    Line(display.name,if(display.extended)"作为独立屏幕参与排列" else "与内置屏合并，只显示一个编号"){
                        Choose(modes.first{it.second==display.mode}.first,modes){Displays.setMode(a,display.id,it)}
                    }
                }
            }
            Hint("只调整屏间的识别方式，保留系统的显示设置。")
        }
    }
    Spacer(Modifier.height(12.dp))
    Hint("可从系统通知暂停共享。连接实体键盘时，也可按 Ctrl + Alt + Esc。")
}

@Composable internal fun ClipboardPage(v:J){
    val p=v.prefs()
    val modes=listOfNotNull(
        if(p.bool("text"))if(p.bool("manual_text"))"文字（手动）" else "文字" else null,
        if(p.bool("image"))"图片" else null,if(p.bool("files"))"文件" else null)
    val summary=if(!p.bool("clipboard"))"已关闭" else modes.joinToString("、").ifEmpty{"请选择同步内容"}
    Panel{
        Option(v,"clipboard","同步剪贴板",summary)
        if(p.bool("clipboard")){
            Rule()
            Line("手动发送剪贴板","系统可能仅允许在前台读取"){
                Choose("选择设备",targets(v,"clipboard")){Hub.action("read","to" to it)}
            }
        }
    }
    Details("同步内容与输入法"){
        Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceEvenly){
            listOf("text" to "文字","image" to "图片","files" to "文件").forEach{(k,label)->
                Row(verticalAlignment=Alignment.CenterVertically){
                    Checkbox(checked=p.bool(k),enabled=p.bool("clipboard"),onCheckedChange={Hub.pref(k,it)})
                    Text(label,fontSize=14.sp)
                }
            }
        }
        Rule()
        Option(v,"manual_text","微信输入法兼容","文字只在手动发送时同步，避免重复写入。")
    }
}
@Composable internal fun AgentPage(a:MainActivity,v:J){
    val trusted=v.rows("devices").filterNot{it.bool("temporary")}
    val hosts=trusted.filter{it.str("os")!="Android"}
    val name=v.str("name").ifBlank{"安卓"}
    val connected=hosts.any{it.bool("agent_allowed")&&it.bool("ready")&&it.child("info").bool("agent")}
    Heading("让电脑上的助手操作这台设备")
    Panel{
        when{
            hosts.isEmpty()->Line("先连接电脑","与 Mac 或 Windows 长期配对后，就能通过电脑上支持 MCP 的助手操作这里。"){
                TextButton(onClick={a.pairing(true)}){Text("添加设备")}
            }
            !Hub.access->Line("还需要无障碍权限","用于识别和点击当前应用里的按钮。"){
                TextButton(onClick={a.accessibility()}){Text("去授权")}
            }
            !v.prefs().bool("control")->Line("接收键鼠已关闭","开启后，已授权的电脑才能操作这台设备。"){
                TextButton(onClick={Hub.pref("control",true)}){Text("开启接收")}
            }
            !v.bool("active")->Line("共享已暂停","恢复共享后，助手才能操作这台设备。")
            hosts.none{it.bool("agent_allowed")}->Line("选择一台可信电脑","在下方允许它操作本机，其他设备的设置不会改变。")
            !connected->Line("等待电脑连接","请检查已授权的电脑是否在线并已开启共享。")
            else->Line("已允许电脑操作","在电脑的「屏间 → Agent」复制 MCP 配置，添加到助手后说「帮我点 $name 上的下一页」。")
        }
    }
    if(trusted.isNotEmpty()){
        Heading("允许操作本机")
        Hint("只读取前台的普通按钮名称。锁屏或暂停共享后停止，敏感操作由你完成。")
        Spacer(Modifier.height(8.dp))
        Panel{trusted.forEachIndexed{i,d->if(i>0)Rule();AgentPermission(d,v)}}
    }
    Details("在这里操作其他设备"){AgentPanel(v)}
    Details("新设备权限"){
        Panel{Option(v,"agent_for_new","新配对设备允许 Agent","只影响以后的长期配对，已关闭的设备保持关闭。")}
    }
}
private fun filePeers(v:J)=v.rows("devices").filter{it.str("file_send").isNotBlank()}
@Composable internal fun FilesPage(a:MainActivity,v:J){
    val jobs=v.rows("transfers")
    if(jobs.isNotEmpty())Heading("待接收与当前传输")
    for(job in jobs){
        val id=job.str("id")
        val waiting=job.str("direction")=="in"&&!job.bool("started")&&!job.bool("auto_accepting")
        val peer=v.nameOf(job.str("peer"))
        val count=job.num("count")
        val kind=job.str("type")
        val total=Formatter.formatFileSize(a,job.optLong("total"))
        val label=when{
            job.bool("auto_accepting")->"正在准备自动接收…"
            waiting->"$peer 发来文件"
            job.bool("preparing")->"正在读取文件夹清单"
            !job.bool("started")->"等待 $peer 接收"
            job.str("direction")=="in"->"正在接收 · $peer"
            else->"正在发送至 $peer"
        }
        Panel{
            Line(label,job.str("name")+(if(count>1)" 等 $count 项" else "")+" · "+total){
                if(waiting&&kind!="drop")TextButton(onClick={Hub.active?.clipboard?.accept(id,kind)}){Text("接收")}
                TextButton(onClick={Hub.action("cancel","id" to id)}){Text(if(waiting)"拒收" else "取消")}
            }
            if(waiting&&kind=="inbox")Hint("核对内容后接收，10 分钟内有效。")
            if(waiting)for(file in job.rows("items")){
                val hint=if(file.has("folder"))"文件夹 · "+file.child("folder").num("files")+" 个文件 · " else ""
                Rule()
                Line(file.str("name"),hint+Formatter.formatFileSize(a,file.optLong("size"))){}
            }
            if(job.bool("started"))LinearProgressIndicator(progress={(Hub.progress[id]?:job.optLong("bytes")).toFloat()/job.optLong("total").coerceAtLeast(1)},modifier=Modifier.fillMaxWidth().padding(bottom=10.dp))
        }
        Spacer(Modifier.height(8.dp))
    }
    Heading("文件中转")
    val peers=v.rows("devices").sortedByDescending{it.str("file_send")=="inbox"}
    if(peers.isEmpty())Hint("配对设备后可发送文件，也可从文件管理器分享到屏间。")
    for(peer in peers){
        val id=peer.str("id");val mode=peer.str("file_send")
        val hint=when(mode){
            "inbox"->"对方接收后开始传输。"
            "drop"->"仅文件，旧版会直接保存，无需对方确认。"
            else->peer.str("file_inbox_note")
        }
        Panel{
            Line(peer.str("name"),hint){
                if(mode.isNotBlank())TextButton(onClick={a.chooseFiles(id,mode)}){Text(if(mode=="drop")"直接发送…" else "选文件…")}
                if(peer.bool("file_folders"))TextButton(onClick={a.chooseFiles(id,mode,true)}){Text("选文件夹…")}
            }
        }
    }
    Heading("接收设置")
    Panel{
        Option(v,"auto_accept_files","自动接收文件","本机解锁时，自动保存长期配对设备发来的文件和文件夹。")
        Rule()
        Line("接收文件夹",if(a.inbox.isBlank())"应用接收区" else Uri.parse(a.inbox).lastPathSegment?.substringAfter(':')?.substringAfterLast('/')?:"已授权的文件夹"){
            TextButton(onClick={a.chooseInbox()}){Text("更改…")}
            if(a.inbox.isNotBlank())TextButton(onClick={Hub.active?.clipboard?.setInbox(Uri.EMPTY);a.inbox=""}){Text("恢复默认")}
        }
        if(peers.any{it.bool("ready")&&!it.child("info").bool("file_inbox")}){
            Rule()
            Option(v,"drop","旧版直传","仅用于尚不支持接收确认的设备。开启后对方可直接发送文件。")
        }
    }
    Heading("应用接收区")
    val current=a.browse
    if(current!=null)TextButton(onClick={a.browse=current.parentFile?.takeUnless{it==a.receivedRoot}}){Text("返回上一级 · "+current.name)}
    val files=remember(a.inboxVersion,current){a.received()}
    if(files.isEmpty())Hint(if(current==null)"保存在应用接收区的文件和文件夹会显示在这里。" else "空文件夹")
    var limit by remember(current){mutableIntStateOf(50)}
    if(files.isNotEmpty())Panel{
        files.take(limit).forEachIndexed{i,f->
            if(i>0)Rule()
            Line(f.name,if(f.isDirectory)"文件夹" else Formatter.formatFileSize(a,f.length())){
                TextButton(onClick={if(f.isDirectory)a.browse=f else a.openFile(f)}){Text("打开")}
            }
        }
        if(files.size>limit)TextButton(onClick={limit+=50}){Text("显示更多")}
    }
}

@Composable internal fun PermissionsPage(a:MainActivity,v:J){
    var forget by remember{mutableStateOf("")}
    Line(if(Updates.prompt)"有新版本" else "软件更新","屏间 "+BuildConfig.VERSION_NAME+" · 构建 "+BuildConfig.VERSION_CODE){
        TextButton(onClick={Updates.show(a)}){Text(if(Updates.prompt)"查看更新" else "检查更新")}
    }
    Heading("本机权限")
    Panel{
        Line("无障碍服务",if(Hub.access)"已开启 · 用于跨屏输入与光标显示" else "用于接收键鼠和尝试自动穿屏。仅管理屏幕可保持关闭。"){
            TextButton(onClick={a.accessibility()}){Text(if(Hub.access)"管理" else "去授权")}
        }
        Rule()
        Option(v,"control","接收键鼠","仅允许已配对设备控制本机。",Hub.access||v.prefs().bool("control"))
    }
    Row(verticalAlignment=Alignment.CenterVertically){
        Box(Modifier.weight(1f)){Heading("已配对的设备")}
        TextButton(onClick={a.pairing(true)}){Text("＋  添加设备")}
    }
    if(v.rows("devices").isNotEmpty())Panel{
        v.rows("devices").forEachIndexed{i,d->
            if(i>0)Rule()
            Line(d.str("name"),d.str("os")+(if(d.bool("bluetooth"))" · 蓝牙" else "")+" · "+d.str("detail")){
                if(d.bool("temporary")) TextButton(onClick={Hub.action("end_guest","id" to d.str("id"))}){Text("结束临时连接",color=colors.error)}
                else TextButton(onClick={forget=d.str("id")}){Text("取消配对",color=colors.error)}
            }
            if(!d.bool("temporary")&&d.str("os")=="Windows")Line("锁屏鼠标","仅允许这台电脑移动、点击和拖动，需本人解锁。"){
                val chosen=v.str("login_device")==d.str("id")
                Switch(chosen,{Hub.action("login_device","id" to if(it)d.str("id") else "")},
                    enabled=!v.bool("screen_off")&&(chosen||Hub.access&&v.prefs().bool("control")))
            }
        }
    }
    Details("更多设置 · 后台与诊断"){
        ContinuityControls(a)
        CompanionControls(a,v)
        BackgroundControls(a,v)
        Hint("本机地址  "+v.strings("addresses").joinToString("   "))
        if(v.bool("source")){
            var measured by remember{mutableStateOf("")}
            Line("穿屏响应",measured.ifBlank{"从越过边缘到对方确认的时间，不含显示延迟"}){
                TextButton(onClick={
                    val times=Hub.send(obj("op" to "metrics")).optJSONArray("ack_us")
                    measured=if(times==null||times.length()==0)"还没有穿屏记录"else{
                        val values=(0 until times.length()).map{times.getLong(it)}.sorted()
                        val p95=values[(values.size*95+99)/100-1]/1000.0
                        String.format(java.util.Locale.ROOT,"%d 次 · 95%% 在 %.2f 毫秒内确认",values.size,p95)
                    }
                }){Text(if(measured.isBlank())"查看" else "刷新")}
            }
        }
    }
    Spacer(Modifier.height(14.dp))
    OutlinedButton(onClick=a::stop){Text("退出共享服务")}
    if(forget.isNotBlank())AlertDialog(onDismissRequest={forget=""},title={Text("取消配对？")},
        text={Text("与 "+v.nameOf(forget)+" 断开连接。再次共享时需要重新核对配对码。")},
        confirmButton={TextButton(onClick={
            if(android.os.Build.VERSION.SDK_INT<33||a.companionLink?.remove(forget)!=false){
                Hub.action("forget","id" to forget);forget=""
            }
        }){Text("取消配对",color=colors.error)}},
        dismissButton={TextButton(onClick={forget=""}){Text("返回")}})
}

@Composable internal fun SendSheet(a:MainActivity,v:J){
    fun close(){a.chooseSend=false;Hub.pick=emptyList()}
    Dialog(onDismissRequest={close()}){
        Surface(shape=RoundedCornerShape(22.dp)){
            Column(Modifier.padding(22.dp).verticalScroll(rememberScrollState())){
                Text("发送 "+Hub.pick.size+" 个文件",fontWeight=FontWeight.Bold,fontSize=21.sp)
                Spacer(Modifier.height(12.dp))
                val options=filePeers(v)
                if(options.isEmpty())Hint("没有可接收文件的设备，请确认对方在线、已解锁且共享未暂停。")
                for(peer in options){
                    val mode=peer.str("file_send")
                    TextButton(onClick={Hub.sendPicked(peer.str("id"),Hub.pick,mode);close()}){
                        Text(peer.str("name")+if(mode=="drop")" · 直接保存" else " · 对方确认后接收")
                    }
                }
                TextButton(onClick={close()}){Text("取消")}
            }
        }
    }
}

@Composable internal fun Details(title:String,content:@Composable ()->Unit){
    var expanded by androidx.compose.runtime.saveable.rememberSaveable(title){mutableStateOf(false)}
    TextButton(onClick={expanded=!expanded},modifier=Modifier.fillMaxWidth()){
        Text(title,modifier=Modifier.weight(1f))
        Text(if(expanded)"收起" else "展开")
    }
    if(expanded)content()
}

@Composable private fun AgentPermission(d:J,v:J){
    val status=when {
        !d.bool("agent_allowed")->"未允许"
        !d.bool("online")->"已允许 · 离线"
        !d.bool("ready")||!Hub.access||!v.prefs().bool("control")->"已允许 · 暂不可用"
        else->"已允许 · 在线"
    }
    Line(d.str("name"),d.str("os")+" · "+status){
        Switch(d.bool("agent_allowed"),{Hub.action("agent_grant","id" to d.str("id"),"enabled" to it)},
            enabled=d.bool("agent_allowed")||Hub.access&&v.prefs().bool("control"))
    }
}
