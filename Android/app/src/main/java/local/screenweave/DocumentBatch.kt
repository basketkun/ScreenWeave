package local.screenweave

import android.content.Context
import android.net.Uri
import android.provider.DocumentsContract
import android.provider.OpenableColumns
import androidx.documentfile.provider.DocumentFile
import org.json.JSONArray
import java.util.UUID

/**
 * Adapts LocalSend's Android read/write descriptor handoff (MainActivity.kt,
 * c9c3e3fc, Apache-2.0) to a single, cancellable ScreenWeave request.
 * Only the local batch knows content URIs. No byte copies in cacheDir.
 */
internal class DocumentBatch(private val context:Context,private val destination:Uri?=null) {
    private val resolver=context.contentResolver
    private val sources=HashMap<String,FastDocumentFile>()
    private val directories=HashMap<String,DocumentFile>()
    private val pending=LinkedHashMap<Int,DocumentFile>()
    private val target by lazy { DocumentFile.fromTreeUri(context,requireNotNull(destination))!! }

    private fun info(uri:Uri):FastDocumentFile {
        require(uri.scheme=="content")
        // The system picker returns document URIs. A share sheet can also
        // supply a FileProvider URI supporting only OpenableColumns.
        if(DocumentsContract.isDocumentUri(context,uri)) {
            return requireNotNull(FastDocumentFile.fromDocumentUri(context,uri))
        }
        return resolver.query(uri,arrayOf(OpenableColumns.DISPLAY_NAME,OpenableColumns.SIZE),null,null,null)!!.use {
            check(it.moveToFirst()&&!it.isNull(1))
            FastDocumentFile(context,"application/octet-stream",uri,it.getString(0),it.getLong(1),null)
        }
    }

    fun prepare(uris:List<Uri>,tree:Boolean,active:()->Boolean):JSONArray {
        require(uris.size in 1..128 && (!tree||uris.size==1))
        val roots=JSONArray()
        var bytesLeft=32*1024*1024
        var remaining=100_000
        fun describe(key:String,name:String,file:FastDocumentFile):J {
            require(file.isDirectory || file.isFile && file.size>=0)
            check(sources.put(key,file)==null)
            return obj("name" to name,"size" to if(file.isDirectory)null else file.size,"modified" to file.lastModified)
        }
        fun collect(index:Int,dir:FastDocumentFile,parent:String,out:JSONArray,depth:Int){
            check(active() && depth<=128)
            for(child in dir.listFiles(remaining)){
                check(active() && --remaining>=0)
                require(child.name.isNotBlank() && '/' !in child.name && '\\' !in child.name)
                val name=parent+child.name
                bytesLeft-=name.toByteArray().size
                require(bytesLeft>=0)
                out.put(describe("$index/$name",name,child))
                if(child.isDirectory)collect(index,child,"$name/",out,depth+1)
            }
        }
        uris.distinct().forEachIndexed{index,uri->
            check(active())
            val file=info(if(tree)FastDocumentFile.fromTreeUri(context,uri).uri else uri)
            check(file.isDirectory==tree)
            val root=describe(index.toString(),file.name,file)
            if(tree){
                val children=JSONArray()
                collect(index,file,"",children,0)
                root.put("children",children)
            }
            roots.put(root)
        }
        return roots
    }

    // Called on a native blocking worker. A directory check has no descriptor.
    fun open(key:String,directory:Boolean):Int=try {
        if(destination==null){
            val before=sources.getValue(key)
            val now=info(before.uri)
            check(now.isDirectory==directory && now.name==before.name &&
                (directory||now.size==before.size) && now.lastModified==before.lastModified)
            if(directory)0 else requireNotNull(resolver.openFileDescriptor(now.uri,"r")).use { it.detachFd() }
        }else{
            val root='/' !in key
            val parent=if(root)target else directories.getValue(key.substringBeforeLast('/'))
            val name=if(root)".sw-"+UUID.randomUUID()+".part" else key.substringAfterLast('/')
            val created=requireNotNull(if(directory)parent.createDirectory(name)
                else parent.createFile("application/octet-stream",name))
            if(root)pending[key.toInt()]=created else check(created.name==name)
            if(directory){directories[key]=created;0}
            else requireNotNull(resolver.openFileDescriptor(created.uri,"wt")).use { it.detachFd() }
        }
    }catch(_:Exception){-1}

    // Existing files and folders are never merged. Rename a verified root
    // in the same provider, and stop tracking it as soon as it is published.
    fun publish(names:String):Boolean=runCatching {
        val list=JSONArray(names)
        check(list.length()==pending.size)
        val occupied=target.listFiles().mapNotNull{it.name?.lowercase()}.toMutableSet()
        for(i in 0 until list.length()){
            val file=pending.getValue(i)
            val name=list.getString(i)
            val dot=if(file.isDirectory)-1 else name.lastIndexOf('.')
            val stem=if(dot>0)name.substring(0,dot) else name
            val ext=if(dot>0)name.substring(dot) else ""
            var candidate=name
            var n=0
            while(!occupied.add(candidate.lowercase())){
                check(++n<10000)
                candidate="$stem ($n)$ext"
            }
            check(file.renameTo(candidate))
            pending.remove(i)
        }
        true
    }.getOrDefault(false)

    fun discard(){
        if(pending.isEmpty())return
        val unfinished=pending.values.toList()
        pending.clear()
        cleanup.execute{unfinished.forEach{file->runCatching{file.delete()}}}
    }
    private companion object{
        val cleanup by lazy { java.util.concurrent.Executors.newSingleThreadExecutor() }
    }
}
