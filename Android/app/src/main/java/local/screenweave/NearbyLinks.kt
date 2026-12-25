package local.screenweave

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.*
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.wifi.WifiManager
import android.os.Build
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.util.UUID
import kotlin.concurrent.thread

/** Lifetimes belong to the foreground sharing service, never to a saved
 * Activity. No Bluetooth hardware identifiers or network credentials on disk. */
@SuppressLint("MissingPermission")
internal object NearbyLinks {
    private val service = UUID.fromString("128c5d96-21d2-482f-8762-6b3d121db713")
    var hotspot by mutableStateOf("")
        private set
    var starting by mutableStateOf(false)
        private set
    var note by mutableStateOf("")
        private set
    var paired by mutableStateOf<List<Pair<String,BluetoothDevice>>>(emptyList())
        private set
    var radio by mutableStateOf("")
        private set
    private var ap:WifiManager.LocalOnlyHotspotReservation?=null
    private var apGeneration=0
    private var generation=0
    private var waiting:BluetoothServerSocket?=null
    private var remote:BluetoothSocket?=null
    private var local:Socket?=null
    private var instance=""

    @android.annotation.TargetApi(26)
    fun startHotspot(context:Context) {
        if(ap!=null||starting)return
        val wifi=context.applicationContext.getSystemService(WifiManager::class.java)?:return
        val n=++apGeneration
        starting=true; note=""
        val callback=object:WifiManager.LocalOnlyHotspotCallback(){
            @Suppress("DEPRECATION")
            override fun onStarted(reservation:WifiManager.LocalOnlyHotspotReservation) {
                if(n!=apGeneration||Hub.handle==0L){reservation.close();return}
                starting=false
                ap=reservation
                val ssid=if(Build.VERSION.SDK_INT>=30)reservation.softApConfiguration.ssid else reservation.wifiConfiguration?.SSID
                val password=if(Build.VERSION.SDK_INT>=30)reservation.softApConfiguration.passphrase else reservation.wifiConfiguration?.preSharedKey
                if(ssid.isNullOrBlank()||password.isNullOrEmpty()){
                    stopHotspot();note="系统未提供连接信息，请改用系统热点";return
                }
                hotspot="网络  "+ssid+"\n密码  "+password
                Hub.action("network_changed")
                Hub.main.postDelayed({if(n==apGeneration) Hub.refresh()},1500)
            }
            override fun onStopped(){if(n==apGeneration){ap=null;hotspot="";starting=false;Hub.refresh()}}
            override fun onFailed(reason:Int){if(n==apGeneration){
                starting=false
                note=when(reason){
                    ERROR_NO_CHANNEL->"没有空闲信道，可改用蓝牙直连"
                    ERROR_INCOMPATIBLE_MODE->"当前 Wi-Fi 模式不支持本地热点，请使用系统热点或蓝牙"
                    else->"系统无法开启本地热点，请查看附近设备、定位或热点设置"
                }
            }}
        }
        runCatching{wifi.startLocalOnlyHotspot(callback,Hub.main)}.onFailure{
            starting=false;note="系统暂不允许开启本地热点。请检查无线权限或使用系统热点。"
        }
    }
    fun stopHotspot(){
        ++apGeneration;starting=false;hotspot=""
        if(Build.VERSION.SDK_INT>=26)runCatching{ap?.close()};ap=null
        if(Hub.handle!=0L)Hub.action("network_changed")
    }
    private fun adapter(context:Context):BluetoothAdapter? {
        val a=context.getSystemService(BluetoothManager::class.java)?.adapter
        if(a==null||!a.isEnabled){note="请先在系统设置中打开蓝牙";return null}
        return a
    }
    fun list(context:Context) {
        note="";paired=emptyList()
        runCatching{
            val a=adapter(context)?:return
            paired=a.bondedDevices.map{(it.name?:"已配对设备") to it}.sortedBy{it.first}
            if(paired.isEmpty())note="请先在系统蓝牙设置中配对两台设备"
        }.onFailure{note="无法读取已配对设备，请检查附近设备权限"}
    }
    fun listen(context:Context) {
        runCatching{
            val a=adapter(context)?:return
            stopRadio()
            val n=++generation
            note="";radio="正在等待另一台设备连接 · 90 秒"
            val server=a.listenUsingRfcommWithServiceRecord("ScreenWeave",service)
            waiting=server
            thread(name="sw-bt-accept",isDaemon=true){
                val client=runCatching{server.accept(90000)}.getOrNull()
                runCatching{server.close()}
                Hub.main.post{
                    if(n!=generation){runCatching{client?.close()};return@post}
                    waiting=null
                    if(client==null||runCatching{client.remoteDevice.bondState!=BluetoothDevice.BOND_BONDED}.getOrDefault(true)){
                        runCatching{client?.close()};stopRadio();note="未连接。请先在系统中完成蓝牙配对，再试一次。"
                    }else attach(n,client,false)
                }
            }
        }.onFailure{stopRadio();note="无法等待蓝牙连接，请检查系统蓝牙权限"}
    }
    fun connect(device:BluetoothDevice){
        stopRadio()
        val n=++generation
        note="";radio="正在连接…"
        runCatching {
            val client=device.createRfcommSocketToServiceRecord(service)
            remote=client
            Hub.main.postDelayed({if(n==generation && instance.isEmpty()){stopRadio();note="连接超时，请在对端选择等待连接"}},22000)
            thread(name="sw-bt-connect",isDaemon=true){
                val ok=runCatching{client.connect()}.isSuccess
                Hub.main.post{
                    if(n!=generation){runCatching{client.close()};return@post}
                    if(ok)attach(n,client,true) else {stopRadio();note="蓝牙连接失败，请确认对方正在等待连接"}
                }
            }
        }.onFailure{stopRadio();note="系统蓝牙不可用或没有权限"}
    }
    private fun attach(n:Int,client:BluetoothSocket,dial:Boolean){
        remote=client
        val info=Hub.send(obj("op" to "bt_open","dial" to dial))
        if(!info.bool("ok")){stopRadio();note=info.str("error");return}
        instance=info.str("instance")
        val pipe=Socket();local=pipe;radio="通道已连接，请完成屏间配对"
        fun done()=Hub.main.post{if(n==generation){stopRadio();note="蓝牙连接已结束"}}
        thread(name="sw-bt-stream",isDaemon=true){
            runCatching{
                pipe.tcpNoDelay=true
                pipe.connect(InetSocketAddress(InetAddress.getByName("127.0.0.1"),info.num("port")),4000)
                val output=pipe.getOutputStream()
                output.write(info.str("ticket").toByteArray(Charsets.US_ASCII))
                thread(name="sw-bt-write",isDaemon=true){
                    runCatching{pipe.getInputStream().copyTo(client.outputStream,2048)}
                    done()
                }
                client.inputStream.copyTo(output,2048)
            }
            done()
        }
    }
    fun stopRadio(){
        ++generation
        runCatching{waiting?.close()};waiting=null
        runCatching{remote?.close()};remote=null
        runCatching{local?.close()};local=null
        if(instance.isNotEmpty())Hub.send(obj("op" to "bt_close","instance" to instance))
        instance="";radio="";paired=emptyList()
    }
    fun dismiss(){
        paired=emptyList();note=""
        if(!Hub.state.rows("devices").any{it.bool("bluetooth")&&it.bool("online")})stopRadio()
    }
    fun shutdown(){stopRadio();stopHotspot()}
}

