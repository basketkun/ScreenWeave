package local.screenweave

import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.PersistableBundle
import androidx.core.content.FileProvider
import org.json.JSONArray
import java.io.File
import java.util.UUID

internal class Board(private val service:DeskService){
    private val clipboard=service.getSystemService(ClipboardManager::class.java)
    private val marker="local.screenweave.origin"
    private var version=0
    private fun timestamp(d:ClipDescription?):Long?=if(Build.VERSION.SDK_INT>=26)d?.timestamp else null
    private data class ImageStart(val id:String,val peer:String,val epoch:String,val focused:Boolean,val stamp:Long?,val sensitive:Boolean)
    private var incomingImage:ImageStart?=null
    private fun description()=if(Hub.focused)runCatching{clipboard.primaryClipDescription}.getOrNull() else null
    private fun sensitive(desc:ClipDescription?)=desc?.extras?.getBoolean("android.content.extra.IS_SENSITIVE",false)==true
    fun beginImage(e:J){
        version++
        val d=description()
        incomingImage=ImageStart(e.str("id"),e.str("from"),e.str("epoch"),Hub.focused,timestamp(d),sensitive(d))
    }
    fun offerFiles(){version++;incomingImage=null}
    private var deferredRead:J?=null
    private val staging=mutableMapOf<String,File>()
    fun onFocus(){
        val e=deferredRead?:return
        deferredRead=null
        if(Hub.focused&&service===Hub.active)read(e)
    }
    fun cancelDeferred(){deferredRead=null}
    fun prune(v:J){
        if(staging.isEmpty())return
        val ids=v.rows("transfers").map{it.str("id")}.toSet()
        val gone=staging.keys.filter{it !in ids}
        for(id in gone)staging.remove(id)?.let{f->service.files.execute{f.deleteRecursively()}}
    }
    private var enabledAt=Long.MAX_VALUE
    private var session=""
    private val exported=mutableMapOf<String,Long>()
    fun updateSession(v:J){
        val p=v.prefs()
        val online=v.bool("active")&&p.bool("clipboard")&&v.rows("devices").any{it.bool("ready")}
        val next=if(online)v.map().str("epoch")+listOf("text","image","files","manual_text").joinToString{p.bool(it).toString()} else ""
        if(session!=next){session=next;enabledAt=if(online)System.currentTimeMillis() else Long.MAX_VALUE;exported.clear();invalidate()}
    }
    private val preferences=service.getSharedPreferences("sw-inbox",Context.MODE_PRIVATE)
    init {
        service.files.execute{
            val expired=System.currentTimeMillis()-86400000
            for(cache in listOf(File(service.cacheDir,"send"),File(service.filesDir,"desk/images"))){
                cache.listFiles()?.filter{it.lastModified()<expired}?.forEach{it.deleteRecursively()}
            }
        }
    }
    fun invalidate(){version++;incomingImage=null;cancelDeferred()}
    fun inbox():String=preferences.getString("folder",null)?:""
    fun setInbox(uri:Uri){preferences.edit().putString("folder",uri.toString()).apply();Hub.note("已更新接收文件夹")}
    fun confirmFile(e:J){
        val stamp=if(Hub.focused)runCatching{timestamp(clipboard.primaryClipDescription)}.getOrNull() else null
        Hub.action("confirm_file","id" to e.str("id"),"stamp" to stamp)
        if(stamp==null)Hub.note("系统仅允许前台确认剪贴板。请保持屏间打开后重新发送，或使用文件传输。")
    }
    fun read(e:J){
        val manual=e.bool("manual")
        if(e.str("epoch")!=Hub.state.map().str("epoch")||!Hub.state.bool("active")||!Hub.state.prefs().bool("clipboard"))return
        if(!Hub.focused){
            // A Compose popup briefly owns window focus. Only resume this
            // explicit action when the very same activity regains it.
            if(manual&&Hub.activity?.isFinishing==false){
                deferredRead=e
                Hub.main.postDelayed({
                    if(deferredRead===e){
                        deferredRead=null;Hub.note("请回到屏间窗口发送剪贴板")
                    }
                },900)
            }
            return
        }
        try{
            val desc=clipboard.primaryClipDescription?:run{if(manual)Hub.note("当前剪贴板为空或系统不允许读取");return}
            if(desc.extras?.getBoolean("android.content.extra.IS_SENSITIVE",false)==true ||
                (Build.VERSION.SDK_INT>=33 && desc.extras?.getBoolean(ClipDescription.EXTRA_IS_SENSITIVE,false)==true)){if(manual)Hub.note("已跳过系统标记的敏感内容");return}
            val stamp=timestamp(desc)
            if(!manual&&(stamp==null||desc.extras?.getBoolean(marker,false)==true||stamp<=enabledAt||exported[e.str("to")]==stamp))return
            val allow=e.strings("allow")
            if(!manual&&"text" !in allow&&!desc.hasMimeType("image/*")&&!desc.hasMimeType("application/*")&&!desc.hasMimeType("text/uri-list"))return
            val clip=clipboard.primaryClip?:return
            val uris=(0 until clip.itemCount).mapNotNull{clip.getItemAt(it).uri}.filter{it.scheme=="content"}
            if(uris.isNotEmpty()){
                val type=if(uris.size==1&&desc.hasMimeType("image/*"))"image"else"files"
                if(type in allow){if(stamp!=null)exported[e.str("to")]=stamp;stage(e.str("to"),uris,type,e.str("epoch"),manual,stamp)}
                else if(manual)Hub.note("对方没有允许此类内容")
            }else if("text" in allow){
                val text=clip.getItemAt(0).text?.toString()?:return
                if(stamp!=null)exported[e.str("to")]=stamp
                Hub.action("share","to" to e.str("to"),"manual" to manual,"type" to "text","text" to text,"epoch" to e.str("epoch"))
            }
        }catch(_:Exception){if(manual)Hub.note("系统未允许读取这项内容")}
    }
    fun receive(e:J){
        val image=e.str("kind")=="clip_image"
        // Without timestamps an asynchronous clipboard delivery cannot safely
        // distinguish a newer local copy. Keep explicit file transfer available.
        if(Build.VERSION.SDK_INT<26){
            if(image)File(e.str("path")).delete()
            incomingImage=null
            Hub.note("当前系统不支持自动剪贴板同步，可使用文件传输")
            return
        }
        val file=if(image)File(e.str("path")) else null
        val earlier=incomingImage
        if(image&&(earlier==null||earlier.id!=e.str("id")||earlier.peer!=e.str("from")||earlier.epoch!=e.str("epoch"))){
            file?.delete();return
        }
        incomingImage=null
        val rev=++version
        val desc=description()
        if(sensitive(desc)||image&&earlier?.sensitive==true){
            file?.delete();Hub.note("已保留本机的受保护内容");return
        }
        val focused=if(image)earlier!!.focused else Hub.focused
        val start=if(image)earlier!!.stamp else timestamp(desc)
        Hub.main.postDelayed({
            var published=false
            try{
                val cfg=Hub.state
                if(service!==Hub.active||version!=rev||cfg.bool("screen_off")||!cfg.bool("active")||cfg.map().str("epoch")!=e.str("epoch")||!cfg.prefs().bool("clipboard"))return@postDelayed
                if(!cfg.rows("devices").any{it.str("id")==e.str("from")&&it.bool("ready")})return@postDelayed
                val current=description()
                if(focused!=Hub.focused||focused&&(timestamp(current)!=start||sensitive(current))){Hub.note("已保留刚复制的本机内容");return@postDelayed}
                val data=if(file!=null){
                    if(!cfg.prefs().bool("image"))return@postDelayed
                    val uri=FileProvider.getUriForFile(service,"local.screenweave.files",file)
                    ClipData.newUri(service.contentResolver,"屏间图片",uri)
                }else{
                    val text=e.str("text")
                    if(!cfg.prefs().bool("text")||(!e.bool("manual")&&cfg.prefs().bool("manual_text"))||text.isBlank())return@postDelayed
                    if(Hub.focused && clipboard.primaryClip?.getItemAt(0)?.text?.toString()==text)return@postDelayed
                    ClipData.newPlainText("屏间",text)
                }
                data.description.extras=PersistableBundle().apply{putBoolean(marker,true)}
                clipboard.setPrimaryClip(data)
                published=true
            }catch(_:Exception){Hub.note("此应用或系统不允许更新剪贴板")}
            finally{if(!published)file?.delete()}
        },135)
    }
    fun accept(id:String,kind:String,autoTicket:String?=null){
        val initial=Hub.handle
        val destination=inbox().takeIf{it.isNotBlank()}?.let(Uri::parse)
        service.files.execute{
            if(Hub.handle!=initial)return@execute
            val batch=destination?.let{DocumentBatch(service.applicationContext,it)}
            val req=obj("op" to "receive","id" to id,"type" to kind)
            if(autoTicket!=null)req.put("auto_ticket",autoTicket)
            val result=runCatching{J(Native.documents(initial,req.toString(),batch))}
            Hub.main.post{
                if(Hub.handle!=initial)return@post
                result.getOrNull()?.str("error")?.takeIf{it.isNotBlank()}?.let(Hub::note)
                if(result.isFailure)Hub.note("无法接收，请检查文件夹授权")
                Hub.refresh()
            }
        }
    }

