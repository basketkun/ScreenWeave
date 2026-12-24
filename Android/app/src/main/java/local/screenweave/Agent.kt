package local.screenweave

import android.app.KeyguardManager
import android.content.Context
import android.graphics.Rect
import android.os.Build
import android.os.PowerManager
import android.view.accessibility.AccessibilityNodeInfo
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import org.json.JSONArray
import java.util.ArrayDeque

internal object AgentAccess {
    private fun unlocked(service:InputService):Boolean {
        val kg=service.getSystemService(KeyguardManager::class.java)
        return !kg.isKeyguardLocked && !kg.isDeviceLocked &&
            service.getSystemService(PowerManager::class.java).isInteractive
    }
    private fun unsafePackage(name:String):Boolean{
        val s=name.lowercase()
        return s.isBlank()||s=="android"||s=="local.screenweave"||
            listOf(".settings","permissioncontroller","keyguard","systemui","packageinstaller","credential","wallet","authenticator","password","bank","alipay","keychain","payment","paypal","termux","shell").any{s.contains(it)}
    }
    private fun title(n:AccessibilityNodeInfo):String {
        if(n.isPassword||n.isEditable)return ""
        return (n.contentDescription?:n.text)?.toString()?.trim().orEmpty()
    }
    @Suppress("DEPRECATION")
    fun scan(event:J){
        val request=event.str("request")
        val panel=event.str("panel")
        fun blocked(){Hub.send(obj("op" to "agent_resolve","request" to request,"protected" to true,"items" to JSONArray()))}
        val service=InputService.instance?:return blocked()
        val nodes=mutableListOf<AccessibilityNodeInfo>()
        try{
            if(!unlocked(service))return blocked()
            // Tab changes can reuse the same window ID. Never resolve a click
            // using the previous tab's cached accessibility tree.
            if(Build.VERSION.SDK_INT>=33) service.clearCache()
            val root=service.rootInActiveWindow?:return blocked()
            val pkg=root.packageName?.toString().orEmpty()
            nodes.add(root)
            if(unsafePackage(pkg))return blocked()
            val desired=if(panel.isEmpty())null else Displays.idOf(panel)?:return blocked()
            val win=root.window
            val actual=if(Build.VERSION.SDK_INT>=30)win?.displayId else 0
            val windowTitle=win?.title?.toString().orEmpty()
            if(win!=null&&Build.VERSION.SDK_INT<33)win.recycle()
            if(desired!=null && desired!=(actual?:0))return blocked()
            val queue=ArrayDeque<Pair<AccessibilityNodeInfo,String>>()
            queue.add(root to "r")
            val actions=mutableListOf<AccessibilityNodeInfo>()
            val bounds=mutableListOf<Rect>()
            val labels=mutableListOf<String>()
            val items=JSONArray()
            val box=Rect()
            var sensitive=false
            while(queue.isNotEmpty() && actions.size<160){
                val (n,path)=queue.removeFirst()
                if(Build.VERSION.SDK_INT<33 && !n.refresh())continue
                if(!n.isVisibleToUser)continue
                if(n.isPassword){sensitive=true;break}
                if(n.isClickable && n.isEnabled && !n.isEditable && n.packageName?.toString()==pkg){
                    val label=title(n)
                    n.getBoundsInScreen(box)
                    if(label.isNotBlank() && label.length<=90 && !box.isEmpty){
                        val key="$pkg/${root.windowId}/$path/${n.viewIdResourceName}/${box.flattenToString()}"
                        if(key.length<400){
                            items.put(obj("key" to key,"label" to label))
                            actions.add(n);labels.add(label);bounds.add(Rect(box))
                        }
                    }
                }
                if(nodes.size>=520||path.length>92)continue
                for(i in 0 until minOf(n.childCount,64,520-nodes.size)){
                    val c=n.getChild(i)?:continue
                    nodes.add(c);queue.add(c to "$path.$i")
                }
            }
            if(sensitive)return blocked()
            val result=Hub.send(obj("op" to "agent_resolve","request" to request,"context" to windowTitle.take(200),
                "items" to items,"more" to (queue.isNotEmpty()||nodes.size>=520)))
            if(!result.bool("ok"))return
            val index=result.optInt("index",-1)
            val node=actions.getOrNull(index)?:return
            val success=runCatching{
                val current=service.rootInActiveWindow?:return@runCatching false
                nodes.add(current)
                current.windowId==root.windowId && current.packageName?.toString()==pkg && unlocked(service) &&
                    node.refresh() && node.windowId==current.windowId && node.isVisibleToUser && node.isEnabled &&
                    node.isClickable && !node.isEditable && !node.isPassword && title(node)==labels[index] &&
                    Rect().also{node.getBoundsInScreen(it)}==bounds[index] &&
                    node.performAction(AccessibilityNodeInfo.ACTION_CLICK)
            }.getOrDefault(false)
            Hub.send(obj("op" to "agent_done","request" to request,"success" to success))
        }catch(_:Exception){blocked()}
        finally{if(Build.VERSION.SDK_INT<33)nodes.forEach{runCatching{it.recycle()}}}
    }
}