@Composable internal fun NearbyOptions(a:MainActivity,v:J) {
    val links=NearbyLinks
    var pending by remember{mutableStateOf("")}
    var section by remember{mutableStateOf(if(links.radio.isNotEmpty())"bt" else if(links.hotspot.isNotEmpty())"ap" else "")}
    var help by remember{mutableStateOf("")}
    fun run(which:String) {
        if(which=="hotspot"&&Build.VERSION.SDK_INT>=26)links.startHotspot(a)
        else if(which=="wait") links.listen(a) else links.list(a)
    }
    val ask=rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()){ grants->
        if(grants.values.all{it}&&grants.isNotEmpty()) run(pending)
        else help="未获得权限，请在系统设置中允许附近设备或定位权限。"
    }
    fun request(which:String){
        val required=when {
            which=="hotspot"&&Build.VERSION.SDK_INT>=33->arrayOf(Manifest.permission.NEARBY_WIFI_DEVICES)
            which=="hotspot"->arrayOf(Manifest.permission.ACCESS_FINE_LOCATION,Manifest.permission.ACCESS_COARSE_LOCATION)
            Build.VERSION.SDK_INT>=31->arrayOf(Manifest.permission.BLUETOOTH_CONNECT)
            else->emptyArray()
        }
        help=""
        if(required.all{a.checkSelfPermission(it)==PackageManager.PERMISSION_GRANTED})run(which)
        else{pending=which;ask.launch(required)}
    }
    fun settings(action:String){
        runCatching{a.startActivity(Intent(action))}.onFailure{a.startActivity(Intent(Settings.ACTION_WIRELESS_SETTINGS))}
    }
    Spacer(Modifier.height(8.dp));Rule()
    Row{
        if(Build.VERSION.SDK_INT>=26)TextButton(onClick={section=if(section=="ap")"" else "ap"}){Text("临时热点")}
        TextButton(onClick={section=if(section=="bt")"" else "bt"}){Text("蓝牙直连")}
    }
    if(section=="ap"){
        Hint("无需路由器。开启后让电脑加入下方网络，再用配对码连接。仅限局域网，不提供上网。")
        if(links.hotspot.isNotEmpty())SelectionContainer { Text(links.hotspot) }
        Row{
            if(links.hotspot.isNotEmpty()||links.starting)TextButton(onClick={links.stopHotspot()}){Text(if(links.starting)"取消开启" else "关闭热点")}
            else TextButton(onClick={request("hotspot")}){Text("开启本地热点")}
            TextButton(onClick={settings("android.settings.TETHER_SETTINGS")}){Text("系统热点")}
        }
    }
    if(section=="bt"){
        Hint("先在系统蓝牙中配对。此处一台选择等待，另一台选择已配对设备。无需切换 Wi-Fi。")
        if(links.radio.isNotEmpty()){
            Line(if(v.rows("devices").any{it.bool("bluetooth")})"蓝牙直连中" else links.radio){
                TextButton(onClick={links.stopRadio()}){Text("断开")}
            }
        }else{
            Row{
                TextButton(onClick={request("wait")}){Text("等待连接")}
                TextButton(onClick={request("list")}){Text("选择设备")}
                TextButton(onClick={settings(Settings.ACTION_BLUETOOTH_SETTINGS)}){Text("系统蓝牙")}
            }
            links.paired.forEach{(label,device)->Line(label){TextButton(onClick={links.connect(device)}){Text("连接")}}}
        }
    }
    if(help.isNotEmpty())Hint(help)
    if(links.note.isNotEmpty())Hint(links.note)
}