    fun stage(to:String,uris:List<Uri>,kind:String,epoch:String,manual:Boolean,stamp:Long?=null,tree:Boolean=false){
        if(uris.size !in 1..128){Hub.note("一次可发送 1 到 128 项");return}
        if(kind!="image"){
            val initial=Hub.handle
            Hub.note(if(tree)"正在读取文件夹清单" else "正在读取文件信息")
            service.files.execute{
                val result=runCatching{
                    val batch=DocumentBatch(service.applicationContext)
                    fun active()=!Thread.currentThread().isInterrupted&&initial==Hub.handle&&Hub.state.bool("active")&&Hub.state.map().str("epoch")==epoch
                    val roots=batch.prepare(uris,tree,::active)
                    check(active())
                    val req=obj("op" to "share","to" to to,"epoch" to epoch,"type" to kind,"manual" to manual,"stamp" to stamp,"roots" to roots)
                    J(Native.documents(initial,req.toString(),batch))
                }
                Hub.main.post{
                    if(Hub.handle!=initial)return@post
                    val status=result.getOrNull()
                    if(status==null)Hub.note("无法完整读取，请选择已下载、可访问的文件或文件夹")
                    else if(status.has("error"))Hub.note(status.str("error"))
                    else if(manual)Hub.note(if(kind=="inbox")"等待对方接收" else "已通知对方接收")
                    Hub.refresh()
                }
            }
            return
        }
        // Clipboard image conversion has to produce a PNG. Documents above
        // never enter this conversion or create a file in the image cache.
        val folder=File(service.cacheDir,"send/"+UUID.randomUUID())
        val initial=Hub.handle
        Hub.note("正在准备 "+uris.size+" 个文件")
        service.files.execute{
            try{
                val paths=uris.mapIndexed{i,u->
                    require(u.scheme=="content")
                    val dir=File(folder,i.toString());require(dir.mkdirs())
                    val file=File(dir,"图片.png")
                    service.contentResolver.openInputStream(u)!!.use{input->
                        file.outputStream().use{out->
                            val data=input.readNBytesCompat(32*1024*1024)
                            val opts=android.graphics.BitmapFactory.Options().apply{inJustDecodeBounds=true}
                            android.graphics.BitmapFactory.decodeByteArray(data,0,data.size,opts)
                            require(opts.outWidth.toLong()*opts.outHeight in 1..32000000)
                            if(opts.outMimeType=="image/png"){
                                out.write(data)
                            }else{
                                val bitmap=if(Build.VERSION.SDK_INT>=28){
                                    val src=android.graphics.ImageDecoder.createSource(java.nio.ByteBuffer.wrap(data))
                                    android.graphics.ImageDecoder.decodeBitmap(src){decoder,_,_->decoder.allocator=android.graphics.ImageDecoder.ALLOCATOR_SOFTWARE}
                                }else requireNotNull(android.graphics.BitmapFactory.decodeByteArray(data,0,data.size))
                                try{check(bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG,100,out))}finally{bitmap.recycle()}
                            }
                        }
                    }
                    file.absolutePath
                }
                Hub.main.post{
                    if(service!==Hub.active||Hub.handle!=initial){folder.deleteRecursively();return@post}
                    val r=Hub.send(obj("op" to "share","to" to to,"epoch" to epoch,"type" to kind,"manual" to manual,"paths" to JSONArray(paths),"stamp" to stamp))
                    if(r.has("error")){Hub.note(r.str("error"));service.files.execute{folder.deleteRecursively()}}
                    else {
                        if(r.str("transfer").isNotBlank())staging[r.str("transfer")]=folder
                        Hub.note("已通知对方接收")
                    }
                    Hub.refresh()
                }
            }catch(_:Throwable){folder.deleteRecursively();Hub.note("无法读取所选文件，请检查授权或可用空间")}
        }
    }
    private fun java.io.InputStream.readNBytesCompat(limit:Int):ByteArray{
        val out=java.io.ByteArrayOutputStream();val buf=ByteArray(65536)
        while(true){val n=read(buf);if(n<0)break;require(out.size()+n<=limit);out.write(buf,0,n)}
        return out.toByteArray()
    }
}
