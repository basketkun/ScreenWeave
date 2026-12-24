package local.screenweave

import android.app.Activity
import android.bluetooth.le.ScanFilter
import android.companion.*
import android.content.Context
import android.content.IntentSender
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.result.IntentSenderRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.annotation.RequiresApi
import androidx.compose.material3.*
import androidx.compose.runtime.*

/** An optional, user-confirmed Bluetooth association for an existing LAN
 * peer. This grants no input rights. No Bluetooth addresses are kept by the app.
 * We never request the system-only SELF_MANAGED or COMPUTER profile. */
@RequiresApi(33)
internal class CompanionLink(private val activity:MainActivity){
    private val manager=activity.getSystemService(CompanionDeviceManager::class.java)
    private val prefs=activity.getSharedPreferences("sw-companion",Context.MODE_PRIVATE)
    private var pending=""
    var associated by mutableStateOf(setOf<String>())
        private set
    var inProgress by mutableStateOf(false)
        private set
    private val launch=activity.registerForActivityResult(ActivityResultContracts.StartIntentSenderForResult()){result->
        if(result.resultCode==Activity.RESULT_OK){
            val info=result.data?.getParcelableExtra(CompanionDeviceManager.EXTRA_ASSOCIATION,AssociationInfo::class.java)
            if(info!=null)complete(info)
        }else if(inProgress){finish();Hub.note("已取消设备关联，局域网配对仍然有效")}
    }
    private fun finish(){inProgress=false;pending=""}
    private fun report(){
        finish()
        Hub.note("未能建立系统关联。请打开蓝牙和位置信息，确认电脑可被发现。")
    }
    fun refresh(){
        val ids=runCatching{manager.myAssociations.map{it.id}.toSet()}.getOrNull()?:return
        val names=mutableSetOf<String>()
        for((peer,id)in prefs.all){
            if(id is Int&&id in ids)names+=peer else prefs.edit().remove(peer).apply()
        }
        associated=names
    }
    private fun complete(association:AssociationInfo){
        if(!inProgress)return
        val id=pending
        finish()
        if(Hub.state.rows("devices").none{it.str("id")==id}){
            runCatching{manager.disassociate(association.id)}
            return
        }
        prefs.edit().putInt(id,association.id).apply()
        refresh()
        // Presence is a hint for reconnecting. The QUIC handshake and peer
        // authorization remain mandatory even when Android reports proximity.
        runCatching{
            if(Build.VERSION.SDK_INT>=36){
                manager.startObservingDevicePresence(ObservingDevicePresenceRequest.Builder()
                    .setAssociationId(association.id).build())
            }
        }
        Hub.note("已建立系统关联，可切到后台测试")
        Hub.send(obj("op" to "network_changed"))
    }
    fun remove(id:String):Boolean{
        val assoc=prefs.getInt(id,-1)
        if(assoc<0)return true
        val ok=runCatching{
            if(manager.myAssociations.any{it.id==assoc})manager.disassociate(assoc)
        }.isSuccess
        if(ok)prefs.edit().remove(id).apply()else Hub.note("系统暂时未能解除关联，请稍后重试")
        refresh()
        return ok
    }
    fun associate(id:String,quick:Boolean){
        if(inProgress||id in associated||Hub.state.rows("devices").none{it.str("id")==id&&it.bool("online")})return
        inProgress=true;pending=id
        runCatching{
            val request=AssociationRequest.Builder()
            if(quick){
                // The Windows beta advertises this product marker only during
                // an explicit association window, without a name or persistent ID.
                val filter=ScanFilter.Builder().setManufacturerData(0xffff,byteArrayOf(83,87,68,69,83,75,1)).build()
                request.addDeviceFilter(BluetoothLeDeviceFilter.Builder().setScanFilter(filter).build())
                    .setSingleDevice(true)
            }else{
                request.addDeviceFilter(BluetoothDeviceFilter.Builder().build())
            }
            manager.associate(request.build(),activity.mainExecutor,object:CompanionDeviceManager.Callback(){
                override fun onAssociationPending(sender:IntentSender){
                    if(inProgress)runCatching{launch.launch(IntentSenderRequest.Builder(sender).build())}.onFailure{report()}
                }
                override fun onAssociationCreated(info:AssociationInfo){complete(info)}
                override fun onFailure(error:CharSequence?){if(inProgress)report()}
            })
        }.onFailure{report()}
    }
}

@RequiresApi(31)
class NearbyDesktopService:CompanionDeviceService(){
    override fun onCreate(){
        super.onCreate()
        // Never start a desk the user stopped, or resume a paused session.
        if(Hub.running)Hub.send(obj("op" to "network_changed"))
    }
}

@Composable internal fun CompanionControls(a:MainActivity,v:J){
    if(Build.VERSION.SDK_INT<33)return
    val service=a.companionLink?:return
    val peers=v.rows("devices").filter{it.str("os")!="Android"}
    if(peers.isEmpty())return
    var selected by remember{mutableStateOf("")}
    Heading("系统设备关联")
    Panel{
        peers.forEachIndexed{i,d->
            if(i>0)Rule()
            val id=d.str("id")
            val added=id in service.associated
            Line(d.str("name"),if(added)"系统已关联 · 仍通过加密局域网连接" else if(d.bool("online"))"可选，用于改善切到后台后的连接" else "请在电脑上线后关联"){
                if(added)TextButton(onClick={service.remove(id)}){Text("解除关联")}
                else TextButton(enabled=d.bool("online")&&!service.inProgress,onClick={selected=id}){Text("关联")}
            }
        }
    }
    if(selected.isNotEmpty()){
        val id=selected
        val win=peers.any{it.str("id")==id&&it.str("os")=="Windows"}
        val how=if(win)"在 Windows 屏间中点「供平板发现」，再选择快速关联。也可以打开电脑蓝牙设置后按名称选择。" else "打开电脑的蓝牙设置，让 Android 在附近查找它。"
        AlertDialog(onDismissRequest={selected=""},title={Text("关联 "+v.nameOf(id))},
            text={Text(how+" 在系统窗口确认是你的电脑。蓝牙仅用于系统识别，不会授予控制权限。")},
            confirmButton={TextButton(onClick={selected="";service.associate(id,win)}){Text(if(win)"快速关联" else "按名称选择")}},
            dismissButton={
                if(win)TextButton(onClick={selected="";service.associate(id,false)}){Text("按名称选择")}
                TextButton(onClick={selected=""}){Text("取消")}
            })
    }
}
