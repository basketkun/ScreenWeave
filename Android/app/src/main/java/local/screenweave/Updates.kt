package local.screenweave

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.content.FileProvider
import kotlinx.coroutines.*
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.OutputStream
import java.net.URL
import java.security.MessageDigest
import javax.net.ssl.HttpsURLConnection

/** The shared core authenticates the release and selects the asset. Neither
 * a discovery peer nor a transport mirror can supply a URL or signing key. */
internal object Updates {
    private const val DAY=86_400_000L
    private const val APK="application/vnd.android.package-archive"
    private const val PREFS="software-updates"
    private fun prefs(c:Context)=c.getSharedPreferences(PREFS,Context.MODE_PRIVATE)
    private fun now()=System.currentTimeMillis()
    private val scope=CoroutineScope(Dispatchers.Main.immediate+SupervisorJob())
    var open by mutableStateOf(false)
    var busy by mutableStateOf(false)
        private set
    private var release by mutableStateOf<J?>(null)
    private var status by mutableStateOf("")
    private var local by mutableStateOf<File?>(null)
    private var auto by mutableStateOf(true)
    private var fast by mutableStateOf(false)
    private var loaded=false
    private var snoozed by mutableStateOf("")
    private var waitingSettings=false
    val available get()=release?.bool("available")==true
    val prompt get()=available&&release?.str("tag")!=snoozed
    private val platform get()=if(BuildConfig.TELEVISION)"tv" else "android"
    private fun load(c:Context){
        if(loaded)return
        val p=prefs(c)
        fast=p.getBoolean("fast",false)
        auto=p.getBoolean("auto",true)
        snoozed=p.getString("later","").orEmpty()
        loaded=true
    }
    fun onOpen(a:MainActivity){
        load(a)
        val last=prefs(a).getLong("last",0)
        if(auto && !busy && (now()-last !in 0 until DAY))check(a.applicationContext,false)
    }
    fun show(a:MainActivity){
        load(a);open=true
    }
    private fun core(speed:Boolean,feed:String?=null):J{
        val query=obj("op" to "update_feed","platform" to platform,"accelerated" to speed,"current" to BuildConfig.VERSION_CODE)
        if(feed!=null)query.put("feed",feed)
        val r=J(Native.call(0,query.toString()))
        check(!r.has("error"))
        return r
    }
    private fun fetch(url:String,limit:Long,out:OutputStream,digest:MessageDigest?=null):Long{
        val connection=URL(url).openConnection() as HttpsURLConnection
        try{
            connection.connectTimeout=5000
            connection.readTimeout=if(digest==null)6500 else 18000
            connection.useCaches=false
            connection.setRequestProperty("Accept-Encoding","identity")
            connection.setRequestProperty("User-Agent","ScreenWeave-Updater")
            check(connection.responseCode==200 && connection.url.protocol=="https")
            val length=connection.contentLengthLong
            require(length<=limit && (digest==null || length<0 || length==limit))
            var total=0L
            connection.inputStream.use{stream->
                val buf=ByteArray(32768)
                while(true){
                    val n=stream.read(buf)
                    if(n<0)break
                    total+=n
                    require(total<=limit)
                    digest?.update(buf,0,n)
                    out.write(buf,0,n)
                }
            }
            return total
        }finally{connection.disconnect()}
    }
    private fun check(c:Context,manual:Boolean){
        if(busy)return
        val speed=fast
        busy=true
        if(manual)status="正在检查…"
        prefs(c).edit().putLong("last",now()).apply()
        scope.launch{
            try{
                val found=withContext(Dispatchers.IO){
                    core(speed).strings("urls").firstNotNullOfOrNull{url->
                        runCatching{
                            val sink=ByteArrayOutputStream()
                            fetch(url,16384,sink)
                            core(speed,sink.toString("UTF-8"))
                        }.getOrNull()
                    }
                }
                if(found!=null){
                    if(found.child("file").str("sha256")!=release?.child("file")?.str("sha256"))local=null
                    release=found
                    status=if(available)"" else "已是最新版本"
                }else if(manual)status=if(speed)"两条加速线路均未取得有效更新，请稍后再试" else "暂时无法检查，可切换到国内加速"
            }finally{busy=false}
        }
    }
    @Suppress("DEPRECATION")
    private fun validApk(c:Context,file:File,build:Int):Boolean{
        val pm=c.packageManager
        val candidate=pm.getPackageArchiveInfo(file.absolutePath,PackageManager.GET_SIGNATURES)?:return false
        val installed=pm.getPackageInfo(c.packageName,PackageManager.GET_SIGNATURES)
        val signatures=installed.signatures
        return candidate.packageName==c.packageName && candidate.versionCode==build &&
            build>installed.versionCode && signatures?.isNotEmpty()==true &&
            candidate.signatures?.toSet()==signatures.toSet()
    }
    private fun download(c:Context){
        val r=release?:return
        if(!available||busy)return
        val asset=r.child("file")
        val size=asset.optLong("size")
        busy=true;status="正在下载并校验…"
        scope.launch{
            try{
                local=withContext(Dispatchers.IO){
                    val folder=File(c.cacheDir,"update")
                    if(!folder.isDirectory && !folder.mkdirs())return@withContext null
                    val temp=File(folder,"package.part")
                    val apk=File(folder,"ScreenWeave.apk")
                    r.strings("urls").firstNotNullOfOrNull{url->
                        try{
                            val hash=MessageDigest.getInstance("SHA-256")
                            val actual=temp.outputStream().buffered().use{fetch(url,size,it,hash)}
                            check(actual==size && hash.digest().joinToString(""){"%02x".format(it)}==asset.str("sha256"))
                            check(temp.renameTo(apk))
                            check(validApk(c,apk,asset.num("build")))
                            apk
                        }catch(_:Exception){apk.delete();null}
                        finally{temp.delete()}
                    }
                }
                status=if(local!=null)"已验证安装包，安装时由系统确认" else "下载或校验未通过，请重试或切换线路"
            }finally{busy=false}
        }
    }
    private fun install(a:MainActivity){
        val file=local?:return
        if(!file.isFile){local=null;status="下载已失效，请重新下载";return}
        if(Build.VERSION.SDK_INT>=26&&!a.packageManager.canRequestPackageInstalls()){
            waitingSettings=true
            status="允许屏间安装本次更新后，请返回继续"
            runCatching{a.startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,Uri.parse("package:"+a.packageName)))}
                .onFailure{waitingSettings=false;status="此设备不支持应用内安装，请到发布页下载"}
            return
        }
        runCatching{
            val uri=FileProvider.getUriForFile(a,a.packageName+".files",file)
            a.startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri,APK)
                .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
        }.onFailure{status="无法打开系统安装器，可在电脑上下载新版"}
    }
    fun onResume(a:MainActivity){
        if(!waitingSettings)return
        waitingSettings=false
        if(open && Build.VERSION.SDK_INT>=26 && a.packageManager.canRequestPackageInstalls())install(a)
    }
    @Composable fun Panel(a:MainActivity){
        if(!open)return
        fun close(){
            if(available){snoozed=release!!.str("tag");prefs(a).edit().putString("later",snoozed).apply()}
            waitingSettings=false;open=false
        }
        AlertDialog(onDismissRequest=::close,
            title={Text(if(available)"发现新版 "+release!!.str("tag") else "软件更新",fontSize=21.sp)},
            text={
                Column(Modifier.verticalScroll(rememberScrollState()),verticalArrangement=Arrangement.spacedBy(8.dp)){
                    Text("屏间 "+BuildConfig.VERSION_NAME+" · "+(if(BuildConfig.TELEVISION)"电视版" else "安卓版")+" "+BuildConfig.VERSION_CODE)
                    if(available)Text(release!!.str("notes"))
                    if(status.isNotEmpty())Text(status,color=colors.primary)
                    if(busy)LinearProgressIndicator(Modifier.fillMaxWidth())
                    Row(verticalAlignment=Alignment.CenterVertically){
                        Text("国内加速",Modifier.weight(1f))
                        Switch(fast,{value->
                            if(busy)return@Switch
                            fast=value;prefs(a).edit().putBoolean("fast",value).apply()
                            status="";release=null;local=null
                            check(a.applicationContext,true)
                        },enabled=!busy)
                    }
                    Text(if(fast)"通过 gh-proxy.com、ghproxy.net 依次尝试，校验发布签名和文件。" else "从 GitHub 直连。无法连接时可开启国内加速。",fontSize=13.sp,lineHeight=19.sp)
                    Row(verticalAlignment=Alignment.CenterVertically){
                        Text("自动检查更新",Modifier.weight(1f))
                        Switch(auto,{auto=it;prefs(a).edit().putBoolean("auto",it).apply()})
                    }
                }
            },confirmButton={
                Button(enabled=!busy,onClick={
                    when{local!=null->install(a);available->download(a.applicationContext);else->check(a.applicationContext,true)}
                }){Text(when{local!=null->"继续安装";available->"下载更新";else->"检查更新"})}
            },dismissButton={TextButton(onClick=::close){Text(if(available)"稍后" else "关闭")}})
    }
}
