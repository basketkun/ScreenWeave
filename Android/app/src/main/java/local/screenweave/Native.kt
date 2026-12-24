package local.screenweave

import android.content.Context
import android.graphics.Point
import android.hardware.display.DisplayManager
import android.os.Build
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import android.view.Display
import android.view.Surface
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import org.json.JSONArray
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

internal object Native {
    init { System.loadLibrary("screenweave") }
    @JvmStatic external fun call(handle: Long, request: String): String
    @JvmStatic external fun documents(handle: Long, request: String, batch: DocumentBatch?): String
    @JvmStatic external fun waitEvent(handle: Long, ms: Int): String?
    @JvmStatic external fun input(handle: Long, kind: Int, x: Double, y: Double, dx: Double, dy: Double, code: Int, down: Int): Int
}
internal typealias J = JSONObject
internal fun obj(vararg entries: Pair<String,Any?>): J = J().apply { entries.forEach { put(it.first,it.second) } }
internal fun J.str(k:String):String = optString(k,"")
internal fun J.bool(k:String):Boolean = optBoolean(k,false)
internal fun J.num(k:String):Int = optInt(k,0)
internal fun J.child(k:String):J = optJSONObject(k)?:J()
internal fun J.rows(k:String):List<J> = optJSONArray(k)?.let { a -> (0 until a.length()).mapNotNull { a.optJSONObject(it) } } ?: emptyList()
internal fun J.strings(k:String):List<String> = optJSONArray(k)?.let { a -> (0 until a.length()).map { a.optString(it) } } ?: emptyList()
internal fun J.waitingFiles()=rows("transfers").count{
    it.str("direction")=="in" && !it.bool("started") && !it.bool("auto_accepting") && it.str("type")=="inbox"
}
internal fun J.map()=child("layout")
internal fun J.prefs()=child("prefs")
internal fun J.devices():List<J> = listOf(obj("id" to str("id"),"name" to str("name"),"os" to "Android","online" to true,"info" to obj("displays" to rows("displays").let(::JSONArray)))) + rows("devices")
internal fun J.nameOf(id:String)=devices().firstOrNull{it.str("id")==id}?.str("name")?:"离线设备"
internal fun J.deviceInfo(id:String)=devices().firstOrNull{it.str("id")==id}?.child("info")?:J()

internal object Credentials {
    private const val alias="screenweave-identity-v1"
    fun load(context:Context):String {
        val prefs=context.getSharedPreferences("sw-device",Context.MODE_PRIVATE)
        val ks=KeyStore.getInstance("AndroidKeyStore").apply{load(null)}
        val cipher=Cipher.getInstance("AES/GCM/NoPadding")
        val blob=prefs.getString("device",null)
        if(blob!=null){
            val k=ks.getKey(alias,null) as SecretKey
            val data=Base64.decode(blob,Base64.NO_WRAP)
            cipher.init(Cipher.DECRYPT_MODE,k,GCMParameterSpec(128,data,0,12))
            return String(cipher.doFinal(data,12,data.size-12),Charsets.UTF_8)
        }
        val key=KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,"AndroidKeyStore").run {
            init(KeyGenParameterSpec.Builder(alias,KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
            generateKey()
        }
        cipher.init(Cipher.ENCRYPT_MODE,key)
        val identity=J(Native.call(0,obj("op" to "identity").toString())).str("identity")
        require(identity.isNotEmpty())
        check(prefs.edit().putString("device",Base64.encodeToString(cipher.iv+cipher.doFinal(identity.toByteArray()),Base64.NO_WRAP)).commit())
        return identity
    }
}

internal object Displays {
    data class External(val id:String,val name:String,val mode:String,val extended:Boolean)
    var external by mutableStateOf<List<External>>(emptyList())
        private set
    fun setMode(context:Context,id:String,mode:String){
        val editor=context.getSharedPreferences("sw-displays",Context.MODE_PRIVATE).edit()
        if(mode=="auto")editor.remove(id)else editor.putString(id,mode)
        editor.apply()
        Hub.active?.report()
    }
    private var targets:Map<String,Int> = mapOf("builtin" to Display.DEFAULT_DISPLAY)
    var generation=0L
        private set
    fun idOf(tag:String):Int?=targets[tag]