@Composable internal fun ArrangementPicker(v:J) {
    val profiles=v.child("profiles")
    val items=profiles.rows("items")
    val origin=profiles.str("origin")
    val id=profiles.str("active")
    val name=profiles.str("name").ifBlank{"默认排列"}
    var editor by remember(origin,id){mutableStateOf("")}
    var draft by remember(origin,id){mutableStateOf("")}
    val editable=v.bool("is_leader")
    Line("屏幕方案",v.nameOf(origin)+" 提供键鼠时自动使用"){
        Choose(name,items.map{it.str("name") to it.str("id")},editable){
            Hub.action("profile_select","origin" to origin,"id" to it)
        }
    }
    if(editable){
        Row{
            TextButton(onClick={draft="";editor="create"},enabled=items.size<16){Text("另存为")}
            TextButton(onClick={draft=name;editor="rename"}){Text("重命名")}
            TextButton(onClick={editor="delete"},enabled=items.size>1){Text("删除")}
        }
    }
    if(editor.isNotEmpty()){
        val deleting=editor=="delete"
        AlertDialog(onDismissRequest={editor=""},title={Text(when(editor){"create"->"复制当前排列";"rename"->"重命名";else->"删除「"+name+"」？"})},
            text={if(deleting)Text("删除后切回第一套方案，其他来源的排列不受影响。")
            else OutlinedTextField(draft,{draft=it.take(32)},singleLine=true,label={Text("方案名称")})},
            confirmButton={TextButton(enabled=deleting||draft.isNotBlank(),onClick={
                Hub.action("profile_"+editor,"origin" to origin,"id" to id,"name" to draft.trim());editor=""
            }){Text(if(deleting)"删除" else "保存")}},
            dismissButton={TextButton(onClick={editor=""}){Text("取消")}})
    }
}