@Composable internal fun AgentPanel(v:J) {
    val choices=v.rows("devices").filter{it.bool("agent_ready")}
    // Pin an automatic choice once. Losing it must not redirect an action.
    var selection by remember{mutableStateOf("")}
    val only=choices.singleOrNull()?.str("id").orEmpty()
    LaunchedEffect(only){if(selection.isEmpty()&&only.isNotEmpty())selection=only+"/"}
    val id=selection.substringBefore("/")
    val screen=selection.substringAfter("/","")
    val peer=choices.firstOrNull{it.str("id")==id}
    val valid=peer!=null&&(screen.isEmpty()||peer.child("info").rows("displays").any{it.str("id")==screen})
    var query by remember(id,screen,valid){mutableStateOf("")}
    var current by remember(id,screen,valid){mutableStateOf("")}
    val r=v.child("agent_result")
    val relevant=current.isNotBlank()&&r.str("request")==current&&r.str("id")==id
    val busy=relevant&&r.bool("pending")
    fun send(action:String,text:String){
        if(!valid||busy)return
        val response=Hub.send(obj("op" to "agent_run","action" to action,"id" to id,"panel" to screen,"query" to text.trim()))
        if(!response.bool("ok"))Hub.note(response.str("error"))
        current=response.str("request");Hub.refresh()
    }
    v.rows("devices").filterNot{it.bool("agent_ready")}.forEach{d->
        Hint(d.str("name")+" · "+d.str("agent_note"))
    }
    Panel {
        if(choices.isEmpty())Hint(if(selection.isEmpty())"请先连接可接收键鼠的长期配对设备。" else "目标暂不可用，等待重新连接。")
        else{
            val targets=choices.flatMap{dev->
                val ds=dev.child("info").rows("displays")
                if(ds.size<=1)listOf(dev.str("name") to (dev.str("id")+"/"))
                else listOf((dev.str("name")+" · 当前屏幕") to (dev.str("id")+"/"))+ds.map{display->(dev.str("name")+" · "+display.str("name")) to (dev.str("id")+"/"+display.str("id"))}
            }
            Line("目标屏幕"){
                val selected=targets.firstOrNull{it.second==selection}?.first?:"选择屏幕"
                if(valid&&targets.size==1)Text(selected) else Choose(selected,targets,!busy){
                    selection=it
                    current="";query=""
                }
            }
            if(!valid){
                if(selection.isNotEmpty())Hint("原屏幕不可用，请重新选择。")
                return@Panel
            }
            OutlinedTextField(query,{query=it.take(56);current=""},enabled=!busy,label={Text("按钮名称，例如 下一页")},singleLine=true,modifier=Modifier.fillMaxWidth())
            Row {
                Button(enabled=!busy,onClick={send("find",query)}){
                    Text(if(query.isBlank())"查看可点击项" else "查找按钮")
                }
                if(query.isNotBlank())TextButton(enabled=!busy,onClick={send("click",query)}){Text("点击同名按钮")}
            }
            if(busy)Hint("正在操作…")
            if(relevant&&!busy){
                val result=r.child("result")
                if(result.str("note").isNotBlank())Hint(result.str("note"))
                val items=result.optJSONArray("items")
                if(items!=null)for(i in 0 until items.length()){
                    val row=items.getJSONArray(i)
                    Line(row.getString(1),"第 "+(i+1)+" 项"){TextButton(onClick={send("click",row.getString(0))}){Text("点击")}}
                }
                if(result.bool("more"))Hint("还有其他控件，请输入名称缩小范围。")
            }
        }
    }
}