    // Android's numeric display ID can change on every reconnection. Use the
    // product signature when unique, reserving IDs for ambiguous duplicates.
    private fun panelTag(d:Display):String {
        if(d.displayId==Display.DEFAULT_DISPLAY)return "builtin"
        val product=if(Build.VERSION.SDK_INT>=31) d.deviceProductInfo?.let{
            it.manufacturerPnpId+"/"+it.productId
        } else null
        val modes=d.supportedModes.map{it.physicalWidth.toString()+"x"+it.physicalHeight}.distinct().sorted()
        val identity=(product?:d.name)+"/"+modes.joinToString(",")
        val hash=java.security.MessageDigest.getInstance("SHA-256").digest(identity.toByteArray())
        return "external-"+Base64.encodeToString(hash,0,12,Base64.NO_PADDING or Base64.URL_SAFE or Base64.NO_WRAP)
    }
    @Suppress("DEPRECATION")
    fun read(context:Context):JSONArray {
        val manager=context.getSystemService(DisplayManager::class.java)
        val displays=manager.displays.filter { it.isValid && (it.displayId==Display.DEFAULT_DISPLAY || (it.flags and Display.FLAG_PRESENTATION)!=0 && (it.flags and Display.FLAG_PRIVATE)==0) }
        val result=JSONArray()
        val next=mutableMapOf<String,Int>()
        val identities=displays.associateWith(::panelTag)
        val topology=Topology.bounds(manager)
        val prefs=context.getSharedPreferences("sw-displays",Context.MODE_PRIVATE)
        val extras=mutableListOf<External>()
        val mirrorNames=JSONArray()
        val selected=linkedMapOf<Display,Point>()
        val labels=mutableMapOf<Int,Pair<String,Boolean>>()
        for (d in displays.sortedBy{it.displayId}){
            val size=Point();d.getRealSize(size)
            if(size.x<64||size.y<64)continue
            val identity=identities.getValue(d)
            val duplicate=identities.values.count{it==identity}>1
            val tag=if(duplicate)identity+"-"+d.displayId else identity
            if(d.displayId!=Display.DEFAULT_DISPLAY){
                val mode=prefs.getString(tag,"auto")?:"auto"
                val separate=when(mode){
                    "mirror"->false
                    "extend"->true
                    else->Display.DEFAULT_DISPLAY !in topology || d.displayId in topology
                }
                extras.add(External(tag,d.name,mode,separate))
                if(!separate){mirrorNames.put(d.name);continue}
            }
            labels[d.displayId]=tag to duplicate
            selected[d]=size
        }
        external=extras
        val origins=Topology.origins(topology,selected.entries.associate{it.key.displayId to it.value})
        for((d,size)in selected){
            val density=context.createDisplayContext(d).resources.displayMetrics.density
            val degrees=when(d.rotation){Surface.ROTATION_90->90;Surface.ROTATION_180->180;Surface.ROTATION_270->270;else->0}
            val primary=d.displayId==Display.DEFAULT_DISPLAY
            val (tag,duplicate)=labels.getValue(d.displayId)
            val pos=origins[d.displayId]?:continue
            next[tag]=d.displayId
            result.put(obj("id" to tag,"name" to if(primary)"内置屏幕" else d.name,"x" to pos.x,"y" to pos.y,"w" to size.x,"h" to size.y,
                "pixels_w" to size.x,"pixels_h" to size.y,"scale" to density,"rotation" to degrees,"primary" to primary,"mirrors" to if(primary)mirrorNames else JSONArray(),
                "ambiguous" to duplicate))
        }
        if(targets!=next){targets=next;generation++}
        return result
    }
}
